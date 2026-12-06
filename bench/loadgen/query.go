package main

import (
	"bytes"
	"context"
	"encoding/json"
	"flag"
	"fmt"
	"io"
	"math/rand/v2"
	"net/http"
	"net/http/cookiejar"
	"net/url"
	"os"
	"sync"
	"time"
)

// QueryResult is what a query run writes as JSON.
type QueryResult struct {
	Concurrency int                     `json:"concurrency"`
	Seconds     float64                 `json:"duration_s"`
	Requests    int64                   `json:"requests"`
	Errors      int64                   `json:"errors"`
	PerSecond   float64                 `json:"requests_per_s"`
	Endpoints   map[string]QueryLatency `json:"endpoints"`
}

type QueryLatency struct {
	Requests  int                `json:"requests"`
	Errors    int                `json:"errors"`
	LatencyMs map[string]float64 `json:"latency_ms"`
}

// runQuery signs in like the dashboard and requests, in a loop per virtual user,
// the queries a person browsing hosts and logs makes. Each request is timed on
// its own; errors (non-2xx) are counted and excluded from latency.
func runQuery(ctx context.Context, args []string) error {
	fs := flag.NewFlagSet("query", flag.ExitOnError)
	server := fs.String("server", "http://127.0.0.1:8080", "Hostlight base URL")
	user := fs.String("user", "", "user name")
	password := fs.String("password", "", "password (or env BENCH_PASSWORD)")
	keysFile := fs.String("keys", "keys.json", "keys.json from 'enroll' (host ids)")
	duration := fs.Duration("duration", time.Minute, "how long to run")
	conc := fs.Int("concurrency", 4, "virtual users")
	ranges := fs.String("ranges", "1h,24h,7d", "time ranges for host charts")
	logs := fs.Bool("logs", true, "include log search and histogram")
	out := fs.String("out", "", "result JSON file")
	_ = fs.Parse(args)
	if *password == "" {
		*password = os.Getenv("BENCH_PASSWORD")
	}
	keys, err := loadKeys(*keysFile)
	if err != nil {
		return err
	}
	base := trimSlash(*server)
	jar, _ := cookiejar.New(nil)
	client := &http.Client{Jar: jar, Timeout: 60 * time.Second, Transport: &http.Transport{Proxy: nil, MaxIdleConnsPerHost: 64}}
	login, _ := json.Marshal(map[string]string{"user_name": *user, "password": *password})
	req, _ := http.NewRequestWithContext(ctx, http.MethodPost, base+"/api/v1/auth/login", bytes.NewReader(login))
	req.Header.Set("Content-Type", "application/json")
	req.Header.Set("X-Hostlight-Client", "bench")
	resp, err := client.Do(req)
	if err != nil {
		return err
	}
	resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		return fmt.Errorf("sign-in: HTTP %d", resp.StatusCode)
	}

	rangeList := splitComma(*ranges)
	type sample struct {
		name string
		ms   float64
		ok   bool
	}
	var mu sync.Mutex
	samples := map[string][]float64{}
	errs := map[string]int{}
	var total, errors int64
	record := func(s sample) {
		mu.Lock()
		defer mu.Unlock()
		total++
		if s.ok {
			samples[s.name] = append(samples[s.name], s.ms)
		} else {
			errs[s.name]++
			errors++
		}
	}
	get := func(name, path string) {
		r, _ := http.NewRequestWithContext(ctx, http.MethodGet, base+path, nil)
		r.Header.Set("X-Hostlight-Client", "bench")
		start := time.Now()
		resp, err := client.Do(r)
		if err != nil {
			record(sample{name: name})
			return
		}
		_, _ = io.Copy(io.Discard, resp.Body)
		resp.Body.Close()
		record(sample{name: name, ms: float64(time.Since(start).Microseconds()) / 1000, ok: resp.StatusCode == http.StatusOK})
	}

	runCtx, cancel := context.WithTimeout(ctx, *duration)
	defer cancel()
	started := time.Now()
	var wg sync.WaitGroup
	for w := 0; w < *conc; w++ {
		wg.Add(1)
		go func(w int) {
			defer wg.Done()
			rnd := rand.New(rand.NewPCG(uint64(w), 42))
			for runCtx.Err() == nil {
				k := keys[rnd.IntN(len(keys))]
				get("host_list", "/api/v1/hosts")
				for _, rg := range rangeList {
					q := url.Values{"range": {rg}, "metric": {"bench.metric.00", "bench.metric.01"}, "group_by": {"core"}, "agg": {"avg"}}
					get("host_chart_"+rg, "/api/v1/hosts/"+k.AgentID+"/timeseries?"+q.Encode())
				}
				if *logs {
					get("log_search_1h", "/api/v1/logs?"+url.Values{"q": {"status=500 level:error"}, "range": {"1h"}, "limit": {"100"}}.Encode())
					get("log_histogram_1h", "/api/v1/logs/histogram?"+url.Values{"q": {"host:" + k.Host}, "range": {"1h"}}.Encode())
				}
			}
		}(w)
	}
	wg.Wait()
	secs := time.Since(started).Seconds()
	res := QueryResult{Concurrency: *conc, Seconds: round(secs), Requests: total, Errors: errors, PerSecond: round(float64(total) / secs), Endpoints: map[string]QueryLatency{}}
	for name, v := range samples {
		res.Endpoints[name] = QueryLatency{Requests: len(v) + errs[name], Errors: errs[name], LatencyMs: Percentiles(v)}
	}
	for name, n := range errs {
		if _, ok := res.Endpoints[name]; !ok {
			res.Endpoints[name] = QueryLatency{Requests: n, Errors: n}
		}
	}
	fmt.Fprintf(os.Stderr, "query: %d requests (%.1f/s), %d errors\n", total, res.PerSecond, errors)
	return writeJSON(*out, res)
}

func splitComma(s string) []string {
	var out []string
	for _, p := range bytes.Split([]byte(s), []byte(",")) {
		if t := string(bytes.TrimSpace(p)); t != "" {
			out = append(out, t)
		}
	}
	return out
}
