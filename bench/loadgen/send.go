package main

import (
	"bytes"
	"compress/gzip"
	"context"
	"errors"
	"fmt"
	"io"
	"math"
	"net/http"
	"sort"
	"strconv"
	"sync"
	"sync/atomic"
	"time"

	"google.golang.org/protobuf/encoding/protowire"
)

// Target is an OTLP/HTTP endpoint. Key and BatchID are Hostlight specifics: other
// backends get the same bodies without them.
type Target struct {
	URL      string
	Key      string // bearer token, empty for backends without auth
	BatchIDs bool   // send X-Hostlight-Batch-Id so retries are deduplicated
	Client   *http.Client
	MaxDelay time.Duration // longest wait between retries
}

// Stats are shared by every sender of one run.
type Stats struct {
	Requests      atomic.Int64 // acknowledged requests
	Attempts      atomic.Int64 // all HTTP attempts, including retries
	FailedAttempt atomic.Int64 // attempts that failed and were retried
	Acked         atomic.Int64 // points or records acknowledged and not rejected
	Rejected      atomic.Int64 // points or records refused by partial success
	GaveUp        atomic.Int64 // points or records never acknowledged before the drain deadline

	mu        sync.Mutex
	latencies []float64 // milliseconds per acknowledged request (last attempt only)
	timeline  map[int64]*Second
	statuses  map[string]int64
}

// Second is one second of the run timeline, for recovery measurements.
type Second struct {
	Acked    int64 `json:"acked"`
	Failures int64 `json:"failures"`
}

func NewStats() *Stats {
	return &Stats{timeline: map[int64]*Second{}, statuses: map[string]int64{}}
}

func (s *Stats) record(at time.Time, ok bool, points int64, latency time.Duration, status string) {
	s.mu.Lock()
	defer s.mu.Unlock()
	sec := at.Unix()
	b := s.timeline[sec]
	if b == nil {
		b = &Second{}
		s.timeline[sec] = b
	}
	s.statuses[status]++
	if ok {
		b.Acked += points
		s.latencies = append(s.latencies, float64(latency.Microseconds())/1000)
	} else {
		b.Failures++
	}
}

// Percentiles returns p50, p95, p99 and max of the acknowledged request latencies.
func Percentiles(values []float64) map[string]float64 {
	if len(values) == 0 {
		return map[string]float64{}
	}
	v := append([]float64(nil), values...)
	sort.Float64s(v)
	q := func(p float64) float64 {
		i := int(math.Ceil(p*float64(len(v)))) - 1
		if i < 0 {
			i = 0
		}
		return round(v[i])
	}
	sum := 0.0
	for _, x := range v {
		sum += x
	}
	return map[string]float64{"p50": q(0.50), "p95": q(0.95), "p99": q(0.99), "max": round(v[len(v)-1]), "mean": round(sum / float64(len(v)))}
}

func round(x float64) float64 { return math.Round(x*100) / 100 }

// Send posts one batch until it is acknowledged, refused for good, or ctx ends.
// It returns the number of rejected items reported by partial success.
func (t *Target) Send(ctx context.Context, st *Stats, body []byte, batchID string, items int64) error {
	delay := 100 * time.Millisecond
	for {
		start := time.Now()
		status, rejected, retryAfter, err := t.post(ctx, body, batchID)
		lat := time.Since(start)
		st.Attempts.Add(1)
		switch {
		case err == nil && status >= 200 && status < 300:
			st.Requests.Add(1)
			st.Acked.Add(items - rejected)
			st.Rejected.Add(rejected)
			st.record(time.Now(), true, items-rejected, lat, strconv.Itoa(status))
			return nil
		case err == nil && status >= 400 && status < 500 && status != 408 && status != 429:
			st.Rejected.Add(items)
			st.record(time.Now(), false, 0, lat, strconv.Itoa(status))
			return fmt.Errorf("permanent HTTP %d", status)
		}
		label := strconv.Itoa(status)
		if err != nil {
			label = "error"
		}
		st.FailedAttempt.Add(1)
		st.record(time.Now(), false, 0, lat, label)
		wait := delay
		if retryAfter > 0 && retryAfter < wait {
			// Honour Retry-After only up to our own cap, so recovery time is measured
			// to within MaxDelay instead of the server's suggestion.
			wait = retryAfter
		}
		select {
		case <-ctx.Done():
			st.GaveUp.Add(items)
			return ctx.Err()
		case <-time.After(wait):
		}
		delay *= 2
		if delay > t.MaxDelay {
			delay = t.MaxDelay
		}
	}
}

func (t *Target) post(ctx context.Context, body []byte, batchID string) (status int, rejected int64, retryAfter time.Duration, err error) {
	req, err := http.NewRequestWithContext(ctx, http.MethodPost, t.URL, bytes.NewReader(body))
	if err != nil {
		return 0, 0, 0, err
	}
	req.Header.Set("Content-Type", "application/x-protobuf")
	req.Header.Set("Content-Encoding", "gzip")
	req.Header.Set("User-Agent", "hostlight-loadgen/1")
	if t.Key != "" {
		req.Header.Set("Authorization", "Bearer "+t.Key)
	}
	if t.BatchIDs && batchID != "" {
		req.Header.Set("X-Hostlight-Batch-Id", batchID)
	}
	resp, err := t.Client.Do(req)
	if err != nil {
		return 0, 0, 0, err
	}
	defer resp.Body.Close()
	data, _ := io.ReadAll(io.LimitReader(resp.Body, 1<<20))
	if s := resp.Header.Get("Retry-After"); s != "" {
		if n, e := strconv.Atoi(s); e == nil {
			retryAfter = time.Duration(n) * time.Second
		}
	}
	if resp.StatusCode >= 200 && resp.StatusCode < 300 && resp.Header.Get("Content-Type") == "application/x-protobuf" {
		rejected = partialSuccessRejected(data)
	}
	return resp.StatusCode, rejected, retryAfter, nil
}

// partialSuccessRejected reads field 1 (partial_success) → field 1 (rejected count)
// of an Export*ServiceResponse without importing the collector packages.
func partialSuccessRejected(b []byte) int64 {
	for len(b) > 0 {
		num, typ, n := protowire.ConsumeTag(b)
		if n < 0 {
			return 0
		}
		b = b[n:]
		if num == 1 && typ == protowire.BytesType {
			inner, m := protowire.ConsumeBytes(b)
			if m < 0 {
				return 0
			}
			for len(inner) > 0 {
				f, t, k := protowire.ConsumeTag(inner)
				if k < 0 {
					return 0
				}
				inner = inner[k:]
				if f == 1 && t == protowire.VarintType {
					v, _ := protowire.ConsumeVarint(inner)
					return int64(v)
				}
				k = protowire.ConsumeFieldValue(f, t, inner)
				if k < 0 {
					return 0
				}
				inner = inner[k:]
			}
			return 0
		}
		m := protowire.ConsumeFieldValue(num, typ, b)
		if m < 0 {
			return 0
		}
		b = b[m:]
	}
	return 0
}

func gz(raw []byte) []byte {
	var buf bytes.Buffer
	zw, _ := gzip.NewWriterLevel(&buf, gzip.BestSpeed)
	_, _ = zw.Write(raw)
	_ = zw.Close()
	return buf.Bytes()
}

var errUsage = errors.New("usage")
