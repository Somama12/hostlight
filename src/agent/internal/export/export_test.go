package export

import (
	"bytes"
	"compress/gzip"
	"context"
	"io"
	"log/slog"
	"net/http"
	"net/http/httptest"
	"sync"
	"testing"
	"time"

	metricspb "go.opentelemetry.io/proto/otlp/metrics/v1"
	"google.golang.org/protobuf/encoding/protowire"
	"google.golang.org/protobuf/proto"

	"github.com/somama12/hostlight/src/agent/internal/metrics"
)

func sample() []metrics.Metric {
	b := metrics.NewBuilder(time.Unix(100, 0), time.Unix(10, 0))
	b.Add("system.cpu.utilization", "1", "d", metrics.Gauge, 0.5, metrics.Attr{Key: "cpu.mode", Value: "user"})
	b.Add("system.network.io", "By", "d", metrics.Counter, 42, metrics.Attr{Key: "network.interface.name", Value: "eth0"})
	b.Add("system.memory.usage", "By", "d", metrics.UpDownCounter, 7)
	return b.Metrics()
}

func decode(t *testing.T, body []byte) *metricspb.MetricsData {
	t.Helper()
	zr, err := gzip.NewReader(bytes.NewReader(body))
	if err != nil {
		t.Fatal(err)
	}
	raw, err := io.ReadAll(zr)
	if err != nil {
		t.Fatal(err)
	}
	var md metricspb.MetricsData
	if err := proto.Unmarshal(raw, &md); err != nil {
		t.Fatal(err)
	}
	return &md
}

func TestEncodeRoundTrip(t *testing.T) {
	body, err := Marshal(Encode([]metrics.Attr{{Key: "host.name", Value: "h1"}}, sample(), "1.2.3"))
	if err != nil {
		t.Fatal(err)
	}
	md := decode(t, body)
	rm := md.ResourceMetrics[0]
	if got := rm.Resource.Attributes[0].GetValue().GetStringValue(); got != "h1" {
		t.Errorf("resource host.name = %q", got)
	}
	sm := rm.ScopeMetrics[0]
	if sm.Scope.Version != "1.2.3" || len(sm.Metrics) != 3 {
		t.Fatalf("scope %+v metrics %d", sm.Scope, len(sm.Metrics))
	}
	g := sm.Metrics[0].GetGauge()
	if g == nil || g.DataPoints[0].GetAsDouble() != 0.5 || g.DataPoints[0].TimeUnixNano != 100e9 || g.DataPoints[0].StartTimeUnixNano != 0 {
		t.Errorf("gauge = %v", g)
	}
	c := sm.Metrics[1].GetSum()
	if c == nil || !c.IsMonotonic || c.AggregationTemporality != metricspb.AggregationTemporality_AGGREGATION_TEMPORALITY_CUMULATIVE || c.DataPoints[0].StartTimeUnixNano != 10e9 {
		t.Errorf("counter = %v", c)
	}
	if u := sm.Metrics[2].GetSum(); u == nil || u.IsMonotonic {
		t.Errorf("updown = %v", u)
	}
}

func TestBufferEvictsOldestBySizeAndAge(t *testing.T) {
	now := time.Unix(1000, 0)
	q := NewBuffer(10, time.Hour)
	q.now = func() time.Time { return now }
	q.Push(Batch{ID: "a", Body: make([]byte, 4), Points: 1, Created: now})
	q.Push(Batch{ID: "b", Body: make([]byte, 4), Points: 2, Created: now})
	q.Push(Batch{ID: "c", Body: make([]byte, 4), Points: 3, Created: now}) // 12 > 10: drop a
	if b, _ := q.Peek(); b.ID != "b" {
		t.Fatalf("head = %s, want b", b.ID)
	}
	if n, by, d := q.Stats(); n != 2 || by != 8 || d != 1 {
		t.Fatalf("stats = %d %d %d", n, by, d)
	}
	now = now.Add(2 * time.Hour) // both expire
	if _, ok := q.Peek(); ok {
		t.Fatal("expired batches still returned")
	}
	if _, _, d := q.Stats(); d != 6 {
		t.Fatalf("dropped = %d, want 6", d)
	}
	q.Push(Batch{ID: "d", Body: []byte{1}, Points: 1, Created: now})
	q.Remove("d")
	if n, by, _ := q.Stats(); n != 0 || by != 0 {
		t.Fatalf("after remove: %d %d", n, by)
	}
}

type fakeServer struct {
	mu       sync.Mutex
	statuses []int
	headers  []http.Header
	body     []byte
	retryAft string
}

func (f *fakeServer) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.headers = append(f.headers, r.Header.Clone())
	code := http.StatusOK
	if len(f.statuses) > 0 {
		code, f.statuses = f.statuses[0], f.statuses[1:]
	}
	if code == http.StatusServiceUnavailable && f.retryAft != "" {
		w.Header().Set("Retry-After", f.retryAft)
	}
	w.WriteHeader(code)
	if code == http.StatusOK {
		_, _ = w.Write(f.body)
	}
}

func newSender(url string, q *Buffer, sleeps *[]time.Duration) *Sender {
	s := &Sender{
		URL: url, Key: func() string { return "k1" }, UserAgent: "test", Client: http.DefaultClient,
		Buffer: q, Log: slog.New(slog.NewTextHandler(io.Discard, nil)), Stats: &Stats{},
		BaseDelay: time.Millisecond, MaxDelay: 4 * time.Millisecond,
	}
	s.sleep = func(ctx context.Context, d time.Duration) error {
		*sleeps = append(*sleeps, d)
		return ctx.Err()
	}
	return s
}

func TestSenderRetriesSameBatchThenSucceeds(t *testing.T) {
	fs := &fakeServer{statuses: []int{503, 503, 200}, retryAft: "7"}
	srv := httptest.NewServer(fs)
	defer srv.Close()
	q := NewBuffer(1<<20, time.Hour)
	q.Push(Batch{ID: "batch-1", Body: []byte("x"), Points: 5, Created: time.Now()})
	var sleeps []time.Duration
	s := newSender(srv.URL, q, &sleeps)
	ctx, cancel := context.WithCancel(context.Background())
	done := make(chan struct{})
	go func() { s.Run(ctx); close(done) }()
	deadline := time.Now().Add(5 * time.Second)
	for s.Stats.SentBatches.Load() == 0 && time.Now().Before(deadline) {
		time.Sleep(5 * time.Millisecond)
	}
	cancel()
	<-done
	if s.Stats.SentBatches.Load() != 1 || s.Stats.SentPoints.Load() != 5 || s.Stats.FailedSends.Load() != 2 {
		t.Fatalf("stats sent=%d points=%d failed=%d", s.Stats.SentBatches.Load(), s.Stats.SentPoints.Load(), s.Stats.FailedSends.Load())
	}
	if len(sleeps) != 2 || sleeps[0] != 7*time.Second {
		t.Fatalf("sleeps = %v (Retry-After must win)", sleeps)
	}
	fs.mu.Lock()
	defer fs.mu.Unlock()
	for _, h := range fs.headers {
		if h.Get(BatchIDHeader) != "batch-1" || h.Get("Authorization") != "Bearer k1" ||
			h.Get("Content-Encoding") != "gzip" || h.Get("Content-Type") != "application/x-protobuf" {
			t.Fatalf("headers = %v", h)
		}
	}
	if n, _, _ := q.Stats(); n != 0 {
		t.Fatal("batch not removed")
	}
}

func TestSenderDropsOnPermanentError(t *testing.T) {
	srv := httptest.NewServer(&fakeServer{statuses: []int{400}})
	defer srv.Close()
	q := NewBuffer(1<<20, time.Hour)
	q.Push(Batch{ID: "bad", Body: []byte("x"), Points: 3, Created: time.Now()})
	var sleeps []time.Duration
	s := newSender(srv.URL, q, &sleeps)
	if left := s.Flush(context.Background()); left != 0 {
		t.Fatalf("left = %d", left)
	}
	if s.Stats.RejectedPoints.Load() != 3 || len(sleeps) != 0 {
		t.Fatalf("rejected=%d sleeps=%v", s.Stats.RejectedPoints.Load(), sleeps)
	}
}

// A server whose database is briefly down may answer 500; the batch must be kept
// and retried (regression: metrics were lost during a PostgreSQL outage), but not forever.
func TestSenderRetriesServerErrorForALimitedTime(t *testing.T) {
	fs := &fakeServer{statuses: []int{500, 500, 200}}
	srv := httptest.NewServer(fs)
	defer srv.Close()
	q := NewBuffer(1<<20, time.Hour)
	q.Push(Batch{ID: "a", Body: []byte("x"), Points: 4, Created: time.Now()})
	var sleeps []time.Duration
	s := newSender(srv.URL, q, &sleeps)
	ctx, cancel := context.WithCancel(context.Background())
	done := make(chan struct{})
	go func() { s.Run(ctx); close(done) }()
	deadline := time.Now().Add(5 * time.Second)
	for s.Stats.SentBatches.Load() == 0 && time.Now().Before(deadline) {
		time.Sleep(5 * time.Millisecond)
	}
	cancel()
	<-done
	if s.Stats.SentPoints.Load() != 4 || s.Stats.RejectedPoints.Load() != 0 || s.Stats.FailedSends.Load() != 2 {
		t.Fatalf("sent=%d rejected=%d failed=%d", s.Stats.SentPoints.Load(), s.Stats.RejectedPoints.Load(), s.Stats.FailedSends.Load())
	}

	// Past ServerErrorRetry the batch is given up.
	srv2 := httptest.NewServer(&fakeServer{statuses: []int{500, 500}})
	defer srv2.Close()
	q2 := NewBuffer(1<<20, time.Hour)
	q2.Push(Batch{ID: "poison", Body: []byte("x"), Points: 2, Created: time.Now()})
	s2 := newSender(srv2.URL, q2, &sleeps)
	clock := time.Unix(1000, 0)
	s2.now = func() time.Time { return clock }
	s2.ServerErrorRetry = time.Minute
	if left := s2.Flush(context.Background()); left != 1 {
		t.Fatalf("first 500 must keep the batch, left = %d", left)
	}
	clock = clock.Add(2 * time.Minute)
	if left := s2.Flush(context.Background()); left != 0 || s2.Stats.RejectedPoints.Load() != 2 {
		t.Fatalf("after the retry window: left = %d rejected = %d", left, s2.Stats.RejectedPoints.Load())
	}
}

func TestSenderFlushStopsOnRetryableError(t *testing.T) {
	srv := httptest.NewServer(&fakeServer{statuses: []int{503}})
	defer srv.Close()
	q := NewBuffer(1<<20, time.Hour)
	q.Push(Batch{ID: "a", Body: []byte("x"), Points: 1, Created: time.Now()})
	q.Push(Batch{ID: "b", Body: []byte("x"), Points: 1, Created: time.Now()})
	var sleeps []time.Duration
	if left := newSender(srv.URL, q, &sleeps).Flush(context.Background()); left != 2 {
		t.Fatalf("left = %d, want 2", left)
	}
}

func TestSenderNetworkErrorIsRetried(t *testing.T) {
	srv := httptest.NewServer(&fakeServer{})
	url := srv.URL
	srv.Close() // connection refused
	q := NewBuffer(1<<20, time.Hour)
	q.Push(Batch{ID: "a", Body: []byte("x"), Points: 1, Created: time.Now()})
	var sleeps []time.Duration
	s := newSender(url, q, &sleeps)
	ctx, cancel := context.WithCancel(context.Background())
	s.sleep = func(context.Context, time.Duration) error { cancel(); return context.Canceled }
	s.Run(ctx)
	if n, _, _ := q.Stats(); n != 1 || s.Stats.FailedSends.Load() != 1 {
		t.Fatalf("buffered=%d failed=%d", n, s.Stats.FailedSends.Load())
	}
}

func TestPartialSuccess(t *testing.T) {
	var inner []byte
	inner = protowire.AppendTag(inner, 1, protowire.VarintType)
	inner = protowire.AppendVarint(inner, 4)
	inner = protowire.AppendTag(inner, 2, protowire.BytesType)
	inner = protowire.AppendString(inner, "too old")
	var resp []byte
	resp = protowire.AppendTag(resp, 1, protowire.BytesType)
	resp = protowire.AppendBytes(resp, inner)
	if n, msg := parsePartialSuccess(resp); n != 4 || msg != "too old" {
		t.Fatalf("got %d %q", n, msg)
	}
	if n, _ := parsePartialSuccess([]byte{0xff}); n != 0 {
		t.Fatal("garbage must parse as 0")
	}

	srv := httptest.NewServer(&fakeServer{body: resp})
	defer srv.Close()
	q := NewBuffer(1<<20, time.Hour)
	q.Push(Batch{ID: "a", Body: []byte("x"), Points: 10, Created: time.Now()})
	var sleeps []time.Duration
	s := newSender(srv.URL, q, &sleeps)
	s.Flush(context.Background())
	if s.Stats.RejectedPoints.Load() != 4 || s.Stats.SentBatches.Load() != 1 {
		t.Fatalf("rejected=%d sent=%d", s.Stats.RejectedPoints.Load(), s.Stats.SentBatches.Load())
	}
}

func TestBackoffBounds(t *testing.T) {
	s := &Sender{BaseDelay: time.Second, MaxDelay: 5 * time.Minute}
	for a := 0; a < 40; a++ {
		d := s.backoff(a)
		ceil := min(time.Second<<min(a, 20), 5*time.Minute)
		if d <= 0 || d > ceil {
			t.Fatalf("attempt %d: %v outside (0, %v]", a, d, ceil)
		}
	}
	if parseRetryAfter("30") != 30*time.Second || parseRetryAfter("bogus") != 0 || parseRetryAfter("99999") != 10*time.Minute {
		t.Fatal("parseRetryAfter")
	}
}
