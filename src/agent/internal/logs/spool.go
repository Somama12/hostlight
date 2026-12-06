package logs

import (
	"context"
	"encoding/binary"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"sort"
	"strings"
	"sync"
	"time"

	"github.com/somama12/hostlight/src/agent/internal/export"
)

var spoolMagic = []byte("HLS1")

type spoolMeta struct {
	ID          string                `json:"id"`
	Records     int                   `json:"records"`
	Created     time.Time             `json:"created"`
	Checkpoints map[string]Checkpoint `json:"checkpoints,omitempty"`
}

type spoolItem struct {
	seq     uint64
	id      string
	path    string
	size    int64
	records int
	created time.Time
}

// Spool is a bounded on-disk FIFO of encoded batches. It implements
// export.Queue. Each file holds the batch and the read positions it advances,
// so on start-up the positions can be recovered even if the checkpoint file
// was not written after the batch (crash between the two writes).
type Spool struct {
	dir      string
	maxBytes int64

	mu      sync.Mutex
	items   []spoolItem
	bytes   int64
	nextSeq uint64
	cache   *export.Batch // body of the oldest item, read once
	notify  chan struct{}
	space   chan struct{}
}

// OpenSpool opens (creating) dir, removes unfinished temp files and returns the
// spool plus the positions recorded in the batches still waiting, oldest first.
func OpenSpool(dir string, maxBytes int64) (*Spool, []map[string]Checkpoint, error) {
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return nil, nil, err
	}
	s := &Spool{dir: dir, maxBytes: maxBytes, notify: make(chan struct{}, 1), space: make(chan struct{}, 1)}
	entries, err := os.ReadDir(dir)
	if err != nil {
		return nil, nil, err
	}
	var positions []map[string]Checkpoint
	for _, e := range entries {
		name := e.Name()
		if strings.HasSuffix(name, ".tmp") {
			_ = os.Remove(filepath.Join(dir, name))
			continue
		}
		var seq uint64
		if _, err := fmt.Sscanf(name, "%020d.batch", &seq); err != nil || !strings.HasSuffix(name, ".batch") {
			continue
		}
		path := filepath.Join(dir, name)
		meta, _, size, err := readSpoolFile(path, false)
		if err != nil {
			_ = os.Rename(path, path+".corrupt")
			continue
		}
		s.items = append(s.items, spoolItem{seq: seq, id: meta.ID, path: path, size: size, records: meta.Records, created: meta.Created})
		s.bytes += size
		if seq >= s.nextSeq {
			s.nextSeq = seq + 1
		}
	}
	sort.Slice(s.items, func(i, j int) bool { return s.items[i].seq < s.items[j].seq })
	for _, it := range s.items {
		meta, _, _, err := readSpoolFile(it.path, false)
		if err == nil && len(meta.Checkpoints) > 0 {
			positions = append(positions, meta.Checkpoints)
		}
	}
	if len(s.items) > 0 {
		s.signal()
	}
	return s, positions, nil
}

func readSpoolFile(path string, withBody bool) (spoolMeta, []byte, int64, error) {
	var meta spoolMeta
	b, err := os.ReadFile(path)
	if err != nil {
		return meta, nil, 0, err
	}
	if len(b) < 8 || string(b[:4]) != string(spoolMagic) {
		return meta, nil, 0, errors.New("not a spool file")
	}
	n := int(binary.LittleEndian.Uint32(b[4:8]))
	if 8+n > len(b) {
		return meta, nil, 0, errors.New("truncated spool file")
	}
	if err := json.Unmarshal(b[8:8+n], &meta); err != nil {
		return meta, nil, 0, err
	}
	var body []byte
	if withBody {
		body = b[8+n:]
	}
	return meta, body, int64(len(b)), nil
}

// Write stores a batch durably. It blocks while the spool is full (the sources
// then stop reading, so the data waits in the log files and the journal), until
// ctx ends.
func (s *Spool) Write(ctx context.Context, b export.Batch, pos map[string]Checkpoint) error {
	for {
		s.mu.Lock()
		full := s.bytes+int64(len(b.Body)) > s.maxBytes && len(s.items) > 0
		s.mu.Unlock()
		if !full {
			break
		}
		select {
		case <-ctx.Done():
			return ctx.Err()
		case <-s.space:
		case <-time.After(time.Second):
		}
	}
	meta, err := json.Marshal(spoolMeta{ID: b.ID, Records: b.Points, Created: b.Created, Checkpoints: pos})
	if err != nil {
		return err
	}
	data := make([]byte, 0, 8+len(meta)+len(b.Body))
	data = append(data, spoolMagic...)
	data = binary.LittleEndian.AppendUint32(data, uint32(len(meta)))
	data = append(data, meta...)
	data = append(data, b.Body...)

	s.mu.Lock()
	seq := s.nextSeq
	s.nextSeq++
	s.mu.Unlock()
	path := filepath.Join(s.dir, fmt.Sprintf("%020d.batch", seq))
	if err := writeFileAtomic(path, data); err != nil {
		return err
	}
	s.mu.Lock()
	s.items = append(s.items, spoolItem{seq: seq, id: b.ID, path: path, size: int64(len(data)), records: b.Points, created: b.Created})
	s.bytes += int64(len(data))
	s.mu.Unlock()
	s.signal()
	return nil
}

func (s *Spool) signal() {
	select {
	case s.notify <- struct{}{}:
	default:
	}
}

// Peek returns the oldest batch.
func (s *Spool) Peek() (export.Batch, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()
	for len(s.items) > 0 {
		it := s.items[0]
		if s.cache != nil && s.cache.ID == it.id {
			return *s.cache, true
		}
		meta, body, _, err := readSpoolFile(it.path, true)
		if err != nil {
			// Unreadable (disk trouble or removed by hand): skip it rather than block the queue.
			s.dropLocked(0)
			continue
		}
		b := export.Batch{ID: meta.ID, Body: body, Points: meta.Records, Created: meta.Created}
		s.cache = &b
		return b, true
	}
	return export.Batch{}, false
}

// Remove deletes a delivered (or refused) batch.
func (s *Spool) Remove(id string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	for i, it := range s.items {
		if it.id == id {
			s.dropLocked(i)
			return
		}
	}
}

func (s *Spool) dropLocked(i int) {
	it := s.items[i]
	_ = os.Remove(it.path)
	s.bytes -= it.size
	s.items = append(s.items[:i], s.items[i+1:]...)
	if s.cache != nil && s.cache.ID == it.id {
		s.cache = nil
	}
	select {
	case s.space <- struct{}{}:
	default:
	}
}

// Ready receives a value after a Write.
func (s *Spool) Ready() <-chan struct{} { return s.notify }

// Len is the number of batches waiting.
func (s *Spool) Len() int {
	s.mu.Lock()
	defer s.mu.Unlock()
	return len(s.items)
}

// Stats returns batches and bytes waiting.
func (s *Spool) Stats() (int, int64) {
	s.mu.Lock()
	defer s.mu.Unlock()
	return len(s.items), s.bytes
}
