# System Design

> Authoritative technical architecture for Hostlight. The architecture and all
> ADRs below were **accepted** by the maintainer on 2026-12-05. No application code
> exists yet. An accepted decision may only change through a new ADR that
> supersedes it, with the maintainer's approval.

Last updated: 2026-12-05 · Stage: M0 (foundation, architecture accepted)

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
        CH[("ClickHouse<br/>metrics, logs, traces")]
        PG[("PostgreSQL<br/>users, agents, dashboards,<br/>alert rules, alert state")]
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
| **Ingestion** | OTLP receivers (gRPC on 4317, HTTP/protobuf and HTTP/JSON on 4318). Authenticates agent/ingest keys, validates and normalizes payloads, enforces size and cardinality limits, writes to ClickHouse. |
| **Query** | REST API for time-series, log search and (later) trace queries. Translates a constrained query model into parameterized ClickHouse SQL. Never accepts raw SQL from clients. |
| **Control plane** | Users, sessions, API keys, agent enrollment and inventory, environments, dashboards, notification channels. Persists in PostgreSQL. |
| **Alerting** | Rule evaluation loop, alert state machine, deduplication, notification dispatch with retries. |
| **Web host** | Serves the compiled React SPA as static files, plus health and readiness endpoints. |
| **Self-telemetry** | Emits the server's own metrics, traces and logs through the OTel .NET SDK. |

Solution layout (created in the M0 solution-skeleton task):

```text
src/server/
  Hostlight.Server/              # host: composition root, config, middleware
  Hostlight.Ingestion/           # OTLP receivers, validation, limits
  Hostlight.Query/               # query model -> ClickHouse SQL
  Hostlight.ControlPlane/        # users, auth, agents, dashboards
  Hostlight.Alerting/            # evaluator, state machine, notifiers
  Hostlight.Storage.ClickHouse/  # schema migrations, writers, readers
  Hostlight.Storage.Postgres/    # EF Core DbContext + migrations
  Hostlight.Domain/              # shared domain types, no infrastructure deps
```

### 3.2 `hostlight-agent` (Go, single static binary)

* Collects host metrics on Linux first: CPU, memory, swap, disk usage, disk I/O,
  filesystem, network interfaces, load, uptime, host and OS info, and the agent's
  own health (CPU, RSS, buffer depth, send failures, dropped points).
* Collector interface per metric family with OS-specific implementations behind
  build tags (`_linux.go`, later `_windows.go`, `_darwin.go`), using
  `gopsutil` (BSD-3-Clause) where it is accurate and `/proc` directly where it is not.
* Exports OTLP/HTTP protobuf with gzip over TLS. Uses OpenTelemetry semantic
  conventions (`system.cpu.utilization`, `system.memory.usage`, `host.name`, ...)
  so the data is portable.
* Later (M3): tails log files and journald and ships logs over the same channel.

### 3.3 Web UI (React + TypeScript + Vite SPA)

Built at image build time and served by the server. No Node.js process at
runtime. Uses the design tokens in `theme.md`. Charts use uPlot (MIT) for
time series (see ADR-005).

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
    In->>PG: verify key hash (cached, 60 s TTL)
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
* **Duplicates.** Retries carry the same batch id, used as the ClickHouse
  `insert_deduplication_token`. Checked on ClickHouse 26.8 in the dev stack
  (2026-12-05): with default settings, a repeated async insert with the same
  token **is stored twice**, because non-replicated MergeTree tables keep no
  deduplication window and `async_insert_deduplicate` is off. With the table
  setting `non_replicated_deduplication_window = 1000` plus the insert setting
  `async_insert_deduplicate = 1`, the repeat is dropped (1 row stored). Telemetry
  tables therefore set the window, and the writer sends both settings. M1 must
  turn this manual check into an automated integration test.
* **Timestamps.** Points more than 1 h in the future or older than the retention
  window are rejected and counted; the agent logs a clock-skew warning.

### 4.2 Agent buffering and retries

* Bounded in-memory ring buffer, default 64 MB or 2 h of data, whichever comes
  first. When full, the **oldest** batches are dropped and a
  `hostlight.agent.dropped_points` counter is incremented and reported.
* Retries: exponential backoff starting at 1 s, factor 2, cap 5 min, full jitter.
  `Retry-After` from the server overrides the computed delay.
* Optional disk-backed buffer is a later option (M5), not MVP.
* Graceful shutdown on SIGTERM: stop collecting, attempt one final flush with a
  10 s deadline, exit.

### 4.3 Query flow

UI requests go to `/api/v1/...`. The Query module builds parameterized SQL from
a typed query model (metric, filters, group-by, aggregation, step, time range).
For ranges longer than 6 h, queries read from 1-minute rollups; beyond 7 days,
from 1-hour rollups (materialized views). Results are capped (max series per
query, max points per series) with a clear error when exceeded.

### 4.4 Logs (M3) and traces (M6)

Both arrive via OTLP (`/v1/logs`, `/v1/traces`) through the same ingestion path,
limits and authentication. Logs from the agent use the same buffer and retry
logic as metrics.

## 5. API architecture

| Surface | Protocol | Auth | Notes |
|---|---|---|---|
| Telemetry ingest | OTLP gRPC :4317, OTLP HTTP :4318 | Agent key or ingest key (Bearer) | Standard OTLP so any SDK/Collector works |
| Agent control | REST `/api/v1/agents/enroll`, `/heartbeat` | Enrollment token, then agent key | Enrollment exchanges a short-lived token for a long-lived key |
| UI and automation | REST `/api/v1/...` JSON | Session cookie (UI) or API key (automation) | Versioned, OpenAPI document generated from code |
| Health | `/healthz` (liveness), `/readyz` (readiness: PG + CH reachable, migrations applied) | None, no sensitive data | |
| Self-metrics | `/metrics` Prometheus format | Disabled by default or bound to an internal port | |

Real-time UI updates: dashboards poll on the selected refresh interval
(default 30 s) in the MVP. SignalR is reserved for live log tail (M3+) where
push actually matters (ADR-007).

Conventions: cursor-based pagination, RFC 9457 problem details for errors,
ISO-8601 UTC timestamps, idempotency keys on mutating endpoints that can be
retried by automation.

## 6. Data models

### 6.1 ClickHouse (telemetry)

All tables carry `tenant_id` (see section 9) and have TTL-based retention.
Shapes below are the starting point; column types and sort keys will be tuned
with measured data in M1.

```sql
-- One row per series (label set). Small, frequently joined.
CREATE TABLE metric_series (
    tenant_id     LowCardinality(String),
    series_id     UInt64,                    -- xxHash64 of metric name + sorted labels
    metric_name   LowCardinality(String),
    labels        Map(LowCardinality(String), String),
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

-- 1-minute rollups via materialized view (min, max, sum, count, last).
-- 1-hour rollups the same way, longer TTL (e.g. 13 months).
```

Logs (M3), sketch:

```sql
CREATE TABLE logs (
    tenant_id       LowCardinality(String),
    ts              DateTime64(9, 'UTC'),
    observed_ts     DateTime64(9, 'UTC'),
    service_name    LowCardinality(String),
    host_name       LowCardinality(String),
    severity_number UInt8,
    severity_text   LowCardinality(String),
    body            String CODEC(ZSTD(3)),
    trace_id        FixedString(16),
    span_id         FixedString(8),
    attributes      Map(LowCardinality(String), String),
    INDEX idx_body body TYPE tokenbf_v1(32768, 3, 0) GRANULARITY 1
) ENGINE = MergeTree
PARTITION BY toDate(ts)
ORDER BY (tenant_id, service_name, ts)
TTL toDateTime(ts) + INTERVAL 7 DAY
SETTINGS non_replicated_deduplication_window = 1000;
```

Spans (M6) follow the OpenTelemetry data model with the same conventions.

### 6.2 PostgreSQL (control plane)

Managed with EF Core migrations. Core entities:

`tenants`, `users`, `sessions`, `api_keys` (hash only, prefix shown in UI),
`environments`, `agents` (id, host identity, version, last_heartbeat, key hash,
environment), `enrollment_tokens` (hash, expiry, max uses), `dashboards`
(JSON layout with schema version), `notification_channels` (config, secrets
encrypted at rest), `alert_rules`, `alert_states`, `alert_events`, `audit_log`.

## 7. Agent registration and identity

1. An admin creates an enrollment token in the UI (scoped to an environment,
   expiry default 24 h, max uses configurable). Only its hash is stored.
2. The install command passes the server URL and the token to the agent.
3. The agent calls `/api/v1/agents/enroll` with the token and its host identity
   (`/etc/machine-id`, hostname, OS, arch, agent version).
4. The server creates the agent record and returns an agent id and a random
   256-bit agent key (shown once). The agent stores it in
   `/var/lib/hostlight/agent.key` with mode `0600`, owned by the unprivileged
   `hostlight` service user.
5. Re-enrolling the same machine-id within an environment reuses the agent record
   (no duplicate hosts after a reinstall). Agent keys can be revoked from the UI.

## 8. Alert evaluation (M4)

* Rules: metric query + condition (threshold above/below, absent data) +
  `for` duration + severity + notification channels + labels.
* Evaluator runs in-process as a `BackgroundService`, on a fixed tick (default
  30 s). A PostgreSQL advisory lock makes exactly one server instance the active
  evaluator if more than one runs (ADR-010).
* State machine per rule and series: `ok -> pending -> firing -> resolved`,
  plus `no_data` and `error`. State is persisted, so restarts do not re-fire.
* Notifications are written to an outbox table in the same transaction as the
  state change, then dispatched with retries (exponential backoff, cap, dead
  letter after N attempts). This gives at-least-once delivery without losing
  notifications on crash.
* Deduplication by (rule, series fingerprint, state). Silences and maintenance
  windows suppress dispatch, not evaluation, so history stays complete.

## 9. Authentication, authorization, multi-tenancy

* **UI**: local accounts (ASP.NET Core Identity password hashing), HTTP-only,
  `Secure`, `SameSite=Strict` session cookies, antiforgery tokens on mutating
  requests, login rate limiting and lockout. First admin is created by a one-time
  setup flow or an environment variable bootstrap, never a default password.
* **Machines**: agent keys and ingest keys are random 256-bit secrets, stored as
  SHA-256 hashes, sent as Bearer tokens, revocable, scoped (ingest-only vs API).
* **Authorization**: roles `admin`, `editor`, `viewer` in the MVP, enforced by
  ASP.NET Core policies at the endpoint level. OIDC SSO and finer RBAC in M7,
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
        RP["reverse proxy (user-supplied or optional Caddy profile)<br/>TLS termination"]
        S["hostlight-server<br/>:8080 http, :4317 grpc, :4318 otlp-http"]
        CH[("clickhouse<br/>volume: ch-data")]
        PG[("postgres<br/>volume: pg-data")]
    end
    RP --> S
    S --> CH
    S --> PG
```

* Images: multi-stage Dockerfiles, non-root users, pinned base image digests,
  read-only root filesystem where possible, healthchecks, resource limits set in
  compose.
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
| hostlight-server | 768 MB (planned) | 2 | not built yet |
| OS, Docker, headroom | ~1.2 GB | | |

ClickHouse defaults assume a large dedicated server, so the stack ships
small-host settings (`deploy/compose/clickhouse/`): small mark caches, 4 merge
threads instead of 16, several internal diagnostic log tables disabled, per-query
limits of 2 threads and about 1 GB with spill-to-disk for large GROUP BY and
sorts. One trap found while validating: shrinking the merge pool below the
`number_of_free_entries_in_pool_*` MergeTree defaults makes ClickHouse refuse to
start, so those settings are lowered together. Idle figures above are not a
substitute for the M1 load test.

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
  SSRF via webhooks (block private ranges by default, configurable allowlist),
  secret leakage (no secrets in logs; notification channel secrets encrypted with
  ASP.NET Core Data Protection keys stored in a mounted volume).
* Supply chain: Dependabot, `dotnet list package --vulnerable`, `govulncheck`,
  `npm audit`, secret scanning in CI, signed release artifacts (M7).

## 13. Scalability and performance targets

Targets to be measured with load tests (k6 for HTTP, a Go load generator for
OTLP). None are verified yet.

| Target (single node, 4 vCPU / 8 GB) | Value |
|---|---|
| Hosts reporting at 15 s with ~60 series each | ≥ 500 |
| Sustained metric samples ingested | ≥ 50,000 /s |
| Log records ingested (M3) | ≥ 10,000 /s |
| p95 query latency, 24 h range, one host chart | < 300 ms |
| Agent CPU on idle host | < 1 % of one core |
| Agent RSS | < 40 MB |
| Full stack on 2 vCPU / 4 GB, 20 hosts | runs stably 7 days |

Scale-out path (post-MVP, only when measured need exists): run several
stateless `hostlight-server` replicas behind a load balancer; move ingestion to
its own deployment of the same binary with only the ingestion module enabled;
ClickHouse replication/sharding.

## 14. Failure handling

| Failure | Behavior |
|---|---|
| ClickHouse down | Ingest returns 503 + Retry-After; agents buffer; UI shows a degraded banner; `/readyz` fails. |
| PostgreSQL down | Ingest continues for cached keys up to cache TTL, then 503; UI login fails cleanly; alerting pauses and records the gap. |
| Server restart | No telemetry lost (ack-after-write); alert state resumes from PostgreSQL; outbox resumes dispatch. |
| Network partition agent to server | Agent buffers up to its bound, then drops oldest and reports the count. |
| Notification target down | Retries with backoff; dead letter visible in UI. |
| Duplicate batches | Dedup token per batch plus a per-table dedup window (checked manually, automated test in M1). |

## 15. Data retention, backup, recovery

* Retention per signal type via ClickHouse TTL, configurable in the UI
  (defaults: raw metrics 15 d, 1-min rollups 90 d, 1-h rollups 13 months,
  logs 7 d, traces 7 d).
* Backups: `pg_dump` for PostgreSQL; ClickHouse `BACKUP ... TO Disk/S3`.
  A documented and tested restore procedure is a release blocker (M5).
* The Data Protection key ring must be backed up with PostgreSQL, otherwise
  encrypted channel secrets cannot be decrypted after restore.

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

* **Status:** Accepted (2026-12-05)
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
