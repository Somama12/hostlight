// Command loadgen generates reproducible OTLP metric and log workloads for the
// Hostlight benchmark suite (bench/README.md), and measures query latency.
//
// Every value is derived from the host index, series index and timestamp, so two
// runs with the same flags send the same data. Batches are retried with the same
// batch id until acknowledged, exactly like the agent, so the stored row count
// can be compared with what was acknowledged to find drops and duplicates.
package main

import (
	"context"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"net/http"
	"os"
	"os/signal"
	"strings"
	"sync"
	"syscall"
	"time"
)

func main() {
	if len(os.Args) < 2 {
		usage()
	}
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()
	var err error
	switch os.Args[1] {
	case "enroll":
		err = runEnroll(ctx, os.Args[2:])
	case "metrics", "logs":
		err = runIngest(ctx, os.Args[1], os.Args[2:])
	case "query":
		err = runQuery(ctx, os.Args[2:])
	default:
		usage()
	}
	if err != nil {
		fmt.Fprintln(os.Stderr, "loadgen:", err)
		if errors.Is(err, errUsage) {
			os.Exit(2)
		}
		os.Exit(1)
	}
}

func usage() {
	fmt.Fprintln(os.Stderr, `usage:
  loadgen enroll  -server URL -token TOKEN -hosts N -out keys.json
  loadgen metrics -url URL [-keys keys.json] -hosts N -series S -interval 10s -duration 5m [-mode steady|max -concurrency C] -out result.json
  loadgen logs    -url URL [-keys keys.json] -hosts N -rate LINES_PER_S -batch B -duration 5m [-mode steady|max -concurrency C] -out result.json
  loadgen query   -server URL -user U -password P -duration 2m -concurrency C -out result.json`)
	os.Exit(2)
}

// IngestResult is what metrics and logs runs write as JSON.
type IngestResult struct {
	Kind            string             `json:"kind"`
	Mode            string             `json:"mode"`
	URL             string             `json:"url"`
	RunID           string             `json:"run_id"`
	Hosts           int                `json:"hosts"`
	Series          int                `json:"series_per_host,omitempty"`
	BatchRecords    int                `json:"records_per_batch,omitempty"`
	IntervalSeconds float64            `json:"interval_s,omitempty"`
	TargetRate      float64            `json:"target_rate_per_s,omitempty"`
	Concurrency     int                `json:"concurrency,omitempty"`
	StartedAt       time.Time          `json:"started_at"`
	GenerateEndedAt time.Time          `json:"generate_ended_at"`
	EndedAt         time.Time          `json:"ended_at"`
	GenerateSeconds float64            `json:"generate_s"`
	Offered         int64              `json:"offered"`
	Acked           int64              `json:"acked"`
	Rejected        int64              `json:"rejected"`
	GaveUp          int64              `json:"gave_up"`
	Requests        int64              `json:"requests"`
	Attempts        int64              `json:"attempts"`
	FailedAttempts  int64              `json:"failed_attempts"`
	AckedPerSecond  float64            `json:"acked_per_s"`
	LatencyMs       map[string]float64 `json:"request_latency_ms"`
	Statuses        map[string]int64   `json:"statuses"`
	Timeline        []TimelinePoint    `json:"timeline"`
}

type TimelinePoint struct {
	T int64 `json:"t"`
	Second
}

func runIngest(ctx context.Context, kind string, args []string) error {
	fs := flag.NewFlagSet(kind, flag.ExitOnError)
	url := fs.String("url", "", "OTLP/HTTP endpoint, e.g. http://127.0.0.1:8080/v1/metrics")
	keysFile := fs.String("keys", "", "keys.json from 'enroll' (Hostlight); empty for backends without auth")
	hosts := fs.Int("hosts", 50, "simulated hosts")
	series := fs.Int("series", 60, "metrics: series per host (multiple of 4)")
	interval := fs.Duration("interval", 10*time.Second, "steady: send interval per host")
	rate := fs.Float64("rate", 1000, "logs steady: lines per second over all hosts")
	batch := fs.Int("batch", 100, "logs: records per request")
	duration := fs.Duration("duration", time.Minute, "how long to generate")
	drain := fs.Duration("drain", 3*time.Minute, "how long to keep retrying unacknowledged batches after generating stops")
	mode := fs.String("mode", "steady", "steady (fixed rate) or max (as fast as acknowledged)")
	conc := fs.Int("concurrency", 8, "max: concurrent senders")
	maxDelay := fs.Duration("max-retry-delay", 2*time.Second, "longest wait between retries")
	runID := fs.String("run-id", fmt.Sprintf("r%d", time.Now().Unix()), "run id (batch id prefix)")
	out := fs.String("out", "", "result JSON file (default stdout)")
	_ = fs.Parse(args)
	if *mode == "max" && (*conc < 1 || *conc > *hosts) {
		return fmt.Errorf("%w: -concurrency must be 1 to -hosts", errUsage)
	}
	if *url == "" || *hosts < 1 || (kind == "metrics" && (*series < 4 || *series%4 != 0)) || *batch < 1 {
		return fmt.Errorf("%w: -url, -hosts and -series (multiple of 4) are required", errUsage)
	}
	var keys []Key
	if *keysFile != "" {
		var err error
		if keys, err = loadKeys(*keysFile); err != nil {
			return err
		}
		if len(keys) < *hosts {
			return fmt.Errorf("%s has %d keys, need %d", *keysFile, len(keys), *hosts)
		}
	}
	client := &http.Client{Timeout: 30 * time.Second, Transport: &http.Transport{
		MaxIdleConnsPerHost: 256, MaxConnsPerHost: 512, IdleConnTimeout: 90 * time.Second, Proxy: nil,
	}}
	targets := make([]*Target, *hosts)
	for i := range targets {
		t := &Target{URL: *url, Client: client, MaxDelay: *maxDelay}
		if keys != nil {
			t.Key, t.BatchIDs = keys[i].AgentKey, true
		}
		targets[i] = t
	}

	st := NewStats()
	var offered int64
	var offeredMu sync.Mutex
	addOffered := func(n int64) { offeredMu.Lock(); offered += n; offeredMu.Unlock() }

	gen := newGenerator(kind, *runID, *series, *batch)
	started := time.Now()
	genCtx, genCancel := context.WithTimeout(ctx, *duration)
	defer genCancel()
	var genEnded time.Time
	var wg sync.WaitGroup

	switch *mode {
	case "steady":
		perHostInterval := *interval
		if kind == "logs" {
			// Each host sends one batch every interval, so rate = hosts * batch / interval.
			perHostInterval = time.Duration(float64(time.Second) * float64(*hosts) * float64(*batch) / *rate)
		}
		var sendWG sync.WaitGroup
		drainCtx, drainCancel := context.WithCancel(context.Background())
		defer drainCancel()
		for h := 0; h < *hosts; h++ {
			queue := make(chan Batch, 100_000)
			wg.Add(1)
			go func(h int) {
				defer wg.Done()
				defer close(queue)
				// Stagger hosts over the interval like independent agents.
				offset := time.Duration(int64(perHostInterval) * int64(h) / int64(*hosts))
				select {
				case <-genCtx.Done():
					return
				case <-time.After(offset):
				}
				tick := time.NewTicker(perHostInterval)
				defer tick.Stop()
				for seq := 0; ; seq++ {
					b := gen.batch(h, seq, time.Now())
					addOffered(b.Items)
					queue <- b
					select {
					case <-genCtx.Done():
						return
					case <-tick.C:
					}
				}
			}(h)
			sendWG.Add(1)
			go func(h int) {
				defer sendWG.Done()
				for b := range queue {
					_ = targets[h].Send(drainCtx, st, b.Body, b.ID, b.Items)
				}
			}(h)
		}
		wg.Wait()
		genEnded = time.Now()
		done := make(chan struct{})
		go func() { sendWG.Wait(); close(done) }()
		select {
		case <-done:
		case <-time.After(*drain):
			drainCancel()
			<-done
		}
	case "max":
		drainCtx, drainCancel := context.WithCancel(context.Background())
		defer drainCancel()
		for w := 0; w < *conc; w++ {
			wg.Add(1)
			go func(w int) {
				defer wg.Done()
				seqs := map[int]int{}
				last := map[int]time.Time{}
				var owned []int // worker w owns hosts w, w+conc, ... so a host's batches stay in order
				for h := w; h < *hosts; h += *conc {
					owned = append(owned, h)
				}
				for i := 0; genCtx.Err() == nil; i++ {
					h := owned[i%len(owned)]
					ts := time.Now().Truncate(time.Millisecond)
					if !ts.After(last[h]) {
						ts = last[h].Add(time.Millisecond)
					}
					last[h] = ts
					b := gen.batch(h, seqs[h], ts)
					seqs[h]++
					addOffered(b.Items)
					_ = targets[h].Send(drainCtx, st, b.Body, b.ID, b.Items)
				}
			}(w)
		}
		done := make(chan struct{})
		go func() { wg.Wait(); close(done) }()
		<-genCtx.Done()
		genEnded = time.Now()
		select {
		case <-done:
		case <-time.After(*drain):
			drainCancel()
			<-done
		}
	default:
		return fmt.Errorf("%w: -mode must be steady or max", errUsage)
	}
	ended := time.Now()

	res := IngestResult{
		Kind: kind, Mode: *mode, URL: *url, RunID: *runID, Hosts: *hosts, Concurrency: *conc,
		StartedAt: started.UTC(), GenerateEndedAt: genEnded.UTC(), EndedAt: ended.UTC(),
		GenerateSeconds: round(genEnded.Sub(started).Seconds()),
		Offered:         offered, Acked: st.Acked.Load(), Rejected: st.Rejected.Load(), GaveUp: st.GaveUp.Load(),
		Requests: st.Requests.Load(), Attempts: st.Attempts.Load(), FailedAttempts: st.FailedAttempt.Load(),
	}
	if kind == "metrics" {
		res.Series = *series
	} else {
		res.BatchRecords = *batch
	}
	if *mode == "steady" {
		if kind == "metrics" {
			res.IntervalSeconds = interval.Seconds()
		} else {
			res.TargetRate = *rate
		}
		res.Concurrency = 0
	}
	// Throughput counts what was acknowledged while generating, so the drain phase
	// (retries after an outage) does not inflate it.
	st.mu.Lock()
	var ackedDuring int64
	for sec, b := range st.timeline {
		if sec < genEnded.Unix() {
			ackedDuring += b.Acked
		}
		res.Timeline = append(res.Timeline, TimelinePoint{T: sec, Second: *b})
	}
	res.LatencyMs = Percentiles(st.latencies)
	res.Statuses = st.statuses
	st.mu.Unlock()
	sortTimeline(res.Timeline)
	if s := genEnded.Sub(started).Seconds(); s > 0 {
		res.AckedPerSecond = round(float64(ackedDuring) / s)
	}
	fmt.Fprintf(os.Stderr, "%s %s: offered %d, acked %d (%.0f/s), rejected %d, gave up %d, failed attempts %d, p95 %.1f ms\n",
		kind, *mode, res.Offered, res.Acked, res.AckedPerSecond, res.Rejected, res.GaveUp, res.FailedAttempts, res.LatencyMs["p95"])
	return writeJSON(*out, res)
}

func sortTimeline(t []TimelinePoint) {
	for i := 1; i < len(t); i++ {
		for j := i; j > 0 && t[j].T < t[j-1].T; j-- {
			t[j], t[j-1] = t[j-1], t[j]
		}
	}
}

func writeJSON(path string, v any) error {
	data, err := json.MarshalIndent(v, "", "  ")
	if err != nil {
		return err
	}
	if path == "" {
		_, err = os.Stdout.Write(append(data, '\n'))
		return err
	}
	return os.WriteFile(path, append(data, '\n'), 0o644)
}

// Key is one enrolled simulated host.
type Key struct {
	Host     string `json:"host"`
	AgentID  string `json:"agent_id"`
	AgentKey string `json:"agent_key"`
}

func loadKeys(path string) ([]Key, error) {
	data, err := os.ReadFile(path)
	if err != nil {
		return nil, err
	}
	var keys []Key
	return keys, json.Unmarshal(data, &keys)
}

func hostName(h int) string { return fmt.Sprintf("bench-host-%03d", h) }

func trimSlash(s string) string { return strings.TrimRight(s, "/") }
