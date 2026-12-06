package logs

import (
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"sync"
)

// Checkpoints are the read positions of all sources, saved as JSON.
type Checkpoints struct {
	mu   sync.Mutex
	path string
	m    map[string]Checkpoint
}

// LoadCheckpoints reads path; a missing file is an empty set.
func LoadCheckpoints(path string) (*Checkpoints, error) {
	c := &Checkpoints{path: path, m: map[string]Checkpoint{}}
	b, err := os.ReadFile(path)
	if errors.Is(err, os.ErrNotExist) {
		return c, nil
	}
	if err != nil {
		return nil, err
	}
	if err := json.Unmarshal(b, &c.m); err != nil {
		return nil, err
	}
	return c, nil
}

// Snapshot returns a copy of all positions.
func (c *Checkpoints) Snapshot() map[string]Checkpoint {
	c.mu.Lock()
	defer c.mu.Unlock()
	out := make(map[string]Checkpoint, len(c.m))
	for k, v := range c.m {
		out[k] = v
	}
	return out
}

// Merge applies positions (tombstones delete) without saving.
func (c *Checkpoints) Merge(pos map[string]Checkpoint) {
	c.mu.Lock()
	defer c.mu.Unlock()
	for k, v := range pos {
		if v.Deleted {
			delete(c.m, k)
		} else {
			c.m[k] = v
		}
	}
}

// Save writes the file atomically (temp file, fsync, rename).
func (c *Checkpoints) Save() error {
	c.mu.Lock()
	b, err := json.MarshalIndent(c.m, "", "  ")
	c.mu.Unlock()
	if err != nil {
		return err
	}
	return writeFileAtomic(c.path, b)
}

func writeFileAtomic(path string, data []byte) error {
	tmp := path + ".tmp"
	f, err := os.OpenFile(tmp, os.O_CREATE|os.O_TRUNC|os.O_WRONLY, 0o600)
	if err != nil {
		return err
	}
	if _, err := f.Write(data); err != nil {
		f.Close()
		return err
	}
	if err := f.Sync(); err != nil {
		f.Close()
		return err
	}
	if err := f.Close(); err != nil {
		return err
	}
	if err := os.Rename(tmp, path); err != nil {
		return err
	}
	if d, err := os.Open(filepath.Dir(path)); err == nil {
		_ = d.Sync()
		d.Close()
	}
	return nil
}
