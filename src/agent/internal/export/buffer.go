package export

import (
	"sync"
	"time"
)

// Batch is one encoded, gzipped OTLP request waiting to be sent.
type Batch struct {
	ID      string
	Body    []byte
	Points  int
	Created time.Time
}

// Buffer is a bounded FIFO of batches. When adding a batch would exceed the byte
// limit, or a batch is older than the age limit, the oldest batches are dropped
// and their points counted as dropped.
type Buffer struct {
	mu       sync.Mutex
	items    []Batch
	bytes    int
	maxBytes int
	maxAge   time.Duration
	dropped  uint64
	now      func() time.Time
	notify   chan struct{}
}

// NewBuffer returns a buffer limited to maxBytes and maxAge.
func NewBuffer(maxBytes int, maxAge time.Duration) *Buffer {
	return &Buffer{maxBytes: maxBytes, maxAge: maxAge, now: time.Now, notify: make(chan struct{}, 1)}
}

// Push appends b, evicting the oldest batches if needed.
func (q *Buffer) Push(b Batch) {
	q.mu.Lock()
	q.items = append(q.items, b)
	q.bytes += len(b.Body)
	q.evictLocked()
	q.mu.Unlock()
	select {
	case q.notify <- struct{}{}:
	default:
	}
}

// Ready returns a channel that receives a value after a Push.
func (q *Buffer) Ready() <-chan struct{} { return q.notify }

// Peek returns the oldest batch without removing it.
func (q *Buffer) Peek() (Batch, bool) {
	q.mu.Lock()
	defer q.mu.Unlock()
	q.evictLocked()
	if len(q.items) == 0 {
		return Batch{}, false
	}
	return q.items[0], true
}

// Remove deletes the batch with the given id if it is still buffered.
func (q *Buffer) Remove(id string) {
	q.mu.Lock()
	defer q.mu.Unlock()
	for i, b := range q.items {
		if b.ID == id {
			q.bytes -= len(b.Body)
			q.items = append(q.items[:i], q.items[i+1:]...)
			return
		}
	}
}

// Len returns the number of buffered batches.
func (q *Buffer) Len() int {
	q.mu.Lock()
	defer q.mu.Unlock()
	return len(q.items)
}

// Stats returns the number of batches and bytes buffered and the total points dropped.
func (q *Buffer) Stats() (batches, bytes int, dropped uint64) {
	q.mu.Lock()
	defer q.mu.Unlock()
	return len(q.items), q.bytes, q.dropped
}

func (q *Buffer) evictLocked() {
	cutoff := q.now().Add(-q.maxAge)
	for len(q.items) > 0 && (q.bytes > q.maxBytes || q.items[0].Created.Before(cutoff)) {
		q.bytes -= len(q.items[0].Body)
		q.dropped += uint64(q.items[0].Points)
		q.items[0] = Batch{}
		q.items = q.items[1:]
	}
}
