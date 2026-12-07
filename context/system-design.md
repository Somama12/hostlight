# System Design

> Authoritative technical architecture for Hostlight. The architecture and
> ADR-001 to ADR-012 were **accepted** by the maintainer on 2026-12-05. An accepted
> decision may only change through a new ADR that supersedes it, with the
> maintainer's approval. ADR-013 to ADR-015 (implementation-level choices made
> during M1) were reviewed against the code and accepted on 2026-12-04.
> ADR-016 (user accounts and sessions, M2.1) was accepted on 2026-12-06.
>
> Implemented so far: the Linux agent, agent enrollment, OTLP metrics ingestion
> and ClickHouse storage (M1); the Query module, host and time-series API and the
> web dashboard (M2); local user accounts, sessions and roles (M2.1). Sections
> marked *(planned)* are not built yet.

Last updated: 2026-12-05 · Stage: M2 (dashboard and query API, in review)

---

## 1. Goals and constraints

| Driver | Consequence for the design |
|---|---|
| Self-hosted by default, minimal operational complexity | Few moving parts. One application server, one telemetry store, one metadata store. Docker Compose is the supported install. |
| Small teams, modest hardware | Target the full stack running on **2 vCPU / 4 GB RAM** for a small fleet (target, not yet measured). |
| Standards over proprietary formats | OpenTelemetry Protocol (OTLP) is the only ingestion protocol. Any OTel SDK or Collector can send data. |
| Correctness and reliability | Ingestion acknowledges only after data is durably written. Agents buffer and retry with bounded memory. |
| No artificial feature restrictions | SSO, RBAC and audit logs are part of the open-source core (planned M7). |
| Maintainer background: C#/.NET, Azure, distributed systems | Server in ASP.NET Core. Go is used only where it is clearly the better tool (the host agent). |

Non-goals for the first releases: Kubernetes-native operation, multi-region
clustering, SaaS multi-tenancy, profiling, RUM/session replay, synthetic checks,
SIEM/security analytics.

## 2. System context

```mermaid
flowchart LR
    subgraph Hosts["Monitored hosts"]
        A1["Hostlight agent<br/>(Go, systemd)"]
    end
    subgraph Apps["Instrumented applications"]
        S1["OTel SDKs<br/>(.NET, Go, Java, Node, Python)"]
        C1["OTel Collector<br/>(optional, user-run)"]
    end
    U["Engineers<br/>(browser)"]
    N["Notification targets<br/>(email, Slack, Teams, webhook)"]

    subgraph HG["Hostlight deployment (Docker Compose)"]
        SRV["hostlight-server<br/>ASP.NET Core<br/>API + OTLP ingest + alerting + web UI"]
        CH[("ClickHouse<br/>metrics, logs<br/>(traces planned)")]
        PG[("PostgreSQL<br/>users, sessions, agents,<br/>alert rules, alert state, audit log")]
    end

    A1 -- "OTLP/HTTP + TLS<br/>agent key" --> SRV
    S1 -- "OTLP gRPC/HTTP<br/>ingest key" --> SRV
    C1 -- "OTLP" --> SRV
    U -- "HTTPS (SPA + REST)" --> SRV
    SRV --> CH
    SRV --> PG
    SRV -- "alerts" --> N
```

## 3. Components and responsibilities

### 3.1 `hostlight-server` (modular monolith, ASP.NET Core on .NET 10 LTS)

One deployable process with strictly separated internal modules. Modules talk
through interfaces in-process; none reaches into another's storage. This keeps
the option of splitting ingestion into its own service later (see ADR-001).

| Module | Responsibility |
|---|---|
| **Ingestion** | OTLP receivers (gRPC on 4317, HTTP/protobuf and HTTP/JSON on 4318) for metrics and logs [logs built, M3, ADR-018]. Authenticates agent/ingest keys, validates and normalizes payloads, enforces size and cardinality limits, writes to ClickHouse, then hands stored log records to live tail. |
| **Query** | REST API for host inventory views and time series [built, M2], log search, volume, filter values and live tail [built, M3, ADR-018]; trace queries later. Translates a constrained query model into parameterized ClickHouse SQL. Never accepts raw SQL from clients. Reads the inventory only through `IHostInventory` (implemented by the control plane). |
| **Control plane** | Users, sessions and roles [built, M2.1, `Hostlight.ControlPlane/Identity`], API keys, agent enrollment and inventory, environments, dashboards, notification channels. Persists in PostgreSQL. |
| **Alerting** | Rule evaluation loop, alert state machine, deduplication, notification dispatch with retries, silences [built, M4, ADR-017]. |
| **Web host** | Serves the compiled React SPA as static files [built, M2], plus health and readiness endpoints. |
| **Self-telemetry** | Emits the server's own metrics, traces and logs through the OTel .NET SDK. |

Solution layout (`src/server/Hostlight.slnx`; tests in `tests/server/`):

```text
src/server/
  Hostlight.Server/              # host: composition root, config, CLI, health checks      [built]
  Hostlight.Ingestion/           # OTLP receivers (HTTP + gRPC), validation, limits        [built]
  Hostlight.Query/               # host and time-series API, query model -> ClickHouse SQL [built]
  Hostlight.ControlPlane/        # agents and enrollment [built]; users, dashboards        (planned, M2)
  Hostlight.Alerting/            # rules, evaluator, state machine, outbox, notifiers      [built, M4]
  Hostlight.Storage.ClickHouse/  # schema migrations, RowBinary writer                     [built]
  Hostlight.Storage.Postgres/    # EF Core DbContext + migrations                          [built]
  Hostlight.Domain/              # shared domain types, no infrastructure deps             [built]
  proto/                         # OTLP .proto files vendored from opentelemetry-proto v1.9.0
tests/server/
  Hostlight.UnitTests/           # xUnit v3, no I/O
  Hostlight.IntegrationTests/    # xUnit v3 + Testcontainers: real PostgreSQL 18 and ClickHouse 26.8
```

Server CLI (same binary, used through `docker compose exec server /app/hostlight-server ...`):
`migrate`, `enrollment-token create [--ttl 24h] [--max-uses N]`, `agents list`,
`agents revoke <id>`, `healthcheck`. Administration moves to the UI and REST API
with user authentication in M2.

### 3.2 `hostlight-agent` (Go, single static binary)

* Collects host metrics on Linux first: CPU, memory, swap, disk usage, disk I/O,
  filesystem, network interfaces, load, uptime, host and OS info, and the agent's
  own health (CPU, RSS, buffer depth, send failures, dropped points).
* Collector interface per metric family. The Linux collectors read `/proc` and
  `/sys` directly (ADR-013); paths are configurable (`host_proc`, `host_sys`,
  `host_root`) so a containerized agent can read the host's file systems.
  Build tags isolate Linux-only code (`statfs_linux.go`).
* Metrics (OpenTelemetry semantic-convention names): `system.cpu.time`,
  `system.cpu.utilization` (by `cpu.mode`, aggregated over CPUs),
  `system.cpu.load_average.{1m,5m,15m}`, `system.cpu.logical.count`,
  `system.process.count`, `system.memory.usage|utilization|limit`,
  `system.memory.linux.available`, `system.paging.usage|utilization`,
  `system.uptime`, `system.filesystem.usage|utilization|inodes.usage` (real file
  systems only, one entry per device), `system.disk.io|operations|operation_time|io_time|pending_operations`
  (whole disks only), `system.network.io|packets|errors|dropped`. Agent health:
  `hostlight.agent.memory.rss`, `.cpu.time`, `.buffer.batches`, `.buffer.size`,
  `.dropped_points`, `.rejected_points`, `.export.points`, `.export.failures`,
  `.collect.errors`, `.collect.duration`, `.uptime`.
* Resource attributes carry only stable identity: `service.name`, `host.name`,
  `host.id` (`/etc/machine-id`), `host.arch`, `os.type`, `hostlight.agent.id`
  and user labels. OS release, kernel, CPU model and memory size go to the
  inventory through heartbeats (ADR-015).
* Exports OTLP/HTTP protobuf with gzip over TLS to `<server>/v1/metrics`, one
  batch per collection, with an `X-Hostlight-Batch-Id` header. The agent does not
  use the OpenTelemetry SDK; it encodes OTLP `MetricsData` directly (same wire
  format as `ExportMetricsServiceRequest`), which keeps gRPC out of the binary.
* Commands: `run`, `collect` (prints one sample, no server needed), `version`.
  Static binary, about 8.7 MB stripped (linux/amd64). Hardened systemd unit in
  `deploy/packaging/agent/`.
* Logs [built, M3, ADR-018]: tails files (globs, rotation by rename or
  copy-and-truncate, multiline) and journald (through `journalctl --output=json`),
  and ships OTLP logs to `/v1/logs` through a disk spool that stores read
  positions with each batch, so restarts and outages neither lose nor repeat lines.

### 3.3 Web UI (React + TypeScript + Vite SPA) [built, M2]

`src/web/`. Built in a Node stage of `server.Dockerfile` and copied to the
server's `wwwroot`; no Node.js process at runtime. React 19, TypeScript
(strict), TanStack Query (polling, previous data kept while refreshing) and
TanStack Router (time range and refresh interval in the URL), uPlot for time
series wrapped in `TimeSeriesChart`, Lucide icons, Inter and JetBrains Mono
self-hosted through Fontsource. Design tokens in `src/styles/tokens.css` mirror
`theme.md`. Radix UI (ADR-005) is not used yet because the current controls are
native buttons and selects; it comes in with the first menu, popover or modal.

* Routes: `/hosts` (overview), `/hosts/{id}` (host dashboard), `/` redirects.
* The server serves files from `wwwroot`, answers unknown non-file GET paths
  with `index.html` (client routing), keeps unknown `/api` and `/v1` paths as
  404, caches `/assets/*` (content-hashed) for a year and never caches
  `index.html`.
* Tests: Vitest + Testing Library next to the code (formatting, series and
  color assignment, API client, page states with a mocked `fetch`); Playwright
  tests in `src/web/e2e/` run against a real stack from `scripts/e2e.sh`.

### 3.4 Storage

* **ClickHouse**: all telemetry (metrics samples, logs, spans). Columnar,
  compressed, fast aggregation, TTL-based retention.
* **PostgreSQL**: transactional metadata (users, keys, agents, dashboards, alert
  rules, alert state and history, audit log). See ADR-004.

## 4. Data flow

### 4.1 Metrics ingestion (agent to storage)

```mermaid
sequenceDiagram
    participant Ag as Agent
    participant In as Ingestion (server)
    participant PG as PostgreSQL
    participant CH as ClickHouse

    Ag->>Ag: collect every 15 s (configurable 5 to 300 s)
    Ag->>Ag: append to bounded buffer
    Ag->>In: POST /v1/metrics (OTLP protobuf, gzip, Bearer agent key, batch id)
    In->>PG: verify key hash (cached: 60 s valid, 10 s invalid)
    In->>In: validate: size, timestamps, label count, cardinality budget
    In->>CH: INSERT (async_insert=1, wait_for_async_insert=1, dedup token = batch id)
    CH-->>In: ack after durable write
    In-->>Ag: 200 OK (or 429/503 with Retry-After)
    Ag->>Ag: drop batch from buffer only on 2xx
```

Decisions inside this flow:

* **Acknowledge after durable write.** The server holds no in-memory telemetry
  queue. ClickHouse server-side async inserts do the batching
  (`wait_for_async_insert=1`), so an acknowledged batch is on disk. This removes
  a whole class of data-loss and memory-growth bugs from the server. Throughput
  must be validated with a load test in M1; if it falls short, the fallback is
  an in-process bounded batcher that completes each request's task only after
  its batch is flushed.
* **Backpressure, not buffering.** When ClickHouse is slow or down, ingestion
  returns `429`/`503` with `Retry-After`. Agents hold the data.
* **Duplicates.** Retries carry the same batch id. The server uses
  `<agent id>-<batch id>` as the ClickHouse `insert_deduplication_token`; senders
  without the header (any OTel SDK or Collector) get `<agent id>-sha256-<body hash>`,
  so a byte-identical retry is also dropped. Background: on ClickHouse 26.8 a
  repeated async insert with the same token **is stored twice** by default,
  because non-replicated MergeTree tables keep no deduplication window and
  `async_insert_deduplicate` is off. `metric_samples` sets
  `non_replicated_deduplication_window = 1000` and the writer sends
  `async_insert_deduplicate = 1`. Verified by the integration test
  `Retried_batch_with_the_same_id_is_stored_once` and by `scripts/e2e.sh`, which
  fails on any duplicated (series, timestamp).
* **Series rows.** A series row is written the first time this server process
  sees it and then at most hourly (to advance `last_seen`), tracked in a bounded
  in-memory set (1 M entries). Samples are written every time.
* **Validation.** Gauges and sums are stored (int and double values). Histogram,
  exponential histogram and summary points, NaN/infinite values, points outside
  the time window, more than 64 attributes, attribute names over 128 or values
  over 2,048 characters, and metric names over 255 characters are refused and
  reported as OTLP partial success (`rejected_data_points` + message). Body
  limits: 8 MiB as sent, 32 MiB after gzip, 200,000 points per request (413).
* **Timestamps.** Points more than 1 h in the future or older than the retention
  window are rejected and counted; the agent logs a clock-skew warning.

### 4.2 Agent buffering and retries

* Bounded in-memory ring buffer, default 64 MB or 2 h of data, whichever comes
  first. When full, the **oldest** batches are dropped and a
  `hostlight.agent.dropped_points` counter is incremented and reported.
* Retries: exponential backoff starting at 1 s, factor 2, cap 5 min, full jitter.
  `Retry-After` from the server overrides the computed delay (capped at 10 min).
  Network errors and HTTP 429, 502, 503 and 504 are retried (the OTLP/HTTP
  retryable set); any other non-2xx answer drops the batch and counts its points
  in `hostlight.agent.rejected_points`, so one bad batch cannot block the queue.
* Optional disk-backed buffer is a later option (M5), not MVP.
* Graceful shutdown on SIGTERM: stop collecting, attempt one final flush with a
  10 s deadline, exit.

### 4.3 Query flow

UI requests go to `/api/v1/...`. The Query module builds parameterized SQL from
a typed query model (metrics, host, group-by, aggregation, step, time range).
As built in M2:

1. Resolve the window: a `range` preset or `from`/`to`; the step is the
   smallest of 30 s, 1, 2, 5, 10, 15, 30 min, 1, 2, 3, 6, 12, 24 h that gives
   about 240 points (at least 30 s, so 15 s agent samples never leave
   alternate buckets empty). Max range 15 days (raw retention), max 1500
   points.
2. Find the host's series in `metric_series` by metric name and the
   `hostlight.agent.id` label (which ingestion stamps from the authenticated
   agent, ADR-015). Cap: 500 series.
3. Read per-series buckets from `metric_samples` (avg, min, max, sum, first and
   last value with their timestamps), filtered by tenant, metric names, series
   ids and time, matching the table's sort key.
4. In .NET (`SeriesMath`, pure and unit-tested): align to the grid with `null`
   for missing buckets; gauges use the chosen aggregation; cumulative counters
   become per-second rates from the previous bucket's last sample, or from
   samples inside the bucket when there is no adjacent bucket; resets count as
   growth from zero; nothing is interpolated across gaps. Group by the
   requested labels (gauges averaged, sums and rates added). Cap: 50 lines.
5. Every ClickHouse read runs with `readonly=2`, `max_execution_time=15` and
   `max_result_rows=500000`.

Latest values for the host list and stat tiles come from one query per page:
`argMax(value, ts)` per series over the last 15 minutes, joined to series
labels. Host status: online if a sample arrived within 2 minutes; stale if
older samples or a live heartbeat exist; pending if never heard from; offline
otherwise; when ClickHouse is down the heartbeat (every 60 s) decides.

*Deferred:* the planned 1-minute and 1-hour rollups. Measured on 2026-12-05
with 64 million synthetic samples (10 hosts x 158 series x 7 days at 15 s),
raw reads answer a 7-day host panel in at most 153 ms and the whole 7-day host
page (9 queries) in 0.83 s sequentially; with every container pinned to 2 CPUs
and 5 clients reloading 7-day dashboards nonstop, p95 per panel was 0.47 s.
Rollups come back when ranges beyond 15 days or larger fleets need them.

### 4.4 Logs (M3, built; ADR-018) and traces (M6)

Both arrive via OTLP (`/v1/logs`, `/v1/traces`) through the same ingestion path,
limits and authentication. As built for logs:

1. **Agent.** Sources (file tailers, the journald reader) hand records with their
   new read position to a batcher (up to 2,000 records, 2 MiB or 1 s). Each batch
   is written to a disk spool file together with the positions it advances, then
   `checkpoints.json` is saved; on start-up positions found in spool files win
   over an older checkpoint file, so a crash between the two writes repeats
   nothing. The sender (same retry and backoff code as metrics) removes a spool
   file only after a 2xx or a permanent refusal. When the spool is full (256 MiB
   by default) the sources stop reading: the lines wait in the files and the
   journal instead of being dropped.
2. **Server.** `/v1/logs` (HTTP protobuf or JSON, gzip) and the gRPC
   `LogsService` authenticate the agent key, stamp `hostlight.agent.id` (host id)
   from the key, keep `service.name` and `host.name` from the resource, take the
   source from `log.file.path` or `hostlight.log.source`, map severity text to a
   number when the number is missing, cut bodies over 64 KiB and attributes over
   2,048 characters (marked `hostlight.truncated=true`), and refuse only records
   older than 7 days or more than 1 hour in the future (OTLP partial success).
   The batch id is the ClickHouse deduplication token, as for metrics; each record
   gets a deterministic id from the token and its position.
3. **Live tail.** After the durable write, rows go to an in-process hub; each
   live-tail connection has a filter and a bounded queue (5,000 records). A slow
   client loses records and is told how many; ingestion never waits for it.

## 5. API architecture

| Surface | Protocol | Auth | Notes |
|---|---|---|---|
| Telemetry ingest | OTLP gRPC :4317 (metrics and logs), OTLP HTTP `/v1/metrics` and `/v1/logs` on :4318 and :8080 | Agent key [built]; ingest key `hlik_` for SDKs and Collectors [built, M5]: write-only, no host identity (a sent `hostlight.agent.id` is dropped) | Standard OTLP so any SDK/Collector works. Protobuf or JSON, gzip or identity. Retryable failures: HTTP 503 + `Retry-After`, gRPC `UNAVAILABLE` |
| Agent control | REST `POST /api/v1/agents/enroll`, `POST /api/v1/agents/heartbeat` | Enrollment token, then agent key | JSON in snake_case. Enroll is rate limited to 30 requests/min per client IP. Errors are RFC 9457 problem details |
| UI and automation | REST `/api/v1/...` JSON. Built (M2): `GET /api/v1/hosts`, `/hosts/{id}`, `/hosts/{id}/metrics`, `/hosts/{id}/timeseries`; (M2.1): `/api/v1/auth/*`, `/api/v1/users`; (M4): `/api/v1/alerts/{signals,active,history,rules,channels,deliveries,silences}`; (M3): `/api/v1/logs`, `/logs/histogram`, `/logs/facets`, `/logs/tail` (server-sent events); (M5): `/api/v1/ingest-keys` (admin) (see `docs/api/`) | Session cookie with roles (M2.1, ADR-016); API keys for automation planned | Versioned; OpenAPI document generated from code (planned) |
| Health | `/healthz` (liveness), `/readyz` (readiness: PG + CH reachable, migrations applied) | None, no sensitive data | |
| Self-metrics | `/metrics` Prometheus format | Disabled by default or bound to an internal port | |

Real-time UI updates: dashboards poll on the selected refresh interval
(off, 10 s, 30 s, 1 min, 5 min; default 30 s), as built in M2. Live log tail
pushes over server-sent events, not SignalR (ADR-018 refines ADR-007).

Conventions: cursor-based pagination (the host list uses an opaque keyset
cursor on host name and id), RFC 9457 problem details for errors with a
`trace_id`, ISO-8601 UTC timestamps (chart timestamps are Unix seconds arrays
for compactness), idempotency keys on mutating endpoints that can be
retried by automation.

## 6. Data models

### 6.1 ClickHouse (telemetry)

All tables carry `tenant_id` (see section 9) and have TTL-based retention.
Shapes below are the starting point; column types and sort keys will be tuned
with measured data in M1.

```sql
-- One row per series (label set). Small, frequently joined.
-- As implemented in src/server/Hostlight.Storage.ClickHouse/Migrations/0001_metrics.sql.
-- Applied at server start; versions are recorded in schema_migrations.
CREATE TABLE metric_series (
    tenant_id     LowCardinality(String),
    series_id     UInt64,                    -- xxHash64 of metric name + sorted labels, length-prefixed
    metric_name   LowCardinality(String),
    metric_type   LowCardinality(String),    -- gauge, counter, updowncounter, delta_counter, delta_updowncounter
    unit          LowCardinality(String),
    is_monotonic  Bool,
    labels        Map(LowCardinality(String), String),  -- resource + point attributes (point wins)
    first_seen    DateTime64(3, 'UTC'),
    last_seen     DateTime64(3, 'UTC')
) ENGINE = ReplacingMergeTree(last_seen)
ORDER BY (tenant_id, metric_name, series_id);

-- Raw samples.
CREATE TABLE metric_samples (
    tenant_id     LowCardinality(String),
    metric_name   LowCardinality(String),
    series_id     UInt64,
    ts            DateTime64(3, 'UTC') CODEC(DoubleDelta, ZSTD),
    value         Float64 CODEC(Gorilla, ZSTD)
) ENGINE = MergeTree
PARTITION BY toDate(ts)
ORDER BY (tenant_id, metric_name, series_id, ts)
TTL toDateTime(ts) + INTERVAL 15 DAY
SETTINGS non_replicated_deduplication_window = 1000;

-- (planned, M2) 1-minute rollups via materialized view (min, max, sum, count, last).
-- 1-hour rollups the same way, longer TTL (e.g. 13 months).
-- Cumulative sums are stored as reported; rates are computed at query time.
```

Logs (M3, as built in `Migrations/0002_logs.sql`, ADR-018):

```sql
CREATE TABLE logs (
    tenant_id        LowCardinality(String),
    ts               DateTime64(9, 'UTC') CODEC(Delta, ZSTD(1)),
    observed_ts      DateTime64(9, 'UTC') CODEC(Delta, ZSTD(1)),
    record_id        UInt64 CODEC(ZSTD(1)),       -- cursor tie-breaker
    host_id          LowCardinality(String),       -- authenticated agent id
    host_name        LowCardinality(String),
    service_name     LowCardinality(String),
    source           LowCardinality(String),       -- file path, journald or otlp
    severity_number  UInt8,
    severity_text    LowCardinality(String),
    body             String CODEC(ZSTD(3)),
    trace_id         String CODEC(ZSTD(1)),
    span_id          String CODEC(ZSTD(1)),
    attributes       Map(LowCardinality(String), String) CODEC(ZSTD(1)),
    resource         Map(LowCardinality(String), String) CODEC(ZSTD(1)),
    INDEX idx_body body TYPE text(tokenizer = splitByNonAlpha, preprocessor = lower(body)),
    INDEX idx_host host_id TYPE set(512) GRANULARITY 4,
    INDEX idx_service service_name TYPE set(512) GRANULARITY 4,
    INDEX idx_source source TYPE set(512) GRANULARITY 4,
    INDEX idx_severity severity_number TYPE minmax GRANULARITY 4
) ENGINE = MergeTree
PARTITION BY toDate(ts)
ORDER BY (tenant_id, ts)
TTL toDateTime(ts) + INTERVAL 7 DAY            -- Logs:RetentionDays, applied at start-up
SETTINGS non_replicated_deduplication_window = 10000, ttl_only_drop_parts = 1;
```

Spans (M6) follow the OpenTelemetry data model with the same conventions.

### 6.2 PostgreSQL (control plane)

Managed with EF Core migrations (snake_case names), applied at server start.
Built in M1: `enrollment_tokens` (token hash, display prefix, expiry, max uses,
uses, revoked_at) and `agents` (machine id unique per tenant, key hash unique,
host and OS details, last heartbeat, last status as `jsonb`, revoked_at).
Built in M2.1 (ADR-016): `users` (user name unique per tenant, lower-case;
PBKDF2 password hash; role; failed sign-in count and lockout; last sign-in) and
`user_sessions` (SHA-256 of the cookie token, unique; user, created, last seen,
absolute expiry, revoked_at, user agent and address; cascade-deleted with the
user). Built in M4 (ADR-017): `alert_rules` (signal, threshold, window,
aggregation, `for`, host and channel id arrays; the default host pack is seeded
by the migration), `alert_instances` (one row per non-ok alert: pending, firing
or no_data, with `last_notified_state` for deduplication), `alert_events`
(history, rule name copied so it survives edits, 30-day retention),
`notification_channels` (settings JSON, AES-256-GCM encrypted when a secret key
is set), `notification_deliveries` (outbox with attempts, backoff and last
error) and `alert_silences`. Planned core entities:

`tenants`, `api_keys` (hash only, prefix shown in UI),
`environments`, `agents` (id, host identity, version, last_heartbeat, key hash,
environment), `enrollment_tokens` (hash, expiry, max uses), `dashboards`
(JSON layout with schema version), `notification_channels` (config, secrets
encrypted at rest), `alert_rules`, `alert_states`, `alert_events`, `audit_events` and `settings` (built in M5).

## 7. Agent registration and identity

1. An admin creates an enrollment token (M1: `hostlight-server enrollment-token create`;
   UI in M2; environment scoping planned). Expiry default 24 h, maximum 30 days,
   optional max uses. Tokens look like `hlet_<43 base64url chars>`; only the
   SHA-256 hash is stored.
2. The install passes the server URL and the token to the agent (config file,
   `enrollment_token_file`, or `HOSTLIGHT_ENROLLMENT_TOKEN`).
3. The agent calls `POST /api/v1/agents/enroll` with the token and its host
   identity (`/etc/machine-id`, falling back to `/var/lib/dbus/machine-id`, then a
   hash of the hostname; hostname, OS, kernel, arch, CPU, memory, agent version).
   The server locks the token row (`SELECT ... FOR UPDATE`), so concurrent
   enrollments cannot exceed max uses.
4. The server returns an agent id (UUIDv7) and a random 256-bit agent key
   `hlak_...` (shown once, stored as SHA-256). The agent writes
   `<state_dir>/credentials.json` (default `/var/lib/hostlight`) atomically with
   mode `0600`; the systemd unit runs as the unprivileged `hostlight` user.
   An invalid token stops the agent immediately; network errors are retried
   with backoff.
5. Re-enrolling the same machine id reuses the agent record (no duplicate hosts
   after a reinstall) and rotates its key. `hostlight-server agents revoke <id>`
   revokes a key; ingestion stops accepting it within 60 s (auth cache TTL).
6. Heartbeats every 60 s update host details, agent version and a health
   summary (buffered batches, dropped/sent/rejected points, failed sends).

## 8. Alert evaluation (M4, built; ADR-017 refines this section)

* Rules: a signal from a small catalog (host not reporting, CPU, memory, swap,
  disk per mount point, load per CPU, or any gauge metric with label filters) +
  aggregation (avg, max, min, last) over a window (1 min to 24 h) + threshold
  above/below + `for` duration + severity + host scope + notification channels.
  "Absent data" is the `host_offline` signal (seconds since the last heartbeat
  or sample), so a dead host fires one clear alert instead of every rule going
  silent.
* Evaluator runs in-process as a `BackgroundService`, on a fixed tick (default
  30 s). A PostgreSQL advisory lock makes exactly one server instance the active
  evaluator if more than one runs (ADR-010).
* State machine per rule and instance (a host, or a host and a mount point, or a
  series): `ok -> pending -> firing -> ok` (the transition to ok is the
  "resolved" notification), plus `no_data` for a firing alert whose data stopped
  (expires after 24 h). Only non-ok instances have a row. A failed read
  (ClickHouse down) is recorded on the rule as `last_error` and leaves instances
  unchanged instead of an `error` state. State is persisted, so restarts do not
  re-fire.
* Notifications are written to an outbox table in the same transaction as the
  state change, then dispatched with retries (exponential backoff, cap, dead
  letter after N attempts). This gives at-least-once delivery without losing
  notifications on crash.
* Deduplication by (rule, instance key) with the last notified state: one
  "firing" per firing period, "resolved" only after a "firing" went out.
  Silences (rule, host, or both; 5 minutes to 30 days) suppress dispatch, not
  evaluation, so history stays complete; an alert still firing when its silence
  ends is sent then. A "resolved" notice still goes out during a silence when its
  "firing" notice was sent, so receivers can close the incident they opened.
* The dispatcher sends to up to 8 channels at once and to one channel in order,
  so a hanging endpoint (10 s timeout) does not delay other channels; after a
  failure the channel's remaining rows in that pass wait for its next retry.
* Channels: email (SMTP settings are server configuration, `Smtp:*`), Slack
  incoming webhooks, Microsoft Teams Workflows webhooks (Adaptive Card; the old
  Office 365 connector cards are retired), and a generic JSON webhook with an
  optional HMAC-SHA256 signature header. A channel receives every alert or only
  rules that name it.

## 9. Authentication, authorization, multi-tenancy

* **UI** (built in M2.1, ADR-016): local accounts with ASP.NET Core Identity
  password hashing (PBKDF2-HMAC-SHA512, 210,000 iterations since 2026-12-07, older hashes upgraded at sign-in); opaque random
  session tokens in an HTTP-only, `SameSite=Strict` cookie (`Secure` when served
  over HTTPS or when `Auth:SecureCookie` is set), stored server-side as SHA-256
  hashes and checked on every API request; 12-hour idle and 7-day absolute
  lifetime; sign-out revokes the session in the database. Mutating requests
  must carry the `X-Hostlight-Client` header (CSRF, instead of antiforgery
  tokens, see ADR-016). Sign-in is rate limited per client address (20 per
  minute) and accounts lock for 15 minutes after 5 consecutive failures. The
  first admin is created by a one-time setup flow guarded by a code printed in
  the server log; there is never a default password. Operators can create users
  and reset passwords from the CLI.
* **Machines**: agent keys and ingest keys are random 256-bit secrets, stored as
  SHA-256 hashes, sent as Bearer tokens, revocable, scoped (ingest-only vs API).
  Ingest keys (built in M5, table `ingest_keys`) are created by admins in the UI
  or CLI, shown once, capped at 100 active keys, and cannot heartbeat or carry
  an agent identity.
* **Authorization**: roles `admin` and `viewer` (built in M2.1), enforced by
  ASP.NET Core policies at the endpoint level: the host and time-series API
  needs either role, user management needs `admin`; alert rules, channels and
  silences can be read by both roles and changed by `admin` only (M4). `editor`
  arrives with dashboards, or earlier if teams ask for non-admins to manage alerts. OIDC SSO and finer RBAC in M7,
  in the open-source core.
* **Multi-tenancy**: one tenant per installation in the MVP. Every table carries
  `tenant_id` from day one and every query filters on it through a single
  enforced code path. This costs little now and avoids a painful migration if
  multi-tenancy is added later. Environments (`prod`, `staging`, ...) are a
  first-class label, not separate tenants.

## 10. Deployment architecture

```mermaid
flowchart TB
    subgraph Compose["docker compose (single host)"]
        RP["reverse proxy (user-supplied, e.g. Caddy)<br/>TLS termination"]
        S["hostlight-server<br/>:8080 http, :4317 grpc, :4318 otlp-http"]
        CH[("clickhouse<br/>volume: ch-data")]
        PG[("postgres<br/>volume: pg-data")]
    end
    RP --> S
    S --> CH
    S --> PG
```

* Images: multi-stage Dockerfile, chiseled non-root runtime image, read-only
  root filesystem, all Linux capabilities dropped, `no-new-privileges`,
  healthchecks, resource limits set in compose. Base images are pinned by tag,
  not yet by digest.
* Server runs DB migrations on startup behind a lock (Postgres advisory lock for
  EF migrations; a migration table in ClickHouse), and refuses to start if the
  schema is newer than the binary.
* TLS: Kestrel can terminate TLS with mounted certificates, or a reverse proxy
  does it. The agent refuses plaintext HTTP unless `--insecure` is passed
  explicitly (for local development only).
* Development stack: `deploy/compose/compose.dev.yaml` runs ClickHouse 26.8 (LTS)
  and PostgreSQL 18 with the resource limits below. Passwords come from a
  git-ignored `.env` generated by `scripts/dev-env.sh`; compose refuses to start
  without them, so there are no default credentials.
* Kubernetes/Helm: not in the MVP (ADR-006). Container images will work on
  Kubernetes, but we will not claim support until we test it.

### 10.1 Resource budget for the 2 vCPU / 4 GB target (priority target)

| Component | Memory limit | CPU limit | Measured idle (dev stack, 2026-12-05) |
|---|---|---|---|
| ClickHouse | 1.5 GB | 2 | 241 MiB |
| PostgreSQL | 512 MB | 1 | 43 MiB |
| hostlight-server | 768 MB | 2 | ~100 MiB (one agent, M1); 153 to 158 MiB with the UI and query API (M2) |
| OS, Docker, headroom | ~1.2 GB | | |

ClickHouse defaults assume a large dedicated server, so the stack ships
small-host settings (`deploy/compose/clickhouse/`): small mark caches, 4 merge
threads instead of 16, several internal diagnostic log tables disabled, per-query
limits of 2 threads and about 1 GB with spill-to-disk for large GROUP BY and
sorts. One trap found while validating: shrinking the merge pool below the
`number_of_free_entries_in_pool_*` MergeTree defaults makes ClickHouse refuse to
start, so those settings are lowered together. Idle figures above are not a
substitute for the M1 load test (still open).

M2 measurements (2026-12-05, cloud workspace, 4 vCPU host, Compose limits as
above): idle with one agent and the dashboard open, server 154 MiB, ClickHouse
106 to 315 MiB (higher after the 64-million-sample benchmark), PostgreSQL 36 to
51 MiB, together under 0.6 GiB of the 4 GiB budget. Under a nonstop load of 10
clients reloading 7-day dashboards, ClickHouse used its full 2-CPU limit at
330 MiB and the server 15 to 38 % CPU at 154 MiB. This was not run on an actual
2 vCPU / 4 GB VM; the 7-day stability run is still open.

Server image: `deploy/docker/server.Dockerfile`, Node build stage for the web
UI, chiseled Ubuntu runtime (no shell, non-root uid 1654), about 197 MB
uncompressed, built-in
`healthcheck` command. Full stack: `deploy/compose/compose.yaml` (server with
read-only root filesystem and `no-new-privileges`).

## 11. Observability of Hostlight itself

* Server: OTel .NET SDK for traces and metrics, structured JSON logs
  (`Microsoft.Extensions.Logging` + OTel log exporter). Key metrics: ingest
  requests, accepted/rejected points by reason, ClickHouse insert latency, query
  latency, alert evaluation duration and lag, notification failures.
* Self-ingestion is opt-in and written to a reserved internal tenant with
  ingestion-path tracing disabled, to avoid feedback loops.
* Agent reports its own health as normal metrics.

## 12. Security architecture

* Threats considered: stolen agent key (scope ingest-only, revocable, per agent),
  malicious payloads (size limits, protobuf depth limits, label count/length
  limits, cardinality budget per tenant), query abuse (no raw SQL, result caps,
  query timeouts, per-user rate limits), credential stuffing (lockout, rate limit),
  XSS (React escaping, strict CSP, no `dangerouslySetInnerHTML` for log bodies),
  SSRF via webhooks (as built in M5: only admins can set Slack, Teams and
  webhook URLs, and they may only reach public addresses. Loopback, private,
  link-local including cloud metadata (169.254.169.254), carrier-grade NAT,
  multicast and reserved ranges, and IPv6 forms that embed them, are refused when
  a channel is saved (literal addresses, `localhost`, URLs with credentials) and
  again on every connection, against the address the name resolved to, which also
  defeats DNS rebinding. Redirects are not followed and no outbound proxy is used.
  Operators allow internal chat servers explicitly with
  `HOSTLIGHT_ALLOWED_PRIVATE_TARGETS` (CIDR ranges, addresses or host names)), secret leakage (no secrets
  in logs or API responses; as built in M4, channel settings are encrypted with
  AES-256-GCM under `HOSTLIGHT_SECRET_KEY` instead of a Data Protection key ring,
  see ADR-017).
* As built in M2.1: the dashboard's API needs a signed-in user (ADR-016); agent
  and OTLP endpoints keep agent-key auth. Ports bind to 127.0.0.1 by default;
  operators should finish first-run setup before exposing the server, because
  until an administrator exists the setup code in the log is the only guard.
  As built in M5: every response carries a Content-Security-Policy (scripts
  only from the same origin, no `eval`, `frame-ancestors 'none'`), plus
  `X-Content-Type-Options`, `X-Frame-Options`, `Referrer-Policy` and
  `Permissions-Policy`; the Playwright suite fails on any CSP violation.
  `X-Forwarded-For` is honored only from proxies listed in
  `HOSTLIGHT_TRUSTED_PROXIES`, so the sign-in rate limit works behind a reverse
  proxy without letting clients fake their address. An audit log (M5, table
  `audit_events`, `GET /api/v1/audit-events`, page **Administration > Audit
  log**) records sign-ins (including failures and lockouts), sign-outs, password
  changes, user, API key, enrollment token and agent changes, and alert rule,
  channel and silence changes, with actor, client address and target, never
  secrets. Entries are written in their own transaction after the change
  succeeds (a failed audit write is logged, it does not fail the change) and
  pruned after `Audit:RetentionDays` (365). Not yet built: per-user query rate
  limits. Query endpoints accept no SQL; names in
  query parameters are restricted to `[A-Za-z0-9_.-:/]`, and all values are
  ClickHouse server-side parameters.
* Supply chain: Dependabot, `dotnet list package --vulnerable`, `govulncheck`,
  `npm audit`, secret scanning in CI, signed release artifacts (M7).

## 13. Scalability and performance targets

Targets to be measured with load tests (k6 for HTTP, a Go load generator for
OTLP). None are verified yet.

| Target (single node, 4 vCPU / 8 GB) | Value |
|---|---|
| Hosts reporting at 15 s with ~60 series each | ≥ 500 |
| Sustained metric samples ingested | ≥ 50,000 /s |
| Log records ingested (M3) | ≥ 10,000 /s (not measured yet) |
| p95 query latency, 24 h range, one host chart | < 300 ms (single client: at most 48 ms on 64 M samples, 2026-12-05; see 4.3) |
| Agent CPU on idle host | < 1 % of one core (measured 0.06 % on a 4 vCPU VM, 10 s interval, 2026-12-05) |
| Agent RSS | < 40 MB (measured 14.6 MiB peak, same run) |
| Full stack on 2 vCPU / 4 GB, 20 hosts | runs stably 7 days |

Scale-out path (post-MVP, only when measured need exists): run several
stateless `hostlight-server` replicas behind a load balancer; move ingestion to
its own deployment of the same binary with only the ingestion module enabled;
ClickHouse replication/sharding.

## 14. Failure handling

| Failure | Behavior |
|---|---|
| ClickHouse down | Ingest returns 503 + `Retry-After` (5 to 15 s); agents buffer; `/readyz` returns 503. Query API (M2): host list and detail answer from the inventory with `metrics_available: false` and a warning, which the UI shows as a banner; chart queries answer 503 + `Retry-After: 10` and each panel shows the error with a retry button; both recover without a restart (e2e and integration tests). Verified 2026-12-05: ClickHouse stopped for ~50 s while an agent reported every 10 s; after restart every interval was present, no duplicates, the agent's `export.failures` counter showed 6 retried attempts. Also an integration test. |
| PostgreSQL down | Ingest continues for every agent and API key that was used since the server started: a last-known-good copy of each key lookup (24 h) is used only while PostgreSQL is unreachable. A key not seen before the outage gets 503 + `Retry-After` (gRPC `UNAVAILABLE`), never 500, and the agent keeps the batch (it also retries 500 for up to 15 minutes). Before 2026-12-07 ingestion answered 500 once the 60 s cache expired and the agent dropped those batches (found by the independent pre-v0.1 test; integration test `PostgresOutageTests`). A global handler turns any database-unavailable error into 503 (agent heartbeats included). PostgreSQL connections time out after 5 s and EF retries wait at most 1 s, so pages explain the outage within seconds; host endpoints answer 503 (about 4 s in the e2e run) and the UI shows the error with a retry; session checks answer 503 with `Retry-After`, never 401, so an outage does not sign people out, and the UI shows "Could not check your session" with a retry (integration, web and e2e tests); alerting pauses (the evaluator skips its pass and writes nothing; rules show when they were last checked). |
| Server restart | No telemetry lost (ack-after-write); alert state resumes from PostgreSQL; outbox resumes dispatch. |
| Network partition agent to server | Agent buffers up to its bound, then drops oldest and reports the count. |
| Notification target down | Retries with backoff (30 s doubling to 1 h, 10 attempts, about 4 h), then marked failed. Each channel is a FIFO queue: a newer notification waits while an older one for the same channel is in backoff, so a resolved message never overtakes its firing message (integration test); retrying and failed notifications are listed on the Channels page with the error (integration test). |
| Duplicate batches | Dedup token per batch plus a per-table dedup window (integration test and end-to-end check). |
| Logs while ClickHouse or the network is down | The agent keeps batches in its disk spool and retries; when the spool is full it stops reading, so lines wait in the files and the journal. Search answers 503 with `Retry-After` and the Logs page shows a retry. Live tail shows only what was stored. Verified end to end: every line written during an agent restart, a rotation and a ClickHouse stop arrived exactly once. |

## 15. Data retention, backup, recovery

* Retention per signal type via ClickHouse TTL, configurable in the UI
  (defaults: raw metrics 15 d, 1-min rollups 90 d, 1-h rollups 13 months,
  logs 7 d, traces 7 d).
* Backups (built in M5): `scripts/backup.sh` writes `pg_dump -Fc`, ClickHouse
  `BACKUP DATABASE ... TO File()` (staged in the `clickhouse-backups` volume,
  `config.d/backups.xml`) and the `.env` file into one directory;
  `scripts/restore.sh` replaces both databases with the server stopped. The
  two dumps are sequential, not one snapshot. Tested end to end in CI
  (`scripts/test-backup-restore.sh`); guide in `docs/deployment/backup-restore.md`.
* `HOSTLIGHT_SECRET_KEY` (in `deploy/compose/.env`) must be backed up with
  PostgreSQL, otherwise encrypted notification channel settings cannot be read
  after a restore and have to be entered again (ADR-017).

---

## 16. Architecture Decision Records

### ADR-001: Modular monolith in ASP.NET Core (.NET 10 LTS) for the server

* **Status:** Accepted (2026-12-05)
* **Context:** We need an API, OTLP ingestion, alert evaluation and UI hosting.
  The team is one maintainer plus contributors. The maintainer is strongest in C#.
* **Problem:** Choose the server language and how to split it into services.
* **Alternatives:**
  1. Go microservices (ingester, query, alerter). Matches SigNoz/Grafana
     ecosystems, but multiplies deployables and is the maintainer's weaker language.
  2. ASP.NET Core microservices. Same operational cost, more deployables.
  3. ASP.NET Core modular monolith. One process, internal module boundaries.
* **Decision:** Option 3 on .NET 10 (LTS, supported until 2028-11-14).
  ASP.NET Core/Kestrel has strong throughput, first-class gRPC, OpenTelemetry
  SDK, and the maintainer can review every line confidently.
* **Consequences:** Simple to deploy and debug. Module boundaries must be enforced
  (project references + architecture tests) or the monolith will rot. Container
  image is larger than a Go binary (~100 MB+ vs ~30 MB); acceptable for a server.
  Fewer outside contributors know C# than Go in this domain.

### ADR-002: Host agent in Go

* **Status:** Accepted (2026-12-05)
* **Context:** The agent runs on every monitored host, must be tiny, static,
  cross-compiled for amd64/arm64, and later support Windows and macOS.
* **Alternatives:**
  1. .NET Native AOT agent. One language across the repo. Smaller host-metrics
     library ecosystem; we would write most OS collectors from scratch.
  2. Ship a custom OpenTelemetry Collector build (hostmetrics receiver). Least code
     to own, very well tested collectors. Heavier binary and memory, generic UX,
     enrollment/identity would need a custom extension.
  3. Custom Go agent using `gopsutil` and the OTel Go OTLP exporter.
* **Decision:** Option 3. Go produces small static binaries, cross-compiles
  trivially, and `gopsutil` covers Linux/Windows/macOS. Exporting OTLP keeps us
  standards-based, and users who already run an OTel Collector can skip our
  agent entirely.
* **Consequences:** Two languages in the repo. The maintainer must learn enough Go
  to review agent code. We own collector correctness and must test it against
  real `/proc` data. Revisit option 2 if collector maintenance becomes a burden.

### ADR-003: OTLP is the only ingestion protocol

* **Status:** Accepted (2026-12-05)
* **Context:** Users already instrument with OpenTelemetry; proprietary
  formats create lock-in and doubled code paths.
* **Alternatives:** custom JSON API; Prometheus remote-write; StatsD; OTLP.
* **Decision:** OTLP (gRPC and HTTP, protobuf and JSON). Our own agent speaks OTLP.
  Prometheus scraping and remote-write are reachable through the OTel Collector,
  which we document; a native remote-write receiver can be added later if demand
  is proven.
* **Consequences:** One validated ingestion path. We must handle the full OTLP
  data model (gauges, sums, histograms, exponential histograms) correctly,
  starting with gauges and sums in M1 and histograms in M3.

### ADR-004: ClickHouse for telemetry, PostgreSQL for the control plane

* **Status:** Accepted (2026-12-05)
* **Context:** Telemetry is high-volume, append-only, aggregation-heavy, and needs
  cheap retention. Control-plane data is small, relational, and needs transactions
  (alert state + outbox, user management, migrations).
* **Problem:** The brief asks whether running both is justified for the first release.
* **Alternatives:**
  1. PostgreSQL + TimescaleDB only. One database. Good for metrics at small scale.
     Compression and continuous aggregates are under the Timescale License (not
     OSI-approved). Full-text log search at volume is weak and expensive.
  2. ClickHouse only. One database, but no real transactions, mutations are heavy,
     and auth/alert state would be awkward and fragile.
  3. ClickHouse + embedded SQLite for metadata. One external service, but blocks
     running more than one server replica and complicates backups.
  4. ClickHouse + PostgreSQL.
* **Decision:** Option 4, from M1. Both are justified because each handles a
  workload the other is bad at, and logs (M3) would force ClickHouse in anyway;
  adding it later would mean migrating metrics. PostgreSQL is cheap to run
  (~50 MB RAM idle). This is the same split SigNoz and Uptrace converged on.
* **Consequences:** Two stateful services to back up. ClickHouse needs tuning for
  small machines (memory limits, fewer background threads) and the maintainer
  must learn its operational model. Both are Apache-2.0/PostgreSQL-licensed, so
  there is no license conflict.

### ADR-005: React + TypeScript SPA built with Vite, served by the server

* **Status:** Accepted (2026-12-05)
* **Alternatives:** Next.js (SSR, requires a Node runtime container, SEO and SSR
  give no value behind a login); Blazor (single language, but a much smaller
  ecosystem for dense data UIs and charting); React SPA with Vite.
* **Decision:** React 19 + TypeScript (strict) + Vite, TanStack Query for data
  fetching, TanStack Router, Radix UI primitives for accessible components,
  CSS variables for design tokens, uPlot for time-series charts, Lucide icons.
* **Consequences:** One fewer container. Static assets are versioned with the server.
  uPlot is fast but low-level; we wrap it in our own chart components.

### ADR-006: Docker Compose is the only supported MVP deployment

* **Status:** Accepted (2026-12-05)
* **Decision:** Compose for the server stack; native packages (`.deb`, `.rpm`,
  tarball + systemd unit) for the agent. No Kubernetes manifests or Helm chart
  until a tested need exists.
* **Consequences:** Easiest install for the target audience. Teams on Kubernetes
  must adapt the compose setup themselves until a Helm chart ships.

### ADR-007: Polling for dashboard refresh; SignalR only for live tail

* **Status:** Accepted (2026-12-05). The live tail part is refined by ADR-018
  (server-sent events instead of SignalR).
* **Decision:** Charts refresh by polling (default 30 s, user-selectable). Live
  log tail (M3+) uses SignalR. Metrics granularity is 15 s, so push adds
  complexity without visible benefit for charts.
* **Consequences:** Simple, cache-friendly, works through every proxy. Revisit if
  we add sub-second metrics.

### ADR-008: Single tenant per install, `tenant_id` everywhere

* **Status:** Accepted (2026-12-05). See section 9.

### ADR-009: License Apache-2.0 for the whole repository

* **Status:** Accepted (2026-12-05)
* **Context:** We want maximum adoption by startups and companies, easy
  contribution, and no restrictions in the core. Agents run on users' production
  hosts, so their license is scrutinized by legal teams.
* **Alternatives:** MIT; AGPL-3.0; split (AGPL server + Apache agent, Grafana's model).
* **Decision:** Apache-2.0 for all components, with DCO sign-off on
  commits. Apache-2.0 adds an explicit patent grant over MIT. It can later be
  combined into AGPL-3.0 code if the project ever needs to protect against
  hosted resale; the reverse direction would need every contributor's consent.
* **Consequences:** A cloud provider could host Hostlight commercially without
  contributing back. Accepted, because adoption matters more than resale
  protection at this stage.

### ADR-010: In-process alert evaluator with PostgreSQL advisory-lock leadership

* **Status:** Accepted (2026-12-05). See section 8. Avoids a separate scheduler service while
  remaining correct if two server replicas run.

### ADR-011: Acknowledge ingestion only after a durable ClickHouse write

* **Status:** Accepted (2026-12-05). See section 4.1. Must be validated by a load test in M1.

### ADR-012: The 2 vCPU / 4 GB single VM is the primary deployment target

* **Status:** Accepted (2026-12-05), set by the maintainer.
* **Context:** Small teams are the target audience, and a small footprint is one
  of the main differentiators.
* **Decision:** Every component has a memory and CPU budget (section 10.1).
  Defaults are tuned for this size, and the M5 release gate includes a 7-day soak
  test on a 2 vCPU / 4 GB VM.
* **Consequences:** Some defaults (cache sizes, merge threads, query limits) are
  more conservative than ClickHouse's. Larger installs must raise them, which
  the deployment docs will explain.

### ADR-013: Linux collectors read /proc and /sys directly

* **Status:** Accepted (2026-12-04), refines ADR-002. Proposed 2026-12-05 during M1.
* **Context:** ADR-002 planned `gopsutil` "where it is accurate and `/proc`
  directly where it is not". For the metrics in M1, every value comes from a
  handful of well-documented files (`/proc/stat`, `meminfo`, `loadavg`, `uptime`,
  `diskstats`, `net/dev`, mounts, `statfs(2)`).
* **Decision:** Parse these files directly with a configurable root, test the
  parsers against fixture trees and the live host, and do not depend on
  `gopsutil` for Linux. Reconsider `gopsutil` for Windows and macOS (M7).
* **Consequences:** No third-party collector dependency (the binary depends only
  on `google.golang.org/protobuf`, `go.opentelemetry.io/proto/otlp` and
  `gopkg.in/yaml.v3`); exact control over definitions (for example memory
  "used" follows the OpenTelemetry hostmetrics receiver). We own parser
  correctness, so fixtures must grow when we meet unusual kernels.
* **Verification (M2 review):** `go list -deps ./cmd/hostlight-agent` shows no
  `gopsutil`; collectors read `/proc/stat`, `meminfo`, `loadavg`, `uptime`,
  `diskstats`, `net/dev`, `/proc/1/mounts`, `/sys/block` and `statfs(2)` under a
  configurable root, with fixture tests in `internal/procfs/testdata`. One
  discrepancy fixed: `go.mod` marked `gopkg.in/yaml.v3` as `// indirect` although
  the config package imports it directly (`go mod tidy`).

### ADR-014: ClickHouse over its HTTP interface with RowBinary, no driver

* **Status:** Accepted (2026-12-04). Proposed 2026-12-05 during M1.
* **Context:** The server needs inserts with per-request settings
  (`async_insert`, `wait_for_async_insert`, `async_insert_deduplicate`,
  `insert_deduplication_token`) and a few DDL statements.
* **Alternatives:** a .NET ClickHouse driver (ClickHouse.Driver/ClickHouse.Client,
  Octonica); the HTTP interface directly.
* **Decision:** A small `ClickHouseClient` over `HttpClient`: inserts as RowBinary,
  queries with server-side `{name:Type}` parameters (never string-built values),
  auth through `X-ClickHouse-User`/`X-ClickHouse-Key` headers.
* **Consequences:** No driver dependency and full control of insert settings;
  the RowBinary encoder is covered by golden-byte unit tests and real-database
  integration tests. Revisit when the Query module (M2) needs typed result
  streaming at volume.
* **Verification (M2 review):** the solution references no ClickHouse driver
  package (`Directory.Packages.props`); `ClickHouseClient` posts RowBinary with
  the insert settings above and sends credentials only in headers. The M2 Query
  module reads results as `JSONCompactEachRow` through the same client with
  `{name:Type}` parameters and per-query limits (`max_execution_time`,
  `max_result_rows`, `readonly`). Result sets are capped (section 4.3), so the
  "typed streaming at volume" trigger for revisiting has not been reached.

### ADR-015: Series identity uses only stable resource attributes

* **Status:** Accepted (2026-12-04). Proposed 2026-12-05 during M1.
* **Context:** Every distinct label set is a separate series. OS release, kernel
  version and agent version change on upgrades and would split every host's
  series.
* **Decision:** Our agent sends only stable identity as resource attributes and
  reports OS, kernel, CPU, memory and agent version through heartbeats into the
  PostgreSQL inventory. The server stores all resource attributes it receives
  from other OTLP senders, as the specification expects.
* **Consequences:** Charts stay continuous across upgrades. Host details for
  display come from the inventory (joined by `host.id` / agent id in M2).
* **Verification (M2 review):** `agent.Resource()` emits only `service.name`,
  `host.name`, `host.id`, `host.arch`, `os.type`, `hostlight.agent.id` and user
  labels; OS release, kernel, CPU model, memory and agent version are sent only
  in enrollment and heartbeat bodies and stored in `agents`. A gap was found and
  fixed: the server trusted the `hostlight.agent.id` the sender supplied, so one
  agent key could write into another host's series. Ingestion now overwrites it
  with the authenticated agent's id (`OtlpMetricsConverter`, unit-tested), and
  the M2 Query API selects a host's series by that label. Renaming a host still
  starts new series (`host.name` is part of the label set), but queries
  aggregate by agent id and grouping labels, not by series, so charts stay
  continuous across a rename as well.

### ADR-016: Local accounts with server-side sessions in PostgreSQL

* **Status:** Accepted (2026-12-06, M2.1), including the CSRF approach below. Refines section 9.
* **Context:** The dashboard and query API had no authentication (M2). Section 9
  asks for local accounts, secure cookies, CSRF protection, lockout and a
  first-admin setup without default passwords, within the modular monolith and
  the 2 vCPU / 4 GB budget, with no external identity provider yet.
* **Decision:**
  * Users and sessions live in the control plane
    (`Hostlight.ControlPlane/Identity`, tables `users` and `user_sessions`).
    Only the password hasher of ASP.NET Core Identity is used (Identity V3
    format, PBKDF2); the full Identity stores and UI are not, because they bring
    many tables and pages we do not need.
  * Sessions are **server-side**: the cookie holds a random 256-bit token
    (`hlst_...`), the database holds its SHA-256. A custom authentication
    handler checks it on every request to a protected endpoint and touches
    `last_seen_at` at most once a minute. Sign-out, password changes and user
    deletion take effect at once. ASP.NET Core cookie authentication (encrypted
    self-contained tickets) was rejected: it needs Data Protection keys
    persisted in a volume and cannot revoke a stolen cookie before it expires.
  * No default authentication scheme: only endpoints whose policy names the
    session scheme read the cookie, so static files, OTLP and agent traffic
    never cause a session lookup.
  * Challenges answer RFC 9457 problem details: 401 without a valid session, 403
    for a missing role, and 503 when PostgreSQL cannot be reached (never 401, so
    an outage does not look like a sign-out). No redirects; the SPA decides.
  * CSRF: `SameSite=Strict` cookie plus a required `X-Hostlight-Client` header on
    every state-changing request. A cross-site page cannot send a custom header
    without a CORS preflight, which the server never grants. This replaces the
    antiforgery tokens of section 9, which also need persisted Data Protection
    keys.
  * First run: while no user exists the server logs a 60-bit setup code
    (`XXXX-XXXX-XXXX`, regenerated per start, configurable as `Auth:SetupCode`
    for automation). Setup creates the first admin inside a transaction with a
    PostgreSQL advisory lock, so concurrent attempts create exactly one admin.
  * Roles `admin` and `viewer`; policies on route groups in `Program.cs`, so the
    Query module stays unaware of authentication.
* **Consequences:** One indexed PostgreSQL lookup per API request (dashboard
  polling is a few requests per refresh). Sessions survive server restarts. The
  setup window between start and first admin is guarded only by log access.
  API keys for automation and OIDC (M7) can be added as further authentication
  schemes on the same policies.
* **Verification:** 10 integration tests against real PostgreSQL (setup flow and
  race, sign-in, sign-out revocation by cookie replay, roles, lockout and CLI
  reset, rate limit, user management, password change, idle expiry, CLI), 503
  instead of 401 with PostgreSQL down, unit tests for policies and codes, and
  Playwright tests on the real stack (setup with the code from the log, sign-in,
  sign-out, admin adds a viewer who cannot manage users, deletion ends the
  viewer's session, password change).

### ADR-017: Alerting as built: signal catalog, outbox notifications, settings encrypted with a configured key

* **Status:** Accepted (2026-12-06, M4) when the maintainer asked to merge PR #12. Proposed earlier the same day. Refines section 8, ADR-010 and parts of sections 9, 12 and 15.
* **Context:** Alerting is the first feature that writes on a schedule and talks
  to the outside world. It must stay light on the 2 vCPU / 4 GB target, never
  lose or duplicate a notification across restarts, keep working when
  ClickHouse is down, and be useful on day one without writing queries.
* **Decision:**
  * **Rules watch signals, not queries.** A catalog of host signals (host not
    reporting, CPU, memory, swap, disk per mount point, load per CPU) plus "any
    gauge metric" with label equality filters. Each signal maps to one or two
    parameterized ClickHouse reads per rule and pass, over all hosts at once.
    Percent signals are 0 to 100 in rules and notifications. A query language
    (PromQL-like) was rejected for now: more to learn, more to validate, and
    host alerts cover the MVP. Monotonic counters (rates) are not alertable yet.
  * **"No data" is its own signal.** `host_offline` = seconds since the newer of
    the last heartbeat and the last sample. Other rules treat missing data as
    "not breaching" except a firing alert, which moves to `no_data` without a
    notification (expires after 24 h). This avoids one notification per rule
    when a host dies.
  * **Evaluator (ADR-010 refined).** A hosted service ticks every 30 s
    (`Alerting:EvaluationIntervalSeconds`). Values are read first without locks;
    then one PostgreSQL transaction takes `pg_try_advisory_xact_lock`, applies
    the state machine (pure, unit-tested), and writes instances, history and
    outbox rows together. A transaction-level lock instead of a session lock
    needs no dedicated connection and is released by a crash. Rules edited
    between read and write are skipped for that pass.
  * **Outbox dispatcher.** Rows are claimed with `FOR UPDATE SKIP LOCKED` and a
    2-minute lease, sent outside the transaction, then marked sent or rescheduled
    (30 s doubling to 1 h, given up after 10 attempts). At-least-once: a crash
    mid-send repeats one message. One message per alert transition and channel;
    grouping is not built.
  * **Channels.** SMTP is server configuration (`Smtp:*`), so mail credentials
    never sit in the database; an email channel only lists addresses (MailKit).
    Slack incoming webhooks; Teams through Workflows webhooks with an Adaptive
    Card (Office 365 connectors are retired); generic webhook with JSON body
    (`version: 1`) and optional `X-Hostlight-Signature: sha256=<HMAC>`.
  * **Settings at rest.** Channel settings (webhook URLs carry their own
    credentials) are AES-256-GCM encrypted under a key derived from
    `Alerting:SecretKey` (`HOSTLIGHT_SECRET_KEY`, generated by
    `scripts/dev-env.sh`). Without a key they are stored as JSON and the server
    and UI warn. The API never returns URLs or secrets (only scheme and host).
    This replaces the Data Protection key ring of section 12: the server's root
    file system is read-only and a key ring would need another volume to back up.
  * **Webhook targets are not restricted** to public addresses: only admins set
    them, and internal chat servers are the common case for self-hosting. An
    allowlist setting is left open.
  * **Roles.** Viewers read rules, alerts, history, channels (redacted) and
    silences; admins change them (no `editor` role yet).
  * **Default pack** seeded once by the migration: host not reporting (5 min,
    critical), high CPU (avg > 90 % over 5 min, for 10 min), high memory (same),
    disk almost full (> 90 %, for 5 min), disk full (> 97 %, critical). They
    notify channels that receive every alert, so adding one channel turns on
    notifications for the whole pack.
* **Consequences:** Per pass, about one ClickHouse query per enabled rule
  (two for memory, swap and load) and one short PostgreSQL transaction; at most
  500 instances per rule. Losing `HOSTLIGHT_SECRET_KEY` means re-entering
  channel settings. Repeat notifications (M5): a rule's
  `repeat_interval_seconds` re-sends the firing message (`repeat: true`,
  `[STILL FIRING]`) while the alert keeps firing, after a firing notice went
  out and not during a silence; `alert_instances.last_notified_at` tracks it.
  Log-search rules (M5, signal `log_count`, column `alert_rules.query`) count
  records matching a Logs page search over the window with one ClickHouse
  `count()`; they have a single instance (`logs`, no host), whose value is 0
  when nothing matches, so silence resolves the alert instead of turning into
  no data. Host scope becomes a `host_id IN` filter. No grouping or escalation yet.
* **Verification:** 40 unit tests (state machine, signal maths, formatting,
  payloads, encryption, backoff); 8 integration tests against real PostgreSQL
  and ClickHouse (roles and validation, pending to firing to resolved with one
  notification each and history, host not reporting with a silence that ends,
  disk per mount point and no data, real HTTP senders with signature check and
  retry backoff, email through Mailpit, ClickHouse down, advisory-lock
  leadership); 7 web tests; Playwright on the real stack with the real agent
  (channels tested, rule fires, email and webhook delivered, silence, resolve,
  history, viewer cannot change rules) and the stopped agent raising "host not
  reporting".

### ADR-018: Logs as built: spool-backed agent tailing, one ClickHouse table with a text index, in-process live tail over server-sent events

* **Status:** Accepted (2026-12-07; proposed 2026-12-06, M3). Refines sections 4.4, 6.1 and ADR-007.
* **Context:** Logs are the highest-volume signal on the 2 vCPU / 4 GB target and
  the one users read most under stress. They must not be lost or doubled across
  agent restarts, log rotation or server outages, search must be fast without a
  second storage engine, and live tail must not load ClickHouse.
* **Decision:**
  * **Agent reads, server trusts nothing.** Files are polled every second (no
    inotify: works on every file system and in containers); identity is device,
    inode and a SHA-256 of the first 1 KiB, so rotation by rename, copy-and-truncate
    and inode reuse are told apart. journald is read by running
    `journalctl --output=json --follow --after-cursor=...`, which keeps the agent a
    static binary without cgo or libsystemd. On the very first start the agent
    pins "the end" to the newest entry's cursor and saves it at once, so entries
    written during a later restart are not skipped (found by the end-to-end
    run). Severity comes from journald
    `PRIORITY` or from common patterns in the line; a leading ISO 8601 or syslog
    timestamp becomes the record time.
  * **Exactly once through a disk spool.** Each batch is spooled together with
    the read positions it advances, then the positions are saved; delivery
    deletes the spool file. Restart resumes after the last spooled record; a
    resent batch keeps its id, which is the ClickHouse deduplication token
    (`non_replicated_deduplication_window = 10000`). When the spool is full,
    reading pauses (backpressure into the files) instead of dropping. Rejected:
    checkpoint-after-ack only (loses or repeats batches still in memory) and a
    write-ahead log of single lines (more fsyncs for no gain).
  * **One table, sorted by time.** `ORDER BY (tenant_id, ts)` serves the main
    queries (newest first in a time range, live context) with read-in-order;
    host, service, source and severity use skip indexes. Free-text search uses
    ClickHouse's text index (GA since 26.2) with a `lower` preprocessor:
    `body ILIKE '%term%'` is answered from the index dictionary, so substrings
    inside words still match, case-insensitively. Rejected: ngram bloom filters
    (larger, false positives), a separate search engine (Loki, OpenSearch: one
    more service in 4 GB), and ordering by service first (slower for the common
    "everything in the last hour" view).
  * **Query model, not a query language.** The search box takes words, quoted
    phrases, `-exclusions`, `host:`, `service:`, `source:`, `level:` and
    `@attribute:value`; everything becomes server-side parameters (LIKE
    wildcards escaped). Paging is a keyset cursor on (time, record id).
  * **JSON lines** (M5): the server parses a string body that is one JSON
    object (`Ingestion:ParseJsonLogs`, default on). The message key (`message`,
    `msg`, `@m`, `@mt`, `log`) becomes the body; the level key (`level`,
    `severity`, `lvl`, `@l`, `log.level`, `levelname`, `loglevel`; pino numbers)
    sets the severity for agent-collected lines (an SDK's explicit severity is
    kept); other fields become attributes, nested objects flattened with dots,
    within the attribute limits. Record attributes win over line fields. Parsing
    is on the server so agents stay simple and old agents benefit.
  * **Retention** is `Logs:RetentionDays` (default 7, 1 to 365), applied at
    start-up with `ALTER TABLE ... MODIFY TTL`; whole daily partitions are dropped.
    Since M5 an admin can change it under **Administration > Data retention**
    (`PUT /api/v1/settings/retention`): the value is applied to ClickHouse first,
    then saved in the PostgreSQL `settings` table, where it overrides the
    configuration on every start. Metric retention stays fixed at 15 days
    (the dashboard's longest range depends on it).
  * **Live tail in-process, over server-sent events.** Ingestion publishes rows
    after the durable write to a hub; each subscriber filters in memory with the
    same rules as search (unit-tested for parity) and has a bounded queue. SSE
    instead of SignalR (ADR-007): one-way push is all tail needs, it works with
    plain `fetch` and the session cookie, and adds no client library. At most 32
    tails per server. With several server replicas a tail would only see its own
    replica's ingest; that needs a shared bus and is out of scope for one node.
  * **Roles.** Viewers and admins can search and tail all logs (no per-source
    permissions yet).
* **Consequences:** Log records carry the host id of the agent key that sent
  them, so hosts cannot write each other's logs. The agent needs read access to
  the files (`adm` group) and the journal (`systemd-journal` group). Timestamps
  without a recognised prefix use the read time. Not built: parsing of JSON
  fields into attributes, per-source sampling or rate limits, log-based alerts,
  retention in the UI, the 10,000 records/s load test.
* **Verification:** 40 server unit tests (parser, filter parity, SQL parameters,
  escaping, converter, cursor, tail hub), 10 integration tests on real
  ClickHouse and PostgreSQL (storage and dedup, JSON and gRPC, every filter and
  special characters, paging, histogram and facets, live tail stream, roles,
  ClickHouse down, retention), 13 agent tests including a torture test (10
  restarts, a rotation and 50 % server errors while 3,000 lines are written:
  none lost or repeated), 9 web tests, and Playwright plus shell checks on the
  real stack with the real agent and journald (search, filters, details, live
  tail, host link, outage; every written line stored exactly once).
