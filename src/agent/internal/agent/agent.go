// Package agent runs the collection, export and heartbeat loops.
package agent

import (
	"context"
	"crypto/rand"
	"crypto/tls"
	"crypto/x509"
	"encoding/hex"
	"errors"
	"fmt"
	"log/slog"
	"net/http"
	"os"
	"path/filepath"
	"regexp"
	"sort"
	"sync/atomic"
	"time"

	"github.com/somama12/hostlight/src/agent/internal/collector"
	"github.com/somama12/hostlight/src/agent/internal/config"
	"github.com/somama12/hostlight/src/agent/internal/enroll"
	"github.com/somama12/hostlight/src/agent/internal/export"
	"github.com/somama12/hostlight/src/agent/internal/hostinfo"
	"github.com/somama12/hostlight/src/agent/internal/logs"
	"github.com/somama12/hostlight/src/agent/internal/metrics"
	"github.com/somama12/hostlight/src/agent/internal/procfs"
)

// HeartbeatInterval is how often the agent reports liveness.
const HeartbeatInterval = 60 * time.Second

// ShutdownFlushTimeout bounds the final flush on SIGTERM.
const ShutdownFlushTimeout = 10 * time.Second

// Agent is a configured host agent.
type Agent struct {
	cfg        *config.Config
	version    string
	log        *slog.Logger
	fs         procfs.FS
	collectors []collector.Collector
	httpClient *http.Client
	buffer     *export.Buffer
	stats      *export.Stats
	started    time.Time
	host       hostinfo.Info
	creds      *enroll.Credentials
	logs       *logs.Service
	logStats   *export.Stats

	collectErrors  atomic.Uint64
	lastCollectDur atomic.Int64
}

// New builds an agent from cfg.
func New(cfg *config.Config, version string, log *slog.Logger) (*Agent, error) {
	hc, err := httpClient(cfg)
	if err != nil {
		return nil, err
	}
	fs := procfs.FS{Proc: cfg.HostProc, Sys: cfg.HostSys, Root: cfg.HostRoot}
	return &Agent{
		cfg: cfg, version: version, log: log, fs: fs,
		collectors: collector.Defaults(CollectorOptions(cfg)),
		httpClient: hc,
		buffer:     export.NewBuffer(cfg.Buffer.MaxBytes, cfg.Buffer.MaxAge),
		stats:      &export.Stats{},
		started:    time.Now(),
	}, nil
}

// CollectorOptions maps configuration onto collector options.
func CollectorOptions(cfg *config.Config) collector.Options {
	o := collector.DefaultOptions()
	o.FS = procfs.FS{Proc: cfg.HostProc, Sys: cfg.HostSys, Root: cfg.HostRoot}
	if c := cfg.Collectors.ExcludeInterfaces; c != nil {
		o.ExcludeInterfaces = c
	}
	if c := cfg.Collectors.ExcludeDisks; c != nil {
		o.ExcludeDisks = c
	}
	if c := cfg.Collectors.ExcludeFSTypes; c != nil {
		o.ExcludeFSTypes = c
	}
	if c := cfg.Collectors.ExcludeMountPrefixes; c != nil {
		o.ExcludeMountPrefixes = c
	}
	return o
}

func httpClient(cfg *config.Config) (*http.Client, error) {
	tr := http.DefaultTransport.(*http.Transport).Clone()
	tr.TLSClientConfig = &tls.Config{MinVersion: tls.VersionTLS12}
	if cfg.CAFile != "" {
		pem, err := os.ReadFile(cfg.CAFile)
		if err != nil {
			return nil, fmt.Errorf("read ca_file: %w", err)
		}
		pool, err := x509.SystemCertPool()
		if err != nil {
			pool = x509.NewCertPool()
		}
		if !pool.AppendCertsFromPEM(pem) {
			return nil, errors.New("ca_file contains no PEM certificates")
		}
		tr.TLSClientConfig.RootCAs = pool
	}
	tr.MaxIdleConnsPerHost = 2
	return &http.Client{Transport: tr, Timeout: 60 * time.Second}, nil
}

func (a *Agent) userAgent() string { return "hostlight-agent/" + a.version }

// Run enrolls if needed and runs until ctx is cancelled, then flushes.
func (a *Agent) Run(ctx context.Context) error {
	a.host = hostinfo.Read(a.fs)
	if !hostinfo.HasMachineID(a.fs) {
		a.log.Warn("no /etc/machine-id found; using an id derived from the hostname", "host_id", a.host.MachineID)
	}
	if err := a.ensureEnrolled(ctx); err != nil {
		return err
	}
	a.log.Info("agent started", "version", a.version, "agent_id", a.creds.AgentID, "server", a.cfg.ServerURL,
		"interval", a.cfg.Interval, "host", a.host.HostName)

	sender := &export.Sender{
		URL: a.cfg.ServerURL + "/v1/metrics", Key: func() string { return a.creds.AgentKey },
		UserAgent: a.userAgent(), Client: a.httpClient, Buffer: a.buffer, Log: a.log, Stats: a.stats,
	}
	senderCtx, stopSender := context.WithCancel(context.WithoutCancel(ctx))
	senderDone := make(chan struct{})
	go func() { sender.Run(senderCtx); close(senderDone) }()
	go a.heartbeatLoop(ctx)

	var logSender *export.Sender
	logsDone := make(chan struct{})
	logSenderDone := make(chan struct{})
	if a.cfg.Logs.Enabled() {
		svc, err := a.newLogService()
		if err != nil {
			stopSender()
			<-senderDone
			return fmt.Errorf("log collection: %w", err)
		}
		a.logs, a.logStats = svc, &export.Stats{}
		logSender = &export.Sender{
			URL: a.cfg.ServerURL + "/v1/logs", Key: func() string { return a.creds.AgentKey },
			UserAgent: a.userAgent(), Client: a.httpClient, Buffer: svc.Spool, Log: a.log.With("signal", "logs"), Stats: a.logStats,
		}
		go func() { svc.Run(ctx); close(logsDone) }()
		go func() { logSender.Run(senderCtx); close(logSenderDone) }()
	} else {
		close(logsDone)
		close(logSenderDone)
	}

	a.cycle()
	t := time.NewTicker(a.cfg.Interval)
	defer t.Stop()
loop:
	for {
		select {
		case <-ctx.Done():
			break loop
		case <-t.C:
			a.cycle()
		}
	}

	a.log.Info("shutting down; flushing buffered data", "timeout", ShutdownFlushTimeout)
	<-logsDone // sources stopped, collected records are in the spool
	stopSender()
	<-senderDone
	<-logSenderDone
	fctx, cancel := context.WithTimeout(context.Background(), ShutdownFlushTimeout)
	defer cancel()
	leftLogs := make(chan int, 1)
	go func() {
		if logSender == nil {
			leftLogs <- 0
			return
		}
		leftLogs <- logSender.Flush(fctx)
	}()
	if left := sender.Flush(fctx); left > 0 {
		a.log.Warn("exiting with unsent metrics", "batches", left)
	}
	if left := <-leftLogs; left > 0 {
		a.log.Info("log batches stay in the spool and are sent after the next start", "batches", left)
	}
	return nil
}

func (a *Agent) newLogService() (*logs.Service, error) {
	files := make([]logs.FileConfig, 0, len(a.cfg.Logs.Files))
	for _, f := range a.cfg.Logs.Files {
		fc := logs.FileConfig{Paths: f.Paths, Exclude: f.Exclude, Service: f.Service, StartAtEnd: f.StartAt != "beginning", Attributes: f.Attributes}
		if f.MultilineStart != "" {
			fc.MultilineStart = regexp.MustCompile(f.MultilineStart) // validated with the configuration
		}
		files = append(files, fc)
	}
	j := a.cfg.Logs.Journald
	return logs.NewService(logs.Options{
		StateDir: a.cfg.StateDir, SpoolMaxBytes: a.cfg.Logs.SpoolMaxBytes, Files: files,
		Journald: j.Enabled, JournalUnits: j.Units, JournalAtEnd: j.StartAt != "beginning", JournalDir: j.Directory,
		Resource: func() []metrics.Attr { return Resource(a.host, a.creds.AgentID, a.cfg.Labels) },
		Version:  a.version, Log: a.log.With("signal", "logs"),
	})
}

func (a *Agent) ensureEnrolled(ctx context.Context) error {
	creds, err := enroll.LoadCredentials(a.cfg.StateDir)
	if err == nil {
		if creds.ServerURL != "" && creds.ServerURL != a.cfg.ServerURL {
			a.log.Warn("credentials were issued by a different server URL", "credentials_server", creds.ServerURL, "server", a.cfg.ServerURL)
		}
		a.creds = creds
		return nil
	}
	if !errors.Is(err, enroll.ErrNotEnrolled) {
		return err
	}
	if a.cfg.EnrollmentToken == "" {
		return fmt.Errorf("agent is not enrolled and no enrollment token is configured (state dir %s)", a.cfg.StateDir)
	}
	c := &enroll.Client{ServerURL: a.cfg.ServerURL, HTTP: a.httpClient, UserAgent: a.userAgent()}
	delay := time.Second
	for {
		creds, err := c.Enroll(ctx, a.cfg.EnrollmentToken, a.version, a.host)
		if err == nil {
			if err := enroll.SaveCredentials(a.cfg.StateDir, creds); err != nil {
				return fmt.Errorf("save credentials: %w", err)
			}
			a.log.Info("enrolled", "agent_id", creds.AgentID)
			a.creds = creds
			return nil
		}
		if errors.Is(err, enroll.ErrUnauthorized) {
			return err // a bad token will not become good by retrying
		}
		a.log.Warn("enrollment failed, retrying", "error", err, "retry_in", delay)
		select {
		case <-ctx.Done():
			return ctx.Err()
		case <-time.After(delay):
		}
		delay = min(delay*2, 5*time.Minute)
	}
}

func (a *Agent) heartbeatLoop(ctx context.Context) {
	c := &enroll.Client{ServerURL: a.cfg.ServerURL, HTTP: a.httpClient, UserAgent: a.userAgent()}
	t := time.NewTicker(HeartbeatInterval)
	defer t.Stop()
	for {
		st := a.status()
		if err := c.Heartbeat(ctx, a.creds.AgentKey, a.version, a.host, st); err != nil && ctx.Err() == nil {
			if errors.Is(err, enroll.ErrUnauthorized) {
				a.log.Error("heartbeat failed: the server no longer accepts this agent's key", "error", err,
					"hint", "the agent was revoked, or this host was enrolled again by another agent; stop this agent, or delete "+
						filepath.Join(a.cfg.StateDir, "credentials.json")+" and restart it with a new enrollment token")
			} else {
				a.log.Warn("heartbeat failed", "error", err)
			}
		}
		select {
		case <-ctx.Done():
			return
		case <-t.C:
		}
	}
}

func (a *Agent) status() enroll.Status {
	n, b, dropped := a.buffer.Stats()
	return enroll.Status{
		BufferedBatches: n, BufferedBytes: b, DroppedPoints: dropped,
		SentPoints: a.stats.SentPoints.Load(), FailedSends: a.stats.FailedSends.Load(), RejectedPoints: a.stats.RejectedPoints.Load(),
	}
}

// Resource returns the OTLP resource attributes. Only stable identity goes
// here (each distinct attribute set is a separate series on the server);
// OS and version details travel in heartbeats instead.
func Resource(host hostinfo.Info, agentID string, labels map[string]string) []metrics.Attr {
	attrs := []metrics.Attr{
		{Key: "service.name", Value: "hostlight-agent"},
		{Key: "host.name", Value: host.HostName},
		{Key: "host.id", Value: host.MachineID},
		{Key: "host.arch", Value: host.Arch},
		{Key: "os.type", Value: host.OSType},
	}
	if agentID != "" {
		attrs = append(attrs, metrics.Attr{Key: "hostlight.agent.id", Value: agentID})
	}
	keys := make([]string, 0, len(labels))
	for k := range labels {
		keys = append(keys, k)
	}
	sort.Strings(keys)
	for _, k := range keys {
		attrs = append(attrs, metrics.Attr{Key: k, Value: labels[k]})
	}
	return attrs
}

// Collect runs one collection and returns host metrics plus agent health metrics.
func (a *Agent) Collect(now time.Time) []metrics.Metric {
	bootTime := a.started
	if s, err := a.fs.ReadStat(); err == nil {
		bootTime = s.BootTime
	}
	t0 := time.Now()
	b := metrics.NewBuilder(now, bootTime)
	for _, err := range collector.CollectAll(a.collectors, b) {
		a.collectErrors.Add(1)
		a.log.Warn("collector failed", "error", err)
	}
	a.lastCollectDur.Store(int64(time.Since(t0)))
	return append(b.Metrics(), a.healthMetrics(now)...)
}

func (a *Agent) healthMetrics(now time.Time) []metrics.Metric {
	b := metrics.NewBuilder(now, a.started)
	if s, err := a.fs.ReadSelf(); err == nil {
		b.Add("hostlight.agent.memory.rss", "By", "Resident memory of the agent process.", metrics.Gauge, s.RSSBytes)
		b.Add("hostlight.agent.cpu.time", "s", "CPU time used by the agent process.", metrics.Counter, s.CPUSeconds)
	}
	n, by, dropped := a.buffer.Stats()
	b.Add("hostlight.agent.buffer.batches", "{batch}", "Batches waiting to be sent.", metrics.Gauge, float64(n))
	b.Add("hostlight.agent.buffer.size", "By", "Bytes waiting to be sent.", metrics.Gauge, float64(by))
	b.Add("hostlight.agent.dropped_points", "{point}", "Points dropped because the buffer was full or too old.", metrics.Counter, float64(dropped))
	b.Add("hostlight.agent.rejected_points", "{point}", "Points the server refused.", metrics.Counter, float64(a.stats.RejectedPoints.Load()))
	b.Add("hostlight.agent.export.points", "{point}", "Points delivered to the server.", metrics.Counter, float64(a.stats.SentPoints.Load()))
	b.Add("hostlight.agent.export.failures", "{attempt}", "Failed delivery attempts that will be retried.", metrics.Counter, float64(a.stats.FailedSends.Load()))
	b.Add("hostlight.agent.collect.errors", "{error}", "Collector errors.", metrics.Counter, float64(a.collectErrors.Load()))
	b.Add("hostlight.agent.collect.duration", "s", "Duration of the last collection.", metrics.Gauge, time.Duration(a.lastCollectDur.Load()).Seconds())
	b.Add("hostlight.agent.uptime", "s", "Seconds since the agent started.", metrics.Gauge, now.Sub(a.started).Seconds())
	if a.logs != nil {
		n, bytes := a.logs.Spool.Stats()
		b.Add("hostlight.agent.logs.read", "{record}", "Log records read from files and the journal.", metrics.Counter, float64(a.logs.Pipeline.Read.Load()))
		b.Add("hostlight.agent.logs.exported", "{record}", "Log records delivered to the server.", metrics.Counter, float64(a.logStats.SentPoints.Load()))
		b.Add("hostlight.agent.logs.rejected", "{record}", "Log records the server refused.", metrics.Counter, float64(a.logStats.RejectedPoints.Load()))
		b.Add("hostlight.agent.logs.dropped", "{record}", "Log records lost because the spool could not be written.", metrics.Counter, float64(a.logs.Pipeline.Dropped.Load()))
		b.Add("hostlight.agent.logs.spool.batches", "{batch}", "Log batches waiting in the spool.", metrics.Gauge, float64(n))
		b.Add("hostlight.agent.logs.spool.size", "By", "Bytes waiting in the log spool.", metrics.Gauge, float64(bytes))
	}
	return b.Metrics()
}

// cycle collects once and queues the encoded batch.
func (a *Agent) cycle() {
	now := time.Now()
	ms := a.Collect(now)
	body, err := export.Marshal(export.Encode(Resource(a.host, a.creds.AgentID, a.cfg.Labels), ms, a.version))
	if err != nil {
		a.log.Error("encode failed", "error", err)
		return
	}
	a.buffer.Push(export.Batch{ID: newBatchID(), Body: body, Points: metrics.PointCount(ms), Created: now})
	a.log.Debug("collected", "points", metrics.PointCount(ms), "bytes", len(body))
}

func newBatchID() string {
	var b [16]byte
	_, _ = rand.Read(b[:])
	return hex.EncodeToString(b[:])
}

// NewForCollectOnly builds an agent that can only Collect (used by the "collect" command).
func NewForCollectOnly(cfg *config.Config, log *slog.Logger) *Agent {
	fs := procfs.FS{Proc: cfg.HostProc, Sys: cfg.HostSys, Root: cfg.HostRoot}
	return &Agent{cfg: cfg, log: log, fs: fs, collectors: collector.Defaults(CollectorOptions(cfg)),
		buffer: export.NewBuffer(1<<20, time.Hour), stats: &export.Stats{}, started: time.Now(), host: hostinfo.Read(fs)}
}

// Host returns the host information.
func (a *Agent) Host() hostinfo.Info { return a.host }
