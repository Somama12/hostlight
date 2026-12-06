package main

import (
	"bytes"
	"context"
	"encoding/json"
	"flag"
	"fmt"
	"io"
	"net/http"
	"os"
	"strconv"
	"time"
)

// runEnroll enrolls simulated hosts through the real enrollment API and saves
// their keys. The server limits enrollment to 30 per minute per address, so this
// waits on 429 answers.
func runEnroll(ctx context.Context, args []string) error {
	fs := flag.NewFlagSet("enroll", flag.ExitOnError)
	server := fs.String("server", "http://127.0.0.1:8080", "Hostlight base URL")
	token := fs.String("token", "", "enrollment token (create it with --max-uses N)")
	hosts := fs.Int("hosts", 50, "hosts to enroll")
	out := fs.String("out", "keys.json", "output file")
	_ = fs.Parse(args)
	if *token == "" {
		return fmt.Errorf("%w: -token is required", errUsage)
	}
	keys := make([]Key, 0, *hosts)
	for h := 0; h < *hosts; h++ {
		body, _ := json.Marshal(map[string]any{
			"token": *token, "agent_version": "loadgen",
			"host": map[string]any{
				"host_name": hostName(h), "machine_id": fmt.Sprintf("bench-machine-%04d", h), "os_type": "linux",
				"os_name": "Benchmark", "os_description": "simulated host (bench/loadgen)", "arch": "amd64", "logical_cpus": 4,
				"memory_bytes": 8 << 30,
			},
		})
		for {
			req, _ := http.NewRequestWithContext(ctx, http.MethodPost, trimSlash(*server)+"/api/v1/agents/enroll", bytes.NewReader(body))
			req.Header.Set("Content-Type", "application/json")
			resp, err := http.DefaultClient.Do(req)
			if err != nil {
				return err
			}
			data, _ := io.ReadAll(resp.Body)
			resp.Body.Close()
			if resp.StatusCode == http.StatusTooManyRequests {
				wait := 5 * time.Second
				if n, e := strconv.Atoi(resp.Header.Get("Retry-After")); e == nil && n > 0 {
					wait = time.Duration(n) * time.Second
				}
				select {
				case <-ctx.Done():
					return ctx.Err()
				case <-time.After(wait):
				}
				continue
			}
			if resp.StatusCode != http.StatusOK {
				return fmt.Errorf("enroll %s: HTTP %d: %s", hostName(h), resp.StatusCode, data)
			}
			var r struct {
				AgentID  string `json:"agent_id"`
				AgentKey string `json:"agent_key"`
			}
			if err := json.Unmarshal(data, &r); err != nil {
				return err
			}
			keys = append(keys, Key{Host: hostName(h), AgentID: r.AgentID, AgentKey: r.AgentKey})
			break
		}
	}
	data, _ := json.MarshalIndent(keys, "", "  ")
	fmt.Fprintf(os.Stderr, "enrolled %d hosts\n", len(keys))
	return os.WriteFile(*out, data, 0o600)
}
