# Architecture decision records

The decisions that shape Hostlight, why they were made, and what they cost.
Each record is short; where a later record refines an earlier one, both say so.
To propose a change to one of these decisions, open an issue first, then add a
new record (or a "Superseded by" note) in the same pull request as the change.

| ADR | Decision | Status |
|---|---|---|
| [001](#adr-001-modular-monolith-in-aspnet-core) | Modular monolith in ASP.NET Core | Accepted |
| [002](#adr-002-host-agent-in-go) | Host agent in Go | Accepted, refined by 013 |
| [003](#adr-003-otlp-is-the-only-ingestion-protocol) | OTLP is the only ingestion protocol | Accepted |
| [004](#adr-004-clickhouse-for-telemetry-postgresql-for-the-control-plane) | ClickHouse for telemetry, PostgreSQL for the control plane | Accepted |
| [005](#adr-005-react-and-typescript-spa-built-with-vite-served-by-the-server) | React and TypeScript SPA, served by the server | Accepted |
| [006](#adr-006-docker-compose-is-the-supported-deployment) | Docker Compose is the supported deployment | Accepted |
| [007](#adr-007-polling-for-dashboard-refresh) | Polling for dashboard refresh | Accepted, refined by 018 |
| [008](#adr-008-single-tenant-per-install-tenant_id-everywhere) | Single tenant per install, `tenant_id` everywhere | Accepted |
| [009](#adr-009-apache-20-for-the-whole-repository) | Apache-2.0 for the whole repository | Accepted |
| [010](#adr-010-in-process-alert-evaluator-with-postgresql-advisory-lock-leadership) | In-process alert evaluator with advisory-lock leadership | Accepted, refined by 017 |
| [011](#adr-011-acknowledge-ingestion-only-after-a-durable-write) | Acknowledge ingestion only after a durable write | Accepted |
| [012](#adr-012-a-2-vcpu--4-gb-vm-is-the-primary-deployment-target) | A 2 vCPU / 4 GB VM is the primary target | Accepted |
| [013](#adr-013-linux-collectors-read-proc-and-sys-directly) | Linux collectors read `/proc` and `/sys` directly | Accepted |
| [014](#adr-014-clickhouse-over-its-http-interface-with-rowbinary-no-driver) | ClickHouse over HTTP with RowBinary, no driver | Accepted |
| [015](#adr-015-series-identity-uses-only-stable-resource-attributes) | Series identity uses only stable resource attributes | Accepted |
| [016](#adr-016-local-accounts-with-server-side-sessions-in-postgresql) | Local accounts with server-side sessions | Accepted |
| [017](#adr-017-alerting-signal-catalog-outbox-notifications-encrypted-channel-settings) | Alerting: signals, outbox, encrypted channel settings | Accepted |
| [018](#adr-018-logs-spool-backed-agent-one-clickhouse-table-live-tail-over-sse) | Logs: spool-backed agent, one table, live tail over SSE | Accepted |

## ADR-001: Modular monolith in ASP.NET Core

* **Context:** The server does OTLP ingestion, a query API, alert evaluation
  and hosts the web UI, for installs that are usually one small machine.
* **Alternatives:** Go microservices (ingester, query, alerter); ASP.NET Core
  microservices; one ASP.NET Core process with internal module boundaries.
* **Decision:** A modular monolith on .NET 10 (LTS). Kestrel has strong
  throughput, first-class gRPC and OpenTelemetry support.
* **Consequences:** One process to deploy, upgrade and debug. Module boundaries
  (`Hostlight.Ingestion`, `Hostlight.Query`, `Hostlight.Alerting`,
  `Hostlight.ControlPlane`, ...) are enforced with project references. The
  container image is larger than a Go binary would be, which is acceptable for
  a server.

## ADR-002: Host agent in Go

* **Context:** The agent runs on every monitored host. It must be small,
  static, cross-compiled for amd64 and arm64, and later support Windows and
  macOS.
* **Alternatives:** a .NET Native AOT agent; a custom OpenTelemetry Collector
  build with the hostmetrics receiver (heavier, generic UX, enrollment would
  need a custom extension); a custom Go agent.
* **Decision:** A custom Go agent that exports OTLP. Users who already run an
  OpenTelemetry Collector can skip the agent entirely.
* **Consequences:** Two languages in the repository. Hostlight owns collector
  correctness and tests it against fixture trees and live hosts. Revisit the
  Collector option if collector maintenance becomes a burden.

## ADR-003: OTLP is the only ingestion protocol

* **Context:** Users already instrument with OpenTelemetry; proprietary formats
  create lock-in and duplicate code paths.
* **Alternatives:** a custom JSON API; Prometheus remote-write; StatsD; OTLP.
* **Decision:** OTLP over gRPC and HTTP (protobuf and JSON). The Hostlight agent
  speaks OTLP too. Prometheus scraping and remote-write are reachable through
  the OpenTelemetry Collector; a native receiver can be added if there is
  demand.
* **Consequences:** One validated ingestion path. Gauges and sums are stored;
  histogram types are refused and reported back as a partial success until
  they are supported.

## ADR-004: ClickHouse for telemetry, PostgreSQL for the control plane

* **Context:** Telemetry is high-volume, append-only, aggregation-heavy and
  needs cheap retention. Control-plane data (users, agents, alert state,
  outbox) is small, relational and needs transactions.
* **Alternatives:** PostgreSQL with TimescaleDB only (compression is not under
  an OSI license; full-text log search at volume is weak); ClickHouse only (no
  real transactions for alert state and accounts); ClickHouse with embedded
  SQLite (blocks a second server replica, complicates backups); ClickHouse and
  PostgreSQL.
* **Decision:** ClickHouse and PostgreSQL. Each handles a workload the other is
  bad at, and logs need ClickHouse anyway. PostgreSQL is cheap to run.
* **Consequences:** Two stateful services to back up (`scripts/backup.sh` does
  both). ClickHouse is tuned for small machines
  (`deploy/compose/clickhouse/config.d/low-memory.xml`). Both licenses are
  compatible with Apache-2.0.

## ADR-005: React and TypeScript SPA built with Vite, served by the server

* **Alternatives:** Next.js (needs a Node runtime; server rendering gives no
  value behind a login); Blazor (smaller ecosystem for dense data UIs and
  charts); a React SPA built with Vite.
* **Decision:** React with strict TypeScript and Vite, TanStack Query and
  Router, Radix UI primitives, CSS variables for design tokens, uPlot for
  time-series charts and Lucide icons. The server serves the built files.
* **Consequences:** No separate web container; UI and API are versioned
  together. uPlot is fast but low-level, so it is wrapped in Hostlight's own
  chart components. Visual rules are in
  [`../development/ui-design.md`](../development/ui-design.md).

## ADR-006: Docker Compose is the supported deployment

* **Decision:** Docker Compose for the server stack; native packages (`.deb`,
  `.rpm`, tarball with a systemd unit) for the agent. No Kubernetes manifests
  or Helm chart until there is a tested need.
* **Consequences:** The simplest install for small teams. Teams on Kubernetes
  must adapt the Compose setup themselves for now.

## ADR-007: Polling for dashboard refresh

* **Decision:** Charts refresh by polling (30 s by default, user-selectable).
  Metrics have a 15 s resolution, so push would add complexity without a
  visible benefit. Live log tail is the one push channel; ADR-018 chose
  server-sent events for it.
* **Consequences:** Simple, cache-friendly, works through every proxy. Revisit
  if sub-second metrics are added.

## ADR-008: Single tenant per install, `tenant_id` everywhere

* **Decision:** One install serves one organization. Telemetry tables and the
  main control-plane tables (agents, users) still carry a `tenant_id`, so that
  multi-tenancy can be added later without reshaping the data.

## ADR-009: Apache-2.0 for the whole repository

* **Context:** Hostlight wants broad adoption and easy contribution, and the
  agent runs on production hosts, where legal teams review licenses.
* **Alternatives:** MIT; AGPL-3.0; AGPL server with an Apache agent.
* **Decision:** Apache-2.0 for every component, with DCO sign-off on commits.
  It adds an explicit patent grant over MIT.
* **Consequences:** A third party could host Hostlight commercially without
  contributing back; adoption is judged more important than resale protection.

## ADR-010: In-process alert evaluator with PostgreSQL advisory-lock leadership

* **Decision:** Alert rules are evaluated inside the server process. A
  PostgreSQL advisory lock makes exactly one replica the evaluator, so no
  separate scheduler service is needed and two replicas stay correct. ADR-017
  describes the evaluator as built.

## ADR-011: Acknowledge ingestion only after a durable write

* **Decision:** An OTLP request is answered with success only after ClickHouse
  has durably stored the batch. Retried batches carry the same batch id, which
  is used as the ClickHouse deduplication token, so a retry after a lost
  response does not store data twice.
* **Consequences:** Ingestion latency includes the write; the agent buffers and
  retries instead of losing data.

## ADR-012: A 2 vCPU / 4 GB VM is the primary deployment target

* **Context:** Small teams are the audience, and a small footprint is one of
  Hostlight's main goals.
* **Decision:** Every component has a memory and CPU limit in the Compose file,
  and defaults (cache sizes, merge threads, query limits) are tuned for this
  size.
* **Consequences:** Some defaults are more conservative than ClickHouse's own.
  Larger installs raise them ([configuration](../deployment/configuration.md)).

## ADR-013: Linux collectors read /proc and /sys directly

* **Context:** Every Linux metric comes from a handful of well-documented files
  (`/proc/stat`, `meminfo`, `loadavg`, `uptime`, `diskstats`, `net/dev`,
  mounts, `/sys/block`, `statfs(2)`).
* **Decision:** Parse these files directly under a configurable root, test the
  parsers against fixture trees (`src/agent/internal/procfs/testdata`) and the
  live host, and do not depend on `gopsutil` for Linux. Reconsider it for
  Windows and macOS.
* **Consequences:** Few dependencies (protobuf, the OTLP protos and YAML) and
  exact control over definitions (for example, "used memory" follows the
  OpenTelemetry hostmetrics receiver). Fixtures must grow when unusual kernels
  turn up.

## ADR-014: ClickHouse over its HTTP interface with RowBinary, no driver

* **Context:** Inserts need per-request settings (`async_insert`,
  `wait_for_async_insert`, `insert_deduplication_token`, ...).
* **Alternatives:** a .NET ClickHouse driver; the HTTP interface directly.
* **Decision:** A small `ClickHouseClient` over `HttpClient`. Inserts are
  RowBinary; queries use server-side `{name:Type}` parameters (values are never
  built into SQL text) and read `JSONCompactEachRow`, with per-query limits
  (`max_execution_time`, `max_result_rows`, `readonly`). Credentials go only in
  headers.
* **Consequences:** No driver dependency and full control of insert settings.
  The RowBinary encoder is covered by golden-byte unit tests and integration
  tests against a real ClickHouse. Revisit if typed result streaming at high
  volume is needed.

## ADR-015: Series identity uses only stable resource attributes

* **Context:** Every distinct label set is a separate series. OS release,
  kernel and agent versions change on upgrades and would split every host's
  series.
* **Decision:** The agent sends only stable identity as resource attributes
  (`service.name`, `host.name`, `host.id`, `host.arch`, `os.type`,
  `hostlight.agent.id` and user labels). OS, kernel, CPU, memory and agent
  version travel in enrollment and heartbeat requests into the PostgreSQL
  inventory. Ingestion overwrites `hostlight.agent.id` with the authenticated
  agent's id, so one agent key cannot write into another host's series. Data
  from other OTLP senders keeps all its resource attributes.
* **Consequences:** Charts stay continuous across upgrades. Queries aggregate by
  agent id, so they also stay continuous across a host rename.

## ADR-016: Local accounts with server-side sessions in PostgreSQL

* **Decision:**
  * Users and sessions live in PostgreSQL (`users`, `user_sessions`). Only the
    ASP.NET Core Identity password hasher is used (PBKDF2-HMAC-SHA512), not the
    full Identity stores and UI.
  * Sessions are server-side: the cookie holds a random 256-bit token, the
    database holds its SHA-256. Sign-out, password changes and user deletion
    take effect at once. Encrypted self-contained cookie tickets were rejected:
    they need a persisted key ring and cannot be revoked before they expire.
  * Only endpoints whose policy names the session scheme read the cookie, so
    static files, OTLP and agent traffic never cause a session lookup.
  * Errors are RFC 9457 problem details: 401 without a session, 403 for a
    missing role, 503 when PostgreSQL is unreachable (so an outage does not look
    like a sign-out). No redirects; the SPA decides what to show.
  * CSRF: a `SameSite=Strict` cookie plus a required `X-Hostlight-Client` header
    on every state-changing request. A cross-site page cannot send a custom
    header without a CORS preflight, which the server never grants.
  * First run: while no user exists, the server logs a one-time 60-bit setup
    code (configurable as `Auth:SetupCode` for automation). Setup creates the
    first admin in a transaction under an advisory lock, so concurrent attempts
    create exactly one admin.
  * Roles `admin` and `viewer`, enforced by policies on route groups.
* **Consequences:** One indexed PostgreSQL lookup per API request. Sessions
  survive server restarts. Until the first admin exists, the setup code in the
  server log is the only guard, so setup should be finished before the server
  is exposed. API keys and, later, OIDC are further authentication schemes on
  the same policies.

## ADR-017: Alerting: signal catalog, outbox notifications, encrypted channel settings

* **Context:** Alerting writes on a schedule and talks to the outside world. It
  must stay light on the 2 vCPU target, never lose a notification across
  restarts, keep working while ClickHouse is down, and be useful without
  writing queries.
* **Decision:**
  * **Rules watch signals, not queries.** A catalog of host signals (host not
    reporting, CPU, memory, swap, disk per mount point, load per CPU), any gauge
    metric with label filters, and the number of log records matching a log
    search. Each signal maps to one or two parameterized ClickHouse reads per
    rule and pass, over all hosts at once. A query language was rejected for
    now: more to learn and validate. Counter rates are not alertable yet.
  * **"No data" is its own signal.** "Host not reporting" measures the time
    since the last heartbeat or sample. Other rules treat missing data as "not
    breaching", except a firing alert, which moves to `no_data` without a
    notification. One dead host therefore causes one notification, not one per
    rule.
  * **Evaluator.** Every 30 s, values are read without locks; then one
    PostgreSQL transaction takes `pg_try_advisory_xact_lock` (refining
    ADR-010), applies the pure, unit-tested state machine and writes instances,
    history and outbox rows together.
  * **Outbox dispatcher.** Rows are claimed with `FOR UPDATE SKIP LOCKED` and a
    lease, sent outside the transaction, then marked sent or retried with
    backoff (30 s doubling to 1 h, at most 10 attempts). Delivery is
    at-least-once and in order per channel. Optional reminders re-send the
    firing message while an alert keeps firing.
  * **Channels.** Email (SMTP is server configuration, so mail credentials never
    sit in the database), Slack incoming webhooks, Microsoft Teams Workflows
    webhooks with an Adaptive Card, and generic webhooks with an optional
    HMAC-SHA256 signature.
  * **Settings at rest.** Channel settings are AES-256-GCM encrypted under a key
    derived from `HOSTLIGHT_SECRET_KEY`. The API never returns URLs or secrets.
  * **Outbound targets.** Slack, Teams and webhook channels may reach only
    public addresses unless internal ones are allowed with
    `HOSTLIGHT_ALLOWED_PRIVATE_TARGETS`; see the
    [threat model](../security/threat-model.md).
  * **Default rules** (host not reporting, high CPU, high memory, disk almost
    full, disk full) are created once and notify channels that receive every
    alert.
* **Consequences:** About one ClickHouse query per enabled rule per pass, and one
  short PostgreSQL transaction. Losing `HOSTLIGHT_SECRET_KEY` means re-entering
  channel settings. Grouping several alerts into one message and escalation are
  not built.

## ADR-018: Logs: spool-backed agent, one ClickHouse table, live tail over SSE

* **Context:** Logs are the highest-volume signal and the one people read most
  under stress. They must not be lost or doubled across agent restarts, log
  rotation or server outages, search must be fast without a second storage
  engine, and live tail must not load ClickHouse.
* **Decision:**
  * **Agent reading.** Files are polled every second (no inotify, so it works on
    every file system and in containers). A file's identity is its device,
    inode and a hash of its first 1 KiB, so rotation by rename,
    copy-and-truncate and inode reuse are told apart. journald is read with
    `journalctl --output=json --follow --after-cursor=...`, which keeps the agent
    a static binary without cgo.
  * **Exactly once through a disk spool.** Each batch is spooled together with
    the read positions it advances; delivery deletes the spool file. After a
    restart, reading resumes after the last spooled record, and a resent batch
    keeps its id, which is the ClickHouse deduplication token. When the spool is
    full, reading pauses instead of dropping lines.
  * **One table, sorted by time.** `ORDER BY (tenant_id, ts)` serves the main
    queries in read order; host, service, source and severity use skip indexes.
    Free-text search uses ClickHouse's text index with a lowercase
    preprocessor, so case-insensitive substring search is answered from the
    index. A separate search engine was rejected: one more service in 4 GB.
  * **A search syntax, not a query language.** Words, quoted phrases,
    `-exclusions`, `host:`, `service:`, `source:`, `level:` and
    `@attribute:value`; everything becomes server-side parameters. Paging is a
    keyset cursor on time and record id.
  * **JSON lines** are parsed on the server, so old agents benefit too: the
    message and level keys of common loggers become the body and severity;
    other fields become attributes.
  * **Retention** defaults to 7 days, can be changed by an admin in the UI, and
    is applied with a ClickHouse TTL that drops whole daily partitions.
  * **Live tail in process, over server-sent events.** Ingestion publishes rows
    after the durable write to an in-memory hub; each subscriber filters with
    the same rules as search and has a bounded queue. SSE replaces SignalR
    (ADR-007): one-way push is all tail needs, it works with `fetch` and the
    session cookie, and needs no client library.
* **Consequences:** Log records carry the host id of the agent key that sent
  them, so hosts cannot write each other's logs. The agent needs read access to
  log files (`adm` group) and the journal (`systemd-journal` group). Live tail
  sees only its own server's ingest, which is fine for a single node.
