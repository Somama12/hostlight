package logs

import (
	"context"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/somama12/hostlight/src/agent/internal/export"
	"github.com/somama12/hostlight/src/agent/internal/metrics"
)

// TestRestartsAndOutagesNeitherLoseNorRepeatRecords writes lines continuously
// while the agent's log side is stopped and started several times, the server
// fails half of its requests and the file is rotated. The fake server keeps one
// copy per batch id (as ClickHouse's dedup token does); every line must arrive
// exactly once.
func TestRestartsAndOutagesNeitherLoseNorRepeatRecords(t *testing.T) {
	if testing.Short() {
		t.Skip("slow")
	}
	dir := t.TempDir()
	logFile := filepath.Join(dir, "app.log")
	appendFile(t, logFile, "")

	var mu sync.Mutex
	batches := map[string][]string{}
	var calls atomic.Int64
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		body, _ := io.ReadAll(r.Body)
		if calls.Add(1)%2 == 0 {
			w.WriteHeader(http.StatusServiceUnavailable)
			return
		}
		d, err := unmarshalGzip(body)
		if err != nil {
			t.Errorf("bad body: %v", err)
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		var lines []string
		for _, rl := range d.ResourceLogs {
			for _, sl := range rl.ScopeLogs {
				for _, lr := range sl.LogRecords {
					lines = append(lines, lr.Body.GetStringValue())
				}
			}
		}
		mu.Lock()
		batches[r.Header.Get(export.BatchIDHeader)] = lines
		mu.Unlock()
	}))
	defer srv.Close()

	const total = 3000
	writerDone := make(chan struct{})
	go func() {
		defer close(writerDone)
		for i := 0; i < total; i++ {
			appendFile(t, logFile, fmt.Sprintf("line %05d\n", i))
			if i == total/2 {
				_ = os.Rename(logFile, logFile+".1")
				appendFile(t, logFile, "")
			}
			if i%10 == 0 {
				time.Sleep(10 * time.Millisecond)
			}
		}
	}()

	runOnce := func(d time.Duration) {
		svc, err := NewService(Options{
			StateDir: dir, SpoolMaxBytes: 64 << 20,
			Files:    []FileConfig{{Paths: []string{logFile}}},
			Resource: func() []metrics.Attr { return nil }, Version: "t", Log: quiet,
		})
		if err != nil {
			t.Fatal(err)
		}
		sender := &export.Sender{URL: srv.URL, Key: func() string { return "k" }, Client: srv.Client(), Buffer: svc.Spool, Log: quiet,
			BaseDelay: 5 * time.Millisecond, MaxDelay: 20 * time.Millisecond}
		ctx, cancel := context.WithTimeout(context.Background(), d)
		defer cancel()
		sctx, stop := context.WithCancel(context.Background())
		sdone := make(chan struct{})
		go func() { sender.Run(sctx); close(sdone) }()
		svc.Run(ctx) // returns after ctx ends and the pipeline spooled what it held
		stop()
		<-sdone
	}
	for i := 0; i < 10; i++ {
		runOnce(time.Duration(250+50*i) * time.Millisecond)
	}
	<-writerDone
	runOnce(3 * time.Second)

	seen := map[string]int{}
	mu.Lock()
	for _, lines := range batches {
		for _, l := range lines {
			seen[l]++
		}
	}
	mu.Unlock()
	missing, dup := 0, 0
	for i := 0; i < total; i++ {
		switch n := seen[fmt.Sprintf("line %05d", i)]; {
		case n == 0:
			missing++
		case n > 1:
			dup++
		}
	}
	t.Logf("batches %d calls %d", len(batches), calls.Load())
	if missing > 0 || dup > 0 || len(seen) != total {
		t.Fatalf("missing %d, duplicated %d, distinct %d of %d", missing, dup, len(seen), total)
	}
}
