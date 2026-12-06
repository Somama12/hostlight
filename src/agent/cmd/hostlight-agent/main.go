// Command hostlight-agent collects host metrics and sends them to a Hostlight
// server over OTLP/HTTP.
package main

import (
	"context"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"io"
	"log/slog"
	"os"
	"os/signal"
	"runtime"
	"syscall"
	"text/tabwriter"
	"time"

	"github.com/somama12/hostlight/src/agent/internal/agent"
	"github.com/somama12/hostlight/src/agent/internal/config"
)

// version is set at build time with -ldflags "-X main.version=...".
var version = "0.0.0-dev"

const usage = `Usage: hostlight-agent <command> [flags]

Commands:
	run       Enroll if needed, then collect and send metrics and logs until stopped
	collect   Collect once (two samples, 1 s apart) and print the metrics
	version   Print the version

Flags for run and collect:
	-config path   Configuration file (default /etc/hostlight/agent.yaml if it exists)
	-json          collect: print JSON instead of a table

Environment variables (override the file): HOSTLIGHT_SERVER_URL,
HOSTLIGHT_ENROLLMENT_TOKEN, HOSTLIGHT_ENROLLMENT_TOKEN_FILE, HOSTLIGHT_STATE_DIR,
HOSTLIGHT_INTERVAL, HOSTLIGHT_INSECURE, HOSTLIGHT_CA_FILE, HOSTLIGHT_HOST_PROC,
HOSTLIGHT_HOST_SYS, HOSTLIGHT_HOST_ROOT, HOSTLIGHT_LOG_LEVEL,
HOSTLIGHT_LOG_FILES (comma-separated globs), HOSTLIGHT_JOURNALD (true/false).
`

func main() {
	os.Exit(run(os.Args[1:], os.Stdout, os.Stderr))
}

func run(args []string, stdout, stderr io.Writer) int {
	if len(args) == 0 {
		fmt.Fprint(stderr, usage)
		return 2
	}
	cmd, rest := args[0], args[1:]
	switch cmd {
	case "version", "--version", "-v":
		fmt.Fprintf(stdout, "hostlight-agent %s (%s/%s, %s)\n", version, runtime.GOOS, runtime.GOARCH, runtime.Version())
		return 0
	case "run", "collect":
	case "help", "-h", "--help":
		fmt.Fprint(stdout, usage)
		return 0
	default:
		fmt.Fprintf(stderr, "unknown command %q\n\n%s", cmd, usage)
		return 2
	}

	fl := flag.NewFlagSet(cmd, flag.ContinueOnError)
	fl.SetOutput(stderr)
	cfgPath := fl.String("config", "", "configuration file")
	asJSON := fl.Bool("json", false, "print JSON (collect)")
	if err := fl.Parse(rest); err != nil {
		return 2
	}
	if *cfgPath == "" {
		if _, err := os.Stat("/etc/hostlight/agent.yaml"); err == nil {
			*cfgPath = "/etc/hostlight/agent.yaml"
		}
	}
	if runtime.GOOS != "linux" {
		fmt.Fprintf(stderr, "hostlight-agent currently supports Linux only (this is %s)\n", runtime.GOOS)
		return 1
	}

	if cmd == "collect" {
		return collect(*cfgPath, *asJSON, stdout, stderr)
	}

	cfg, err := config.Load(*cfgPath, os.Getenv)
	if err != nil {
		fmt.Fprintf(stderr, "invalid configuration:\n%v\n", err)
		return 2
	}
	log := newLogger(stderr, cfg.LogLevel)
	a, err := agent.New(cfg, version, log)
	if err != nil {
		log.Error("startup failed", "error", err)
		return 1
	}
	ctx, stop := signal.NotifyContext(context.Background(), syscall.SIGINT, syscall.SIGTERM)
	defer stop()
	if err := a.Run(ctx); err != nil && !errors.Is(err, context.Canceled) {
		log.Error("agent stopped", "error", err)
		return 1
	}
	return 0
}

func newLogger(w io.Writer, level string) *slog.Logger {
	var l slog.Level
	_ = l.UnmarshalText([]byte(level))
	return slog.New(slog.NewTextHandler(w, &slog.HandlerOptions{Level: l}))
}

// collect prints one sample; it needs no server, so it is a quick way to check
// what the agent sees on a host.
func collect(cfgPath string, asJSON bool, stdout, stderr io.Writer) int {
	cfg, err := config.Load(cfgPath, func(k string) string {
		if k == "HOSTLIGHT_SERVER_URL" && os.Getenv(k) == "" {
			return "https://collect-only.invalid" // collect does not contact a server
		}
		return os.Getenv(k)
	})
	if err != nil {
		fmt.Fprintf(stderr, "invalid configuration:\n%v\n", err)
		return 2
	}
	a := agent.NewForCollectOnly(cfg, newLogger(stderr, cfg.LogLevel))
	a.Collect(time.Now()) // prime rate-based collectors (CPU utilization)
	time.Sleep(time.Second)
	ms := a.Collect(time.Now())
	if asJSON {
		enc := json.NewEncoder(stdout)
		enc.SetIndent("", "  ")
		_ = enc.Encode(struct {
			Host     any `json:"host"`
			Resource any `json:"resource"`
			Metrics  any `json:"metrics"`
		}{a.Host(), agent.Resource(a.Host(), "", cfg.Labels), ms})
		return 0
	}
	h := a.Host()
	fmt.Fprintf(stdout, "host %s (%s, kernel %s, %s, %d CPUs, %.1f GiB RAM)\n\n", h.HostName, h.OSDescription, h.KernelVersion, h.Arch, h.LogicalCPUs, float64(h.MemoryBytes)/(1<<30))
	tw := tabwriter.NewWriter(stdout, 0, 0, 2, ' ', 0)
	fmt.Fprintln(tw, "METRIC\tATTRIBUTES\tVALUE\tUNIT")
	for _, m := range ms {
		for _, p := range m.Points {
			attrs := ""
			for i, at := range p.Attrs {
				if i > 0 {
					attrs += " "
				}
				attrs += at.Key + "=" + at.Value
			}
			fmt.Fprintf(tw, "%s\t%s\t%.6g\t%s\n", m.Name, attrs, p.Value, m.Unit)
		}
	}
	_ = tw.Flush()
	return 0
}
