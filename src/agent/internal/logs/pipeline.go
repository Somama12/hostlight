package logs

import (
	"context"
	"crypto/rand"
	"encoding/hex"
	"log/slog"
	"sync/atomic"
	"time"

	"github.com/somama12/hostlight/src/agent/internal/export"
	"github.com/somama12/hostlight/src/agent/internal/metrics"
)

// Batch limits.
const (
	MaxBatchRecords = 2000
	MaxBatchBytes   = 2 << 20
	FlushInterval   = time.Second
)

// Pipeline collects entries from the sources into batches, writes each batch with
// the positions it advances to the spool, then saves the checkpoints.
type Pipeline struct {
	In          chan []Entry
	Spool       *Spool
	Checkpoints *Checkpoints
	Resource    func() []metrics.Attr
	Version     string
	Log         *slog.Logger

	Read    atomic.Uint64 // records read from sources
	Spooled atomic.Uint64 // records written to the spool
	Dropped atomic.Uint64 // records lost because the spool could not be written
}

// NewPipeline returns a pipeline with a small input queue (sources block when it is full).
func NewPipeline(sp *Spool, cp *Checkpoints, resource func() []metrics.Attr, version string, log *slog.Logger) *Pipeline {
	return &Pipeline{In: make(chan []Entry, 64), Spool: sp, Checkpoints: cp, Resource: resource, Version: version, Log: log}
}

// Run batches until In is closed, then flushes what is left.
func (p *Pipeline) Run(ctx context.Context) {
	var recs []*Record
	pos := map[string]Checkpoint{}
	size := 0
	t := time.NewTicker(FlushInterval)
	defer t.Stop()
	flush := func(fctx context.Context) {
		if len(recs) == 0 && len(pos) == 0 {
			return
		}
		if err := p.flush(fctx, recs, pos); err != nil {
			// Keep the batch and retry: dropping it while later batches advance the
			// positions would lose these records for good.
			if fctx.Err() == nil {
				p.Log.Error("writing log batch to the spool failed; will retry", "error", err, "records", len(recs))
			}
			if len(recs) < 20*MaxBatchRecords {
				return
			}
			p.Log.Error("the spool keeps failing; dropping records to bound memory", "records", len(recs))
			p.Dropped.Add(uint64(len(recs)))
		}
		recs, pos, size = nil, map[string]Checkpoint{}, 0
	}
	for {
		select {
		case es, ok := <-p.In:
			if !ok {
				fctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
				flush(fctx)
				cancel()
				return
			}
			for _, e := range es {
				if e.Rec != nil {
					recs = append(recs, e.Rec)
					size += len(e.Rec.Body) + 64
					p.Read.Add(1)
				}
				if e.Key != "" {
					pos[e.Key] = e.Pos
				}
			}
			if (len(recs) >= MaxBatchRecords || size >= MaxBatchBytes) && ctx.Err() == nil {
				flush(ctx)
			}
		case <-t.C:
			if ctx.Err() == nil {
				flush(ctx)
			}
		}
	}
}

func (p *Pipeline) flush(ctx context.Context, recs []*Record, pos map[string]Checkpoint) error {
	if len(recs) > 0 {
		body, err := Marshal(Encode(p.Resource(), recs, p.Version))
		if err != nil {
			return err
		}
		if err := p.Spool.Write(ctx, export.Batch{ID: newID(), Body: body, Points: len(recs), Created: time.Now()}, pos); err != nil {
			return err
		}
		p.Spooled.Add(uint64(len(recs)))
	}
	p.Checkpoints.Merge(pos)
	return p.Checkpoints.Save()
}

func newID() string {
	var b [16]byte
	_, _ = rand.Read(b[:])
	return hex.EncodeToString(b[:])
}
