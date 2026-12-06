package main

import (
	"context"
	"io"
	"net/http"
	"net/http/httptest"
	"sync/atomic"
	"testing"
	"time"

	"google.golang.org/protobuf/encoding/protowire"
)

func TestPercentiles(t *testing.T) {
	v := make([]float64, 100)
	for i := range v {
		v[i] = float64(i + 1)
	}
	p := Percentiles(v)
	if p["p50"] != 50 || p["p95"] != 95 || p["p99"] != 99 || p["max"] != 100 {
		t.Fatalf("unexpected %v", p)
	}
}

func TestPartialSuccess(t *testing.T) {
	inner := protowire.AppendTag(nil, 1, protowire.VarintType)
	inner = protowire.AppendVarint(inner, 7)
	inner = protowire.AppendTag(inner, 2, protowire.BytesType)
	inner = protowire.AppendString(inner, "too old")
	b := protowire.AppendTag(nil, 1, protowire.BytesType)
	b = protowire.AppendBytes(b, inner)
	if got := partialSuccessRejected(b); got != 7 {
		t.Fatalf("got %d", got)
	}
	if partialSuccessRejected(nil) != 0 {
		t.Fatal("empty response")
	}
}

func TestSendRetriesWithTheSameBatchIDUntilAcknowledged(t *testing.T) {
	var calls atomic.Int32
	ids := make(chan string, 10)
	srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		_, _ = io.Copy(io.Discard, r.Body)
		ids <- r.Header.Get("X-Hostlight-Batch-Id")
		if calls.Add(1) < 3 {
			w.Header().Set("Retry-After", "10")
			w.WriteHeader(http.StatusServiceUnavailable)
			return
		}
		w.WriteHeader(http.StatusOK)
	}))
	defer srv.Close()
	tg := &Target{URL: srv.URL, Key: "k", BatchIDs: true, Client: srv.Client(), MaxDelay: 50 * time.Millisecond}
	st := NewStats()
	if err := tg.Send(context.Background(), st, []byte("x"), "batch-0001", 60); err != nil {
		t.Fatal(err)
	}
	close(ids)
	for id := range ids {
		if id != "batch-0001" {
			t.Fatalf("batch id %q", id)
		}
	}
	if st.Acked.Load() != 60 || st.FailedAttempt.Load() != 2 || st.Attempts.Load() != 3 {
		t.Fatalf("acked %d failed %d attempts %d", st.Acked.Load(), st.FailedAttempt.Load(), st.Attempts.Load())
	}
}

func TestGeneratorIsDeterministic(t *testing.T) {
	g := newGenerator("metrics", "run1", 60, 0)
	ts := time.Unix(1_800_000_000, 0)
	a, b := g.batch(3, 1, ts), g.batch(3, 1, ts)
	if a.ID != b.ID || a.Items != 60 || string(a.Body) != string(b.Body) {
		t.Fatal("metrics batches differ")
	}
	l := newGenerator("logs", "run1", 0, 100).batch(2, 5, ts)
	if l.Items != 100 || l.ID != "run1-2-5" {
		t.Fatalf("logs batch %v %d", l.ID, l.Items)
	}
}
