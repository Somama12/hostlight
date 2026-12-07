package logs

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"fmt"
	"io"
	"log/slog"
	"os"
	"path/filepath"
	"regexp"
	"sort"
	"strings"
	"time"

	"github.com/somama12/hostlight/src/agent/internal/metrics"
)

// File tailing tunables.
const (
	fingerprintBytes = 1024
	readChunk        = 256 * 1024
	maxReadPerPoll   = 4 << 20 // per file and poll, so one busy file cannot starve the others
	// PartialLineWait is how long an unterminated last line (or a multiline record)
	// waits for more data before it is sent as it is.
	PartialLineWait = 3 * time.Second
	// rotatedGrace keeps reading a file that left its path (rotated by rename) for a
	// while after its last write, for writers that still hold it open.
	rotatedGrace = 10 * time.Second
)

// FileConfig selects files to tail.
type FileConfig struct {
	Paths          []string          // glob patterns, absolute
	Exclude        []string          // glob patterns matched against the full path
	Service        string            // service.name; default: the file name without .log
	StartAtEnd     bool              // files found at the first start begin at their end
	MultilineStart *regexp.Regexp    // when set, lines not matching continue the previous record
	Attributes     map[string]string // added to every record
}

// FileSource tails files matched by globs, following rotation (rename and create,
// or copy and truncate) and resuming from checkpoints.
type FileSource struct {
	Configs []FileConfig
	Initial map[string]Checkpoint // positions from the last run
	Out     chan<- []Entry
	Log     *slog.Logger
	Poll    time.Duration
	Now     func() time.Time

	tailers map[string]*tailer
	first   bool
	known   map[*FileConfig]bool // configurations with files in the checkpoints
}

type tailer struct {
	key      string
	path     string
	f        *os.File
	dev, ino uint64
	offset   int64 // next byte to read
	emitted  int64 // end of the last record handed out
	fp       string
	fpLen    int
	cfg      *FileConfig
	service  string
	partial  []byte // unterminated line
	partAt   time.Time
	pending  *Record // multiline record being assembled
	pendEnd  int64
	pendAt   time.Time
	cut      bool // the current line is longer than MaxRecordBytes; skip to its end
	gone     bool // no longer at a matched path
	lastData time.Time
	announce bool // the first position has not been reported yet
}

// Run polls until ctx ends.
func (s *FileSource) Run(ctx context.Context) {
	s.start()
	t := time.NewTicker(s.Poll)
	defer t.Stop()
	defer s.close()
	for {
		if !s.poll(ctx) {
			return
		}
		select {
		case <-ctx.Done():
			return
		case <-t.C:
		}
	}
}

// poll scans and reads every file once; false when ctx ended while sending.
func (s *FileSource) poll(ctx context.Context) bool {
	s.scan()
	s.first = false
	for _, key := range s.keys() {
		tl := s.tailers[key]
		entries := s.read(tl)
		if tl.gone && s.Now().Sub(tl.lastData) > rotatedGrace && len(tl.partial) == 0 && tl.pending == nil {
			tl.f.Close()
			delete(s.tailers, key)
			entries = append(entries, Entry{Key: key, Pos: Checkpoint{Deleted: true}})
			s.Log.Debug("stopped following rotated file", "path", tl.path)
		}
		if len(entries) > 0 {
			select {
			case s.Out <- entries:
			case <-ctx.Done():
				return false
			}
		}
	}
	return true
}

// start prepares the source; Run calls it, tests call it before poll.
func (s *FileSource) start() {
	if s.Poll == 0 {
		s.Poll = time.Second
	}
	if s.Now == nil {
		s.Now = time.Now
	}
	s.tailers = map[string]*tailer{}
	s.first = true
	s.known = map[*FileConfig]bool{}
	for _, cp := range s.Initial {
		if cfg := s.configFor(cp.Path); cp.Path != "" && cfg != nil {
			s.known[cfg] = true
		}
	}
	s.resumeRotated()
}

func (s *FileSource) configFor(path string) *FileConfig {
	for i := range s.Configs {
		for _, pat := range s.Configs[i].Paths {
			if ok, _ := filepath.Match(pat, path); ok {
				return &s.Configs[i]
			}
		}
	}
	return nil
}

// close releases the open files.
func (s *FileSource) close() {
	for _, tl := range s.tailers {
		tl.f.Close()
	}
}

// keys orders the tailers for reading: files rotated away first, because what is
// left in them is older than anything in the files now at the watched paths, then
// by key. Sorting by key alone made the order depend on inode numbers.
func (s *FileSource) keys() []string {
	keys := make([]string, 0, len(s.tailers))
	for k := range s.tailers {
		keys = append(keys, k)
	}
	sort.Slice(keys, func(i, j int) bool {
		gi, gj := s.tailers[keys[i]].gone, s.tailers[keys[j]].gone
		if gi != gj {
			return gi
		}
		return keys[i] < keys[j]
	})
	return keys
}

func fileKey(dev, ino uint64) string { return fmt.Sprintf("file:%d:%d", dev, ino) }

// scan matches the globs, opens new files and marks files that left their path.
func (s *FileSource) scan() {
	seen := map[string]bool{}
	for i := range s.Configs {
		cfg := &s.Configs[i]
		for _, pattern := range cfg.Paths {
			matches, _ := filepath.Glob(pattern)
			for _, path := range matches {
				if excluded(cfg, path) {
					continue
				}
				fi, err := os.Stat(path)
				if err != nil || !fi.Mode().IsRegular() {
					continue
				}
				dev, ino := fileID(fi)
				key := fileKey(dev, ino)
				if ino == 0 {
					key = "file:" + path
				}
				if seen[key] {
					continue
				}
				seen[key] = true
				if tl, ok := s.tailers[key]; ok {
					tl.path, tl.gone = path, false
					continue
				}
				s.open(cfg, path, key, dev, ino, fi.Size())
			}
		}
	}
	for key, tl := range s.tailers {
		if !seen[key] && !tl.gone {
			tl.gone = true
			tl.lastData = s.Now()
		}
	}
}

var compressed = regexp.MustCompile(`\.(gz|xz|bz2|zst|zip|lz4)$`)

func excluded(cfg *FileConfig, path string) bool {
	if compressed.MatchString(path) {
		return true
	}
	for _, ex := range cfg.Exclude {
		if ok, _ := filepath.Match(ex, path); ok {
			return true
		}
		if ok, _ := filepath.Match(ex, filepath.Base(path)); ok {
			return true
		}
	}
	return false
}

func (s *FileSource) open(cfg *FileConfig, path, key string, dev, ino uint64, size int64) {
	f, err := os.Open(path)
	if err != nil {
		s.Log.Warn("cannot open log file", "path", path, "error", err)
		return
	}
	tl := &tailer{key: key, path: path, f: f, dev: dev, ino: ino, cfg: cfg, service: serviceFor(cfg, path), lastData: s.Now()}
	start := int64(0)
	if cp, ok := s.Initial[key]; ok {
		if s.sameFile(tl, cp) && size >= cp.Offset {
			start = cp.Offset
		} else {
			s.Log.Warn("log file changed since its checkpoint (replaced or truncated); reading it from the start", "path", path)
		}
	} else if s.first && cfg.StartAtEnd && !s.known[cfg] {
		// Only for files of a configuration this agent has never followed: the
		// history is skipped once, and files that show up later are read whole.
		start = size
	}
	tl.offset, tl.emitted, tl.announce = start, start, true
	s.refreshFingerprint(tl)
	s.tailers[key] = tl
	s.Log.Info("following log file", "path", path, "offset", start, "service", tl.service)
}

// sameFile checks that the file still starts with the bytes recorded in the checkpoint.
func (s *FileSource) sameFile(tl *tailer, cp Checkpoint) bool {
	if cp.FPLen == 0 {
		return cp.Offset == 0
	}
	buf := make([]byte, cp.FPLen)
	n, _ := tl.f.ReadAt(buf, 0)
	if n < cp.FPLen {
		return false
	}
	sum := sha256.Sum256(buf)
	return hex.EncodeToString(sum[:]) == cp.FP
}

// sameStart detects copy-and-truncate rotation that refilled the file past the old
// offset between two polls: its first bytes no longer match.
func (s *FileSource) sameStart(tl *tailer) bool {
	if tl.fpLen == 0 {
		return true
	}
	return s.sameFile(tl, Checkpoint{FP: tl.fp, FPLen: tl.fpLen})
}

func (s *FileSource) refreshFingerprint(tl *tailer) {
	if tl.fpLen >= fingerprintBytes {
		return
	}
	buf := make([]byte, fingerprintBytes)
	n, _ := tl.f.ReadAt(buf, 0)
	if n == 0 || n == tl.fpLen {
		return
	}
	sum := sha256.Sum256(buf[:n])
	tl.fp, tl.fpLen = hex.EncodeToString(sum[:]), n
}

// resumeRotated finishes files from the last run that were rotated away while the
// agent was stopped: it looks for the inode in the same directory and reads what
// is left after the checkpoint.
func (s *FileSource) resumeRotated() {
	for key, cp := range s.Initial {
		if !strings.HasPrefix(key, "file:") || cp.Path == "" || cp.Inode == 0 {
			continue
		}
		if fi, err := os.Stat(cp.Path); err == nil {
			if dev, ino := fileID(fi); dev == cp.Dev && ino == cp.Inode {
				continue // still in place; scan picks it up
			}
		}
		entries, _ := os.ReadDir(filepath.Dir(cp.Path))
		for _, e := range entries {
			p := filepath.Join(filepath.Dir(cp.Path), e.Name())
			fi, err := os.Stat(p)
			if err != nil || !fi.Mode().IsRegular() {
				continue
			}
			if dev, ino := fileID(fi); dev != cp.Dev || ino != cp.Inode {
				continue
			}
			f, err := os.Open(p)
			if err != nil {
				break
			}
			tl := &tailer{key: key, path: p, f: f, dev: cp.Dev, ino: cp.Inode, gone: true, lastData: s.Now()}
			if !s.sameFile(tl, cp) || fi.Size() < cp.Offset {
				f.Close()
				break
			}
			cfg := s.configFor(cp.Path)
			if cfg == nil {
				f.Close()
				break
			}
			tl.cfg, tl.service = cfg, serviceFor(cfg, cp.Path)
			tl.offset, tl.emitted = cp.Offset, cp.Offset
			s.refreshFingerprint(tl)
			s.tailers[key] = tl
			s.Log.Info("finishing log file rotated while the agent was stopped", "path", p, "offset", cp.Offset)
			break
		}
	}
}

var rotationSuffix = regexp.MustCompile(`(\.\d+)?(\.gz)?$`)

func serviceFor(cfg *FileConfig, path string) string {
	if cfg.Service != "" {
		return cfg.Service
	}
	base := rotationSuffix.ReplaceAllString(filepath.Base(path), "")
	base = strings.TrimSuffix(base, ".log")
	if base == "" {
		return "unknown_service"
	}
	return base
}

// read returns the records completed since the last call.
func (s *FileSource) read(tl *tailer) []Entry {
	now := s.Now()
	fi, err := tl.f.Stat()
	if err != nil {
		return nil
	}
	if fi.Size() < tl.offset || !s.sameStart(tl) {
		s.Log.Warn("log file was truncated; reading it from the start", "path", tl.path)
		tl.offset, tl.emitted, tl.partial, tl.pending, tl.cut = 0, 0, nil, nil, false
		tl.fp, tl.fpLen = "", 0
	}
	var out []Entry
	// The fingerprint must cover the bytes before any position handed out, or a
	// restart could not recognise the file.
	s.refreshFingerprint(tl)
	if tl.announce {
		// Report the starting position at once, so a restart before the first
		// record neither skips (start at end) nor re-reads the file.
		tl.announce = false
		out = append(out, Entry{Key: tl.key, Pos: tl.checkpoint(tl.emitted)})
	}
	readTotal := 0
	buf := make([]byte, readChunk)
	for readTotal < maxReadPerPoll {
		n, err := tl.f.ReadAt(buf, tl.offset)
		if n > 0 {
			readTotal += n
			tl.lastData = now
			s.refreshFingerprint(tl)
			out = s.consume(tl, buf[:n], now, out)
		}
		if err == io.EOF || n == 0 || err != nil {
			break
		}
	}
	// An unterminated last line or an open multiline record is sent after a pause.
	if len(tl.partial) > 0 && now.Sub(tl.partAt) >= PartialLineWait {
		line := tl.partial
		tl.partial = nil
		out = s.line(tl, line, tl.offset, now, out)
	}
	if tl.pending != nil && now.Sub(tl.pendAt) >= PartialLineWait && len(tl.partial) == 0 {
		out = s.emitPending(tl, out)
	}
	return out
}

func (s *FileSource) consume(tl *tailer, data []byte, now time.Time, out []Entry) []Entry {
	for len(data) > 0 {
		i := bytes.IndexByte(data, '\n')
		if i < 0 {
			if tl.cut {
				tl.offset += int64(len(data))
				return out
			}
			if len(tl.partial) == 0 {
				tl.partAt = now
			}
			room := MaxRecordBytes - len(tl.partial)
			if len(data) > room {
				tl.partial = append(tl.partial, data[:room]...)
				tl.offset += int64(len(data))
				line := tl.partial
				tl.partial = nil
				out = s.line(tl, line, tl.offset, now, out)
				if tl.pending != nil {
					tl.pending.Attrs = appendTruncated(tl.pending.Attrs)
				} else if len(out) > 0 && out[len(out)-1].Rec != nil {
					out[len(out)-1].Rec.Attrs = appendTruncated(out[len(out)-1].Rec.Attrs)
				}
				tl.cut = true
				return out
			}
			tl.partial = append(tl.partial, data...)
			tl.offset += int64(len(data))
			return out
		}
		tl.offset += int64(i + 1)
		if tl.cut {
			tl.cut = false
			tl.partial = nil
			data = data[i+1:]
			continue
		}
		line := append(tl.partial, data[:i]...)
		tl.partial = nil
		data = data[i+1:]
		out = s.line(tl, line, tl.offset, now, out)
	}
	return out
}

func appendTruncated(attrs []metrics.Attr) []metrics.Attr {
	for _, a := range attrs {
		if a.Key == "hostlight.truncated" {
			return attrs
		}
	}
	return append(attrs, metrics.Attr{Key: "hostlight.truncated", Value: "true"})
}

// line turns one complete line ending at end into a record (or a multiline part).
func (s *FileSource) line(tl *tailer, raw []byte, end int64, now time.Time, out []Entry) []Entry {
	raw = bytes.TrimRight(raw, "\r")
	if ml := tl.cfg.MultilineStart; ml != nil {
		if tl.pending != nil && !ml.Match(raw) {
			if len(tl.pending.Body)+1+len(raw) <= MaxRecordBytes {
				body, _ := CleanBody(raw)
				tl.pending.Body += "\n" + body
			} else {
				tl.pending.Attrs = appendTruncated(tl.pending.Attrs)
			}
			tl.pendEnd = end
			return out
		}
		out = s.emitPending(tl, out)
		tl.pending, tl.pendEnd, tl.pendAt = s.record(tl, raw, now), end, now
		return out
	}
	if len(bytes.TrimSpace(raw)) == 0 {
		tl.emitted = end
		return append(out, Entry{Key: tl.key, Pos: tl.checkpoint(end)})
	}
	tl.emitted = end
	return append(out, Entry{Rec: s.record(tl, raw, now), Key: tl.key, Pos: tl.checkpoint(end)})
}

func (s *FileSource) emitPending(tl *tailer, out []Entry) []Entry {
	if tl.pending == nil {
		return out
	}
	r := tl.pending
	tl.pending = nil
	tl.emitted = tl.pendEnd
	return append(out, Entry{Rec: r, Key: tl.key, Pos: tl.checkpoint(tl.pendEnd)})
}

func (s *FileSource) record(tl *tailer, raw []byte, now time.Time) *Record {
	body, cut := CleanBody(raw)
	sev, sevText := DetectSeverity(body)
	ts, ok := ParseTimestamp(body, now)
	if !ok {
		ts = now
	}
	attrs := []metrics.Attr{{Key: "log.file.path", Value: tl.path}, {Key: "log.file.name", Value: filepath.Base(tl.path)}}
	keys := make([]string, 0, len(tl.cfg.Attributes))
	for k := range tl.cfg.Attributes {
		keys = append(keys, k)
	}
	sort.Strings(keys)
	for _, k := range keys {
		attrs = append(attrs, metrics.Attr{Key: k, Value: tl.cfg.Attributes[k]})
	}
	if cut {
		attrs = appendTruncated(attrs)
	}
	return &Record{Time: ts, Observed: now, Body: body, SevNum: sev, SevText: sevText, Service: tl.service, Attrs: attrs}
}

func (tl *tailer) checkpoint(offset int64) Checkpoint {
	return Checkpoint{Path: tl.path, Dev: tl.dev, Inode: tl.ino, Offset: offset, FP: tl.fp, FPLen: tl.fpLen}
}
