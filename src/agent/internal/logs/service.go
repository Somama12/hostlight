package logs

import (
	"context"
	"log/slog"
	"path/filepath"
	"sync"

	"github.com/somama12/hostlight/src/agent/internal/metrics"
)

// Options configure log collection.
type Options struct {
	StateDir      string // spool and checkpoints go to StateDir/logs
	SpoolMaxBytes int64
	Files         []FileConfig
	Journald      bool
	JournalUnits  []string
	JournalAtEnd  bool
	JournalBinary string
	JournalDir    string
	Resource      func() []metrics.Attr
	Version       string
	Log           *slog.Logger
}

// Service owns the sources, the pipeline and the spool.
type Service struct {
	opts     Options
	Spool    *Spool
	Pipeline *Pipeline
	cps      *Checkpoints
}

// NewService opens the spool and checkpoints, recovering positions saved with
// batches that were spooled after the last checkpoint write.
func NewService(o Options) (*Service, error) {
	dir := filepath.Join(o.StateDir, "logs")
	sp, pending, err := OpenSpool(filepath.Join(dir, "spool"), o.SpoolMaxBytes)
	if err != nil {
		return nil, err
	}
	cps, err := LoadCheckpoints(filepath.Join(dir, "checkpoints.json"))
	if err != nil {
		return nil, err
	}
	for _, p := range pending {
		cps.Merge(p)
	}
	if n, b := sp.Stats(); n > 0 {
		o.Log.Info("log batches from the last run are waiting to be sent", "batches", n, "bytes", b)
	}
	return &Service{opts: o, Spool: sp, cps: cps, Pipeline: NewPipeline(sp, cps, o.Resource, o.Version, o.Log)}, nil
}

// Run starts the sources and the pipeline. When ctx ends the sources stop, the
// pipeline spools what it holds, and Run returns.
func (s *Service) Run(ctx context.Context) {
	initial := s.cps.Snapshot()
	var wg sync.WaitGroup
	if len(s.opts.Files) > 0 {
		fs := &FileSource{Configs: s.opts.Files, Initial: initial, Out: s.Pipeline.In, Log: s.opts.Log}
		wg.Add(1)
		go func() { defer wg.Done(); fs.Run(ctx) }()
	}
	if s.opts.Journald {
		js := &JournalSource{Binary: s.opts.JournalBinary, Units: s.opts.JournalUnits, StartAtEnd: s.opts.JournalAtEnd,
			Cursor: initial[JournalKey].Cursor, Out: s.Pipeline.In, Log: s.opts.Log, Directory: s.opts.JournalDir}
		wg.Add(1)
		go func() { defer wg.Done(); js.Run(ctx) }()
	}
	done := make(chan struct{})
	go func() { s.Pipeline.Run(ctx); close(done) }()
	wg.Wait()
	close(s.Pipeline.In)
	<-done
}
