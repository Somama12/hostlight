package export

import (
	"bytes"
	"context"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"math/rand/v2"
	"net/http"
	"strconv"
	"sync/atomic"
	"time"

	"google.golang.org/protobuf/encoding/protowire"
)

// BatchIDHeader carries the batch id. The server uses it as the ClickHouse
// deduplication token, so a retried batch is stored once.
const BatchIDHeader = "X-Hostlight-Batch-Id"

// Stats are cumulative delivery counters.
type Stats struct {
	SentBatches    atomic.Uint64
	SentPoints     atomic.Uint64
	FailedSends    atomic.Uint64 // attempts that failed and will be retried
	RejectedPoints atomic.Uint64 // points the server refused permanently
}

// Queue holds batches waiting to be sent: the in-memory Buffer for metrics, a disk
// spool for logs. Peek returns the oldest batch; Remove deletes it once delivered
// or refused for good.
type Queue interface {
	Peek() (Batch, bool)
	Remove(id string)
	Ready() <-chan struct{}
	Len() int
}

// Sender delivers queued batches to an OTLP/HTTP endpoint.
type Sender struct {
	URL       string // full URL of the endpoint, e.g. https://host/v1/metrics
	Key       func() string
	UserAgent string
	Client    *http.Client
	Buffer    Queue
	Log       *slog.Logger
	Stats     *Stats

	BaseDelay time.Duration // default 1 s
	MaxDelay  time.Duration // default 1 min, so hosts come back soon after a server outage
	// ServerErrorRetry is how long one batch is retried while the server answers
	// 500 Internal Server Error (default 15 min). OTLP treats 500 as permanent, but a
	// server whose database is briefly down may answer it, and dropping the batch
	// would lose data; a batch the server can never accept is still dropped in the end.
	ServerErrorRetry time.Duration
	sleep            func(ctx context.Context, d time.Duration) error
	now              func() time.Time

	failingID    string    // batch that last failed with 500
	failingSince time.Time // when it first did
}

type result struct {
	retry       bool
	serverError bool // HTTP 500: retried for ServerErrorRetry, then dropped
	retryAfter  time.Duration
	err         error
}

// Run sends batches until ctx is cancelled.
func (s *Sender) Run(ctx context.Context) {
	s.defaults()
	attempt := 0
	for {
		b, ok := s.Buffer.Peek()
		if !ok {
			select {
			case <-ctx.Done():
				return
			case <-s.Buffer.Ready():
				continue
			}
		}
		r := s.send(ctx, b)
		if r.err == nil {
			if attempt > 0 {
				s.Log.Info("export recovered", "failed_attempts", attempt)
			}
			attempt = 0
			continue
		}
		if !r.retry {
			attempt = 0
			continue
		}
		if ctx.Err() != nil {
			return
		}
		s.Stats.FailedSends.Add(1)
		d := s.backoff(attempt)
		if r.retryAfter > 0 {
			d = r.retryAfter
		}
		attempt++
		s.Log.Warn("export failed, will retry", "error", r.err, "retry_in", d.Round(time.Millisecond), "attempt", attempt)
		if s.sleep(ctx, d) != nil {
			return
		}
	}
}

// Flush tries once to send everything buffered before ctx expires. It is used on
// shutdown. It returns the number of batches left unsent.
func (s *Sender) Flush(ctx context.Context) int {
	s.defaults()
	for ctx.Err() == nil {
		b, ok := s.Buffer.Peek()
		if !ok {
			return 0
		}
		if r := s.send(ctx, b); r.err != nil && r.retry {
			break
		}
	}
	return s.Buffer.Len()
}

func (s *Sender) defaults() {
	if s.BaseDelay == 0 {
		s.BaseDelay = time.Second
	}
	if s.MaxDelay == 0 {
		s.MaxDelay = time.Minute
	}
	if s.ServerErrorRetry == 0 {
		s.ServerErrorRetry = 15 * time.Minute
	}
	if s.sleep == nil {
		s.sleep = sleepCtx
	}
	if s.now == nil {
		s.now = time.Now
	}
	if s.Stats == nil {
		s.Stats = &Stats{}
	}
	if s.Log == nil {
		s.Log = slog.Default()
	}
}

// backoff returns an exponential delay with full jitter.
func (s *Sender) backoff(attempt int) time.Duration {
	ceil := s.BaseDelay << min(attempt, 20)
	if ceil > s.MaxDelay || ceil <= 0 {
		ceil = s.MaxDelay
	}
	return time.Duration(rand.Int64N(int64(ceil)) + 1)
}

// send posts one batch and removes it from the buffer unless it should be retried.
func (s *Sender) send(ctx context.Context, b Batch) result {
	r := s.post(ctx, b)
	if r.serverError {
		if s.failingID != b.ID {
			s.failingID, s.failingSince = b.ID, s.now()
		}
		r.retry = s.now().Sub(s.failingSince) < s.ServerErrorRetry
	}
	if r.err == nil {
		s.Buffer.Remove(b.ID)
		s.Stats.SentBatches.Add(1)
		s.Stats.SentPoints.Add(uint64(b.Points))
		return r
	}
	if !r.retry {
		s.Buffer.Remove(b.ID)
		s.Stats.RejectedPoints.Add(uint64(b.Points))
		s.Log.Error("server rejected batch; dropping it", "batch_id", b.ID, "points", b.Points, "error", r.err)
	}
	return r
}

func (s *Sender) post(ctx context.Context, b Batch) result {
	ctx, cancel := context.WithTimeout(ctx, 30*time.Second)
	defer cancel()
	req, err := http.NewRequestWithContext(ctx, http.MethodPost, s.URL, bytes.NewReader(b.Body))
	if err != nil {
		return result{err: err}
	}
	req.Header.Set("Content-Type", "application/x-protobuf")
	req.Header.Set("Content-Encoding", "gzip")
	req.Header.Set("Authorization", "Bearer "+s.Key())
	req.Header.Set(BatchIDHeader, b.ID)
	req.Header.Set("User-Agent", s.UserAgent)
	resp, err := s.Client.Do(req)
	if err != nil {
		return result{retry: true, err: err}
	}
	defer resp.Body.Close()
	body, _ := io.ReadAll(io.LimitReader(resp.Body, 64*1024))
	switch {
	case resp.StatusCode >= 200 && resp.StatusCode < 300:
		if n, msg := parsePartialSuccess(body); n > 0 {
			s.Stats.RejectedPoints.Add(uint64(n))
			s.Log.Warn("server rejected some data points", "rejected", n, "message", msg)
		}
		return result{}
	case resp.StatusCode == http.StatusTooManyRequests, resp.StatusCode == http.StatusBadGateway,
		resp.StatusCode == http.StatusServiceUnavailable, resp.StatusCode == http.StatusGatewayTimeout:
		// Retryable per the OTLP/HTTP specification.
		return result{retry: true, retryAfter: parseRetryAfter(resp.Header.Get("Retry-After")), err: httpError(resp.StatusCode, body)}
	case resp.StatusCode == http.StatusInternalServerError:
		return result{serverError: true, retryAfter: parseRetryAfter(resp.Header.Get("Retry-After")), err: httpError(resp.StatusCode, body)}
	default:
		return result{err: httpError(resp.StatusCode, body)}
	}
}

func httpError(code int, body []byte) error {
	msg := string(bytes.TrimSpace(body))
	if len(msg) > 300 {
		msg = msg[:300]
	}
	return fmt.Errorf("HTTP %d: %s", code, msg)
}

func parseRetryAfter(v string) time.Duration {
	if v == "" {
		return 0
	}
	if n, err := strconv.Atoi(v); err == nil && n >= 0 {
		return min(time.Duration(n)*time.Second, 10*time.Minute)
	}
	if t, err := http.ParseTime(v); err == nil {
		if d := time.Until(t); d > 0 {
			return min(d, 10*time.Minute)
		}
	}
	return 0
}

func sleepCtx(ctx context.Context, d time.Duration) error {
	t := time.NewTimer(d)
	defer t.Stop()
	select {
	case <-ctx.Done():
		return ctx.Err()
	case <-t.C:
		return nil
	}
}

// ErrNoKey is returned when no agent key is available.
var ErrNoKey = errors.New("no agent key")

// parsePartialSuccess decodes ExportMetricsServiceResponse.partial_success
// (field 1: rejected_data_points int64 = 1, error_message string = 2) with
// protowire, so the agent does not depend on the gRPC collector package.
// ExportLogsServiceResponse has the same layout (rejected_log_records).
func parsePartialSuccess(b []byte) (rejected int64, msg string) {
	for len(b) > 0 {
		num, typ, n := protowire.ConsumeTag(b)
		if n < 0 {
			return 0, ""
		}
		b = b[n:]
		if num == 1 && typ == protowire.BytesType {
			inner, n := protowire.ConsumeBytes(b)
			if n < 0 {
				return 0, ""
			}
			b = b[n:]
			for len(inner) > 0 {
				fnum, ftyp, m := protowire.ConsumeTag(inner)
				if m < 0 {
					return 0, ""
				}
				inner = inner[m:]
				switch {
				case fnum == 1 && ftyp == protowire.VarintType:
					v, m := protowire.ConsumeVarint(inner)
					if m < 0 {
						return 0, ""
					}
					rejected, inner = int64(v), inner[m:]
				case fnum == 2 && ftyp == protowire.BytesType:
					v, m := protowire.ConsumeBytes(inner)
					if m < 0 {
						return 0, ""
					}
					msg, inner = string(v), inner[m:]
				default:
					m := protowire.ConsumeFieldValue(fnum, ftyp, inner)
					if m < 0 {
						return 0, ""
					}
					inner = inner[m:]
				}
			}
			continue
		}
		m := protowire.ConsumeFieldValue(num, typ, b)
		if m < 0 {
			return 0, ""
		}
		b = b[m:]
	}
	return rejected, msg
}
