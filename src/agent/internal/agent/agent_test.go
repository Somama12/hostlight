package agent

import (
	"compress/gzip"
	"context"
	"encoding/json"
	"io"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"sync"
	"testing"
	"time"

	metricspb "go.opentelemetry.io/proto/otlp/metrics/v1"
	"google.golang.org/protobuf/proto"

	"github.com/somama12/hostlight/src/agent/internal/config"
	"github.com/somama12/hostlight/src/agent/internal/enroll"
)

type fakeServer struct {
	mu         sync.Mutex
	enrolls    int
	heartbeats int
	batches    []*metricspb.MetricsData
	batchIDs   []string
}

func (f *fakeServer) handler(t *testing.T) http.Handler {
	mux := http.NewServeMux()
	mux.HandleFunc("POST /api/v1/agents/enroll", func(w http.ResponseWriter, r *http.Request) {
		f.mu.Lock()
		f.enrolls++
		f.mu.Unlock()
		_, _ = w.Write([]byte(`{"agent_id":"agent-1","agent_key":"hlak_test"}`))
	})
	mux.HandleFunc("POST /api/v1/agents/heartbeat", func(w http.ResponseWriter, r *http.Request) {
		var body map[string]any
		_ = json.NewDecoder(r.Body).Decode(&body)
		f.mu.Lock()
		f.heartbeats++
		f.mu.Unlock()
		w.WriteHeader(http.StatusNoContent)
	})
	mux.HandleFunc("POST /v1/metrics", func(w http.ResponseWriter, r *http.Request) {
		if r.Header.Get("Authorization") != "Bearer hlak_test" {
			w.WriteHeader(http.StatusUnauthorized)
			return
		}
		zr, err := gzip.NewReader(r.Body)
		if err != nil {
			t.Error(err)
			w.WriteHeader(400)
			return
		}
		raw, _ := io.ReadAll(zr)
		var md metricspb.MetricsData
		if err := proto.Unmarshal(raw, &md); err != nil {
			t.Error(err)
			w.WriteHeader(400)
			return
		}
		f.mu.Lock()
		f.batches = append(f.batches, &md)
		f.batchIDs = append(f.batchIDs, r.Header.Get("X-Hostlight-Batch-Id"))
		f.mu.Unlock()
		w.Header().Set("Content-Type", "application/x-protobuf")
		w.WriteHeader(http.StatusOK)
	})
	return mux
}

func TestRunEnrollsSendsAndFlushes(t *testing.T) {
	fs := &fakeServer{}
	srv := httptest.NewServer(fs.handler(t))
	defer srv.Close()
	root := "../procfs/testdata/host1"
	state := t.TempDir()
	cfg, err := config.Load("", func(k string) string {
		return map[string]string{
			"HOSTLIGHT_SERVER_URL": srv.URL, "HOSTLIGHT_INSECURE": "true", "HOSTLIGHT_ENROLLMENT_TOKEN": "hlet_x",
			"HOSTLIGHT_STATE_DIR": state, "HOSTLIGHT_HOST_PROC": root + "/proc", "HOSTLIGHT_HOST_SYS": root + "/sys",
			"HOSTLIGHT_HOST_ROOT": root,
		}[k]
	})
	if err != nil {
		t.Fatal(err)
	}
	cfg.Labels = map[string]string{"deployment.environment.name": "test"}
	a, err := New(cfg, "9.9.9", slog.New(slog.NewTextHandler(io.Discard, nil)))
	if err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithCancel(context.Background())
	done := make(chan error)
	go func() { done <- a.Run(ctx) }()
	deadline := time.Now().Add(5 * time.Second)
	for {
		fs.mu.Lock()
		n := len(fs.batches)
		fs.mu.Unlock()
		if n > 0 || time.Now().After(deadline) {
			break
		}
		time.Sleep(10 * time.Millisecond)
	}
	cancel()
	if err := <-done; err != nil {
		t.Fatal(err)
	}

	fs.mu.Lock()
	defer fs.mu.Unlock()
	if fs.enrolls != 1 || fs.heartbeats < 1 || len(fs.batches) < 1 {
		t.Fatalf("enrolls=%d heartbeats=%d batches=%d", fs.enrolls, fs.heartbeats, len(fs.batches))
	}
	if len(fs.batchIDs[0]) != 32 {
		t.Errorf("batch id %q", fs.batchIDs[0])
	}
	rm := fs.batches[0].ResourceMetrics[0]
	res := map[string]string{}
	for _, kv := range rm.Resource.Attributes {
		res[kv.Key] = kv.Value.GetStringValue()
	}
	if res["host.id"] != "0123456789abcdef0123456789abcdef" || res["host.name"] != "fixture-host" ||
		res["hostlight.agent.id"] != "agent-1" || res["deployment.environment.name"] != "test" {
		t.Errorf("resource = %v", res)
	}
	names := map[string]bool{}
	for _, m := range rm.ScopeMetrics[0].Metrics {
		names[m.Name] = true
	}
	for _, want := range []string{"system.cpu.time", "system.memory.usage", "system.network.io", "system.disk.io", "hostlight.agent.memory.rss", "hostlight.agent.buffer.batches"} {
		if !names[want] {
			t.Errorf("missing metric %s", want)
		}
	}
	creds, err := enroll.LoadCredentials(state)
	if err != nil || creds.AgentKey != "hlak_test" {
		t.Fatalf("credentials %+v %v", creds, err)
	}
}

func TestRunFailsFastOnBadToken(t *testing.T) {
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.WriteHeader(http.StatusUnauthorized)
	}))
	defer srv.Close()
	cfg, err := config.Load("", func(k string) string {
		return map[string]string{"HOSTLIGHT_SERVER_URL": srv.URL, "HOSTLIGHT_INSECURE": "true",
			"HOSTLIGHT_ENROLLMENT_TOKEN": "bad", "HOSTLIGHT_STATE_DIR": t.TempDir()}[k]
	})
	if err != nil {
		t.Fatal(err)
	}
	a, _ := New(cfg, "1", slog.New(slog.NewTextHandler(io.Discard, nil)))
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	if err := a.Run(ctx); err == nil || ctx.Err() != nil {
		t.Fatalf("err = %v (ctx %v)", err, ctx.Err())
	}
}
