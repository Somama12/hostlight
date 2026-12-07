# Development Progress

> Authoritative tracker. A task is **done** only when implementation, validation,
> tests and documentation are all satisfactory. Status markers:
> `[ ]` not started · `[~]` in progress · `[!]` blocked · `[x]` done.

Last updated: 2026-12-06 (M5)

## Current status

| | |
|---|---|
| Project stage | Building the MVP |
| Current milestone | M5 (v0.1 release readiness): security fixes, packages, installer, backup and restore done; benchmarks paused; ADR-018 accepted |
| Overall status | Agent to dashboard works end to end behind sign-in, with alert rules on host metrics, notifications by email, Slack, Teams and webhook, silences and alert history, and log collection from files and journald with search and live tail; ADR-013 to ADR-018 accepted |
| Code written | Go agent (`src/agent`), ASP.NET Core server (`src/server`) with Query module and user accounts, alerting module (`Hostlight.Alerting`), log ingestion, search and live tail, React dashboard (`src/web`), tests (`tests/server`, Go and web tests next to code, Playwright in `src/web/e2e`), Compose stack, server image with UI, CI |
| Published | <https://github.com/Somama12/hostlight> (private since 2026-12-06, at the maintainer's request) |

### Decisions (approved by the maintainer, 2026-12-05)

- Name **Hostlight**, repository `hostlight` (after `open-observe` and
  `Heliograph` were rejected; see `project-overview.md`).
- License **Apache-2.0** (ADR-009).
- Architecture and stack, ADR-001 to ADR-012 accepted.
- Description: "Self-hosted, open-source observability for small teams: metrics,
  logs and alerts in minutes, built on OpenTelemetry."
- The 2 vCPU / 4 GB deployment is the priority target; all core features stay in
  the free edition.

### Decisions accepted after implementation review (2026-12-04)

- ADR-013 (agent reads `/proc` directly instead of `gopsutil`), ADR-014
  (ClickHouse over HTTP with RowBinary, no driver) and ADR-015 (only stable
  resource attributes form series identity), each checked against the code
  first. Two gaps were fixed before acceptance: `go.mod` listed `yaml.v3` as
  indirect (ADR-013), and ingestion trusted a sender-supplied
  `hostlight.agent.id` (ADR-015); the server now stamps the authenticated
  agent's id on every series.

### Open items

1. **Code of Conduct contact:** set to `somamasiddiqui11@gmail.com` by the maintainer (2026-12-07).
2. **Trademark registers:** USPTO/EUIPO/UKIPO searches for "Hostlight" not yet
   done (not reachable from the build environment). Maintainer to run before
   investing in branding.
3. **Maintainer's Mac toolchain** not inspected (no folder connected).
4. **Docker image builds in the cloud workspace** need the workspace proxy CA
   injected locally (not committed); GitHub runners build the Dockerfile as is.
5. **Authentication:** built in M2.1 (ADR-016, accepted 2026-12-06). Still missing:
   API keys for automation, OIDC (M7). Audit log and ingest keys built in M5.
6. **Repository visibility:** private since 2026-12-06 at the maintainer's request.
7. **Alerting (M4):** ADR-017 accepted 2026-12-06. Private-address protection
   for webhook targets and repeat notifications done in M5. Still missing:
   grouping of several alerts into one message. Back up `HOSTLIGHT_SECRET_KEY`:
   without it, stored channel secrets cannot be decrypted.
8. **Logs (M3):** ADR-018 accepted (2026-12-07). Still missing:
   a load test on the target VM (retention in the UI, JSON line parsing and
   log-search alerts built in M5).

## M0 - Project foundation

- [x] Development environment inspected
  - Cloud workspace (Ubuntu 24.04, 4 vCPU, 15 GB RAM): git 2.43, gh 2.89
    (authenticated as `Somama12`), Go 1.24.7, Node 22.23, pnpm 10.28,
    Python 3.13, psql 16.15, Docker 29.9 + Compose v5.7.
  - Gaps: no .NET SDK yet (installable via `dotnet-install.sh`). The Docker
    daemon is not running by default but can be started; the sandbox caps open
    files at 20,000, so a local-only override was needed to run ClickHouse there.
  - Maintainer's Mac (darwin arm64): not inspected.
- [x] Competitive research (Datadog, Grafana stack, SigNoz, OpenObserve, Netdata, others)
- [x] Differentiation and MVP scope (`project-overview.md`)
- [x] Architecture and stack with ADRs (`system-design.md`), accepted
- [x] Name chosen and checked (web, GitHub, company registers; official trademark
      registers still open, see Open items)
- [x] License selected: Apache-2.0
- [x] Design system drafted (`theme.md`); text and chart color contrast computed
      with the WCAG 2.x formula. Color-vision-deficiency check pending (M2).
- [x] Context files created and updated to the approved decisions
- [x] Documentation structure created (`docs/`)
- [x] Repository configuration prepared locally: README, LICENSE (Apache-2.0),
      CONTRIBUTING, CODE_OF_CONDUCT, SECURITY, .gitignore,
      .editorconfig, .gitattributes, issue templates, PR template, CI workflow,
      Dependabot, repository settings guide
- [x] Docker Compose development stack (ClickHouse 26.8 LTS + PostgreSQL 18)
  - Tests run 2026-12-05 in the cloud workspace: `docker compose config`
    passes; missing `.env` makes compose fail with a clear message; both
    services reach healthy; password auth enforced (default user rejected);
    the ClickHouse DDL in `system-design.md` section 6.1 applies cleanly;
    insert deduplication behavior checked (see `system-design.md` section 4.1);
    idle memory: ClickHouse 92 to 241 MiB, PostgreSQL 34 to 43 MiB.
  - Bug found and fixed: the first low-memory ClickHouse config refused to
    start (merge pool smaller than MergeTree free-entry thresholds).
  - Limitation: ran with a local override lowering the ClickHouse open-file
    limit to the sandbox maximum. The committed file uses the recommended
    262,144; the CI job validates that on GitHub runners.
- [x] Local validation: markdownlint-cli2 0 issues; actionlint 0 issues;
      editorconfig-checker 0 issues; 3 Mermaid diagrams render; gitleaks: see
      M0 report. The CI workflow has not run on GitHub yet.
- [x] Public GitHub repository created and configured (2026-12-05)
  - Created private, foundation commit `e7755a0` pushed, made public after CI passed.
  - Topics, squash-only merges, auto-delete head branches, wiki off, labels.
  - Private vulnerability reporting, dependency graph, Dependabot alerts and
    security updates, secret scanning and push protection enabled.
- [x] First CI run on GitHub passes (run 47478129526: Markdown lint, EditorConfig,
      Secret scan, Dev stack all green; dev stack ran with the full 262,144
      open-file limit; idle memory ClickHouse 98 MiB, PostgreSQL 27 MiB)
- [x] Branch protection on `main` (classic rule): PR required (0 approvals while
      there is one maintainer), the 4 CI checks required and up to date,
      conversation resolution, linear history, no force pushes or deletion.
      Admins can still bypass.
- [x] .NET 10 SDK installed in the cloud workspace (10.0.115 from the Ubuntu
      archive; `dotnet-install.sh` hosts are blocked there)
- [~] Solution skeleton: server projects and agent module with tests, wired
      into CI (done in M1); web app skeleton moves to M2
- [ ] `docs/development/` setup guide verified on a clean machine

## M1 - Agent and metrics ingestion

Status: merged to `main` (PR #5, 2026-12-05).
All results below are from runs on 2026-12-05 in the cloud workspace (Ubuntu
24.04 VM, 4 vCPU, 15.7 GiB) unless stated.

- [x] Agent: config file (YAML, unknown keys rejected) + `HOSTLIGHT_*` env, CLI
      (`run`, `collect`, `version`), hardened systemd unit, unprivileged user
  - Ran as a non-root `hostlight` user against the real stack. The systemd unit
    itself has not been started under systemd yet (the workspace has none).
- [x] Agent: CPU, memory, swap, load, process-count collectors with fixture `/proc` tests and live-host tests
- [x] Agent: filesystem usage (statfs, pseudo-fs and container mounts skipped,
      one entry per device), disk I/O (whole disks only)
- [x] Agent: network interface collectors (`lo` and `veth*` excluded by default)
- [x] Agent: host and OS info (heartbeats), agent self-health metrics
- [x] Agent: bounded buffer (64 MiB / 2 h, drop oldest), retry with full-jitter
      backoff honoring `Retry-After`, graceful shutdown with a 10 s flush
  - Unit tests with an HTTP test server; Go tests pass with `-race`.
- [x] Enrollment tokens and agent keys (server + agent): hashed secrets, expiry,
      max uses under row lock, re-enrollment reuses the agent and rotates the
      key, revocation (CLI), heartbeats update the inventory
  - Bug found and fixed: enrollment used a manual transaction that Npgsql's
    retrying execution strategy rejects; now runs inside the strategy.
- [x] OTLP metrics receiver: HTTP (protobuf + JSON, gzip) and gRPC, agent-key
      auth with cache, size/gzip-bomb/point/label/timestamp limits, partial success
- [x] ClickHouse schema, migrations and writer (ack-after-write, ADR-011)
- [x] Duplicate-batch behavior verified with integration tests and end to end
- [x] Integration tests with Testcontainers (real ClickHouse 26.8 and PostgreSQL 18): 17 pass
- [x] End-to-end: `scripts/e2e.sh` starts the Compose stack, enrolls the agent on
      the local host, runs it, and checks ClickHouse and PostgreSQL. Passed with
      the image built from `deploy/docker/server.Dockerfile`: 36 metric names,
      0 duplicate samples, heartbeat recorded.
- [x] Failure test: ClickHouse stopped ~50 s during a live run: server answered
      503, `/readyz` 503, agent retried 6 times, after recovery every 10 s
      interval was stored once (no gap, no duplicate).
- [x] Measured: agent RSS 14.6 MiB peak, CPU 0.06 % of one core (targets
      < 40 MB, < 1 %); server ~100 MiB, ClickHouse ~103 MiB, PostgreSQL ~45 MiB
      with one agent.
- [x] CI jobs added: agent (gofmt, vet, race tests, amd64 + arm64 builds,
      govulncheck), server (build, unit + integration tests, vulnerable
      packages), end-to-end. First GitHub run: see the pull request.
  - `govulncheck` could not run in the cloud workspace (vuln.go.dev blocked);
    it runs in CI. `dotnet list package --vulnerable`: none found.
- [ ] Load test: ingestion throughput against targets in `system-design.md` section 13
- [x] Ingest keys for OTel SDKs and Collectors (only agent keys exist) - built in M5
- [ ] Histogram metric types (refused with partial success for now) - M3 per ADR-003
- [ ] Agent packages (.deb, .rpm) and install script - M5 as planned
- [ ] Agent tested on a second distribution and on arm64 hardware (arm64 is only cross-compiled)

## M2 - Dashboard and query API

Status: built and verified in the cloud workspace, pull request open, not merged.
All results from runs on 2026-12-05 in the cloud workspace (Ubuntu 24.04,
4 vCPU, 15.7 GiB) unless stated.

- [x] ADR-013, ADR-014, ADR-015 reviewed against the code and accepted
      (dated 2026-12-04 as the maintainer asked); two gaps fixed first (see
      Decisions above)
- [x] Query module (`Hostlight.Query`): `GET /api/v1/hosts` (status, last seen,
      latest values, keyset pagination), `/hosts/{id}`, `/hosts/{id}/metrics`,
      `/hosts/{id}/timeseries` (range presets or from/to, auto or explicit step,
      group_by, avg/min/max/last, counter rates with resets and gaps handled)
  - Limits: 5 metrics, 3 group-by labels, 500 series, 50 lines, 1500 points,
    15 days; ClickHouse reads are read-only with a 15 s timeout.
  - Degraded modes: ClickHouse down gives inventory with a warning and 503 for
    charts; PostgreSQL down gives 503 (about 4 s). Both recover by themselves.
- [x] Web app skeleton with design tokens from `theme.md` (React 19, Vite 8,
      TanStack Query and Router, uPlot, Lucide, self-hosted fonts)
- [x] Host inventory list with status, last seen, CPU, memory, fullest disk,
      load, uptime; filter; status counts; paging; empty state with install
      steps; metrics-unavailable banner
- [x] Host detail page: inventory header, host picker, 6 stat tiles, charts for
      CPU by mode, load, memory, swap (or "no swap"), disk throughput and
      operations, network traffic and packets, file system usage, file
      systems table
- [x] Time-range picker (15m, 1h, 6h, 24h, 7d) and refresh interval (off to 5m,
      default 30 s), both in the URL
- [x] Loading, empty, no-data and error states (page and per panel, with
      correlation id and retry)
- [x] Chart palette validated for color-vision deficiencies and replaced (theme.md 2.3)
- [x] Server serves the SPA (cache headers, client-route fallback, `/api` 404s);
      server image builds the UI (197 MB)
- [x] Tests
  - Server unit tests: 60 pass (40 new for the Query module and ingestion).
  - Server integration tests (real PostgreSQL 18 and ClickHouse 26.8): 41 pass
    (24 new: query correctness with data sent through OTLP, counter rates,
    gaps, host isolation, agent-id spoofing, pagination, invalid requests,
    ClickHouse and PostgreSQL down, SPA serving).
  - Web unit tests (Vitest): 21 pass. ESLint and `tsc` clean.
  - Go agent tests pass unchanged.
  - Playwright: 9 tests in `scripts/e2e.sh` (empty install, overview, host page
    with every chart, all 5 time ranges, host picker and shared URLs, auto
    refresh, unknown host, phone layout, ClickHouse down).
- [x] End to end from a clean environment (no `.env`, no image, no volumes):
      `scripts/e2e.sh 60` passed. Stack built and started, empty dashboard
      checked, agent enrolled on the workspace host, 36 metric names stored, 0
      duplicate samples, 0 series with unstable identity labels, API answered
      for all 5 ranges, all browser tests passed, ClickHouse and PostgreSQL
      outages handled and recovered, agent shut down cleanly.
- [x] Bug found by the e2e run and fixed: a host enrolled minutes earlier
      showed no network or disk rates at 6h and longer ranges (one bucket, no
      previous bucket to compute a rate from). Rates now fall back to the
      samples inside the bucket.
- [x] Query performance with 64 million synthetic samples (10 hosts x 7 days at
      15 s, inserted directly into ClickHouse for the benchmark only, never
      shown as product data): 7-day panel at most 153 ms, whole 7-day host page
      0.83 s, 24 h panel at most 48 ms; host list 56 ms. All containers pinned
      to 2 CPUs with 5 clients reloading 7-day dashboards nonstop: 34 queries/s,
      p95 0.47 s per panel.
- [x] Resources: idle with one agent, server 154 MiB, ClickHouse 105 MiB,
      PostgreSQL 24 to 51 MiB, agent 14.3 MiB. Under the nonstop 10-client
      load, ClickHouse hit its 2-CPU limit at 330 MiB; server 154 MiB.
- [~] CI on GitHub for this pull request: see the pull request
- [x] Authentication (local accounts, sessions, roles) and first-admin setup:
      done in M2.1 below
- [ ] 1-minute and 1-hour rollups: deferred, raw reads are fast enough at the
      measured scale (system-design.md 4.3)
- [ ] OpenAPI document for the REST API
- [ ] Run on an actual 2 vCPU / 4 GB VM and the 7-day stability run
- [x] Ingest keys for OTel SDKs and Collectors (carried over from M1; built in M5)
- [x] Dashboard verified on Firefox and WebKit (Safari's engine) by the
      cross-browser e2e pass (M5); real Safari on macOS not tested

## M2.1 - User accounts and sign-in

Status: merged to `main` (PR #11, 2026-12-06), all 8 CI checks green.
All results from runs on 2026-12-06 in the cloud workspace (Ubuntu 24.04,
4 vCPU) unless stated.

- [x] ADR-016 accepted by the maintainer (2026-12-06): local accounts, server-side sessions in
      PostgreSQL, header-based CSRF protection, setup code in the server log
- [x] PostgreSQL migration `UsersAndSessions`: `users`, `user_sessions`
- [x] Server: password hashing (ASP.NET Core Identity PBKDF2), sign-in with
      per-address rate limit (20/min) and per-account lockout (5 failures,
      15 min), opaque session cookie (HTTP-only, SameSite=Strict, Secure when
      configured), 12 h idle and 7 d absolute expiry, revocation on sign-out,
      password change and user deletion
- [x] First-run setup: one-time code printed in the server log, exactly one
      admin even with concurrent attempts (advisory lock)
- [x] Roles `admin` and `viewer` as endpoint policies; `/api/v1/hosts...` needs
      a session; `/api/v1/users` needs admin; agent and OTLP endpoints unchanged
- [x] PostgreSQL down: session checks answer 503 with `Retry-After`, never 401
- [x] CLI: `users list`, `users create`, `users reset-password` (password on
      stdin; reset also clears lockout and ends sessions)
- [x] Web: setup page, sign-in page with return to the requested page, user
      menu with sign-out, Users page (admins: add, list, two-step delete),
      Account page (change password), automatic return to sign-in on 401,
      "could not check your session" state with retry
- [x] Tests
  - Server unit tests: 83 pass (23 new). Integration tests (real PostgreSQL 18
    and ClickHouse 26.8): 51 pass (10 new identity tests; Query API tests now
    sign in; PostgreSQL-down test now checks 503 with a session cookie).
  - Web unit tests (Vitest): 31 pass (10 new). ESLint and `tsc` clean.
  - Playwright: 15 tests in `scripts/e2e.sh` (6 new: setup with the code from
    the log and a wrong code first, setup cannot run twice, API refuses
    requests without a session, sign-in and return to the requested page,
    sign-out revokes the cookie server-side, admin adds a viewer who cannot
    manage users and loses access when deleted, password change).
- [x] End to end: `scripts/e2e.sh 60` passed on a fresh stack (setup code read
      from the server log, 401 without a session, all browser phases, ClickHouse
      and PostgreSQL outages with the same session surviving). Idle memory:
      server 179 MiB, PostgreSQL 24 MiB, ClickHouse 108 MiB, agent 14.3 MiB.
- [ ] API keys for scripts and automation
- [x] Audit log of sign-ins and user changes (M5)
- [ ] Changing a user's role in the UI (delete and re-add for now)
- [ ] Content-Security-Policy header

## M3 - Log management

Status: built and verified on 2026-12-06 (cloud workspace, Ubuntu 24.04, 4 vCPU);
ADR-018 **accepted** by the maintainer on 2026-12-07.

- [x] OTLP logs receiver: `POST /v1/logs` (protobuf and JSON) and gRPC
      `LogsService/Export`, agent token required, partial success for records
      that are too old, too far in the future or malformed; bodies over 64 KiB are
      cut and marked `hostlight.truncated`
- [x] Agent: file collection with globs and excludes, rotation by rename and by
      copytruncate, truncation, multiline (start pattern), severity detection,
      gzip/compressed files skipped; positions in `checkpoints.json`
- [x] Agent: journald through `journalctl --output=json --follow`, cursor kept
      across restarts, unit filter, priority mapped to severity
- [x] No loss and no duplicates across agent restarts and server errors: batches
      are spooled to disk with their positions before sending, and the server
      deduplicates retried batches (`insert_deduplication_token`). Torture test:
      3,000 lines, 10 agent restarts, rotation and 50 % HTTP 503 answers, every
      line stored exactly once
- [x] Log storage: ClickHouse `logs` table, ordered by time, daily partitions,
      ZSTD codecs, text index on the body, 7-day TTL (`Logs:RetentionDays`,
      applied on start)
- [x] Log search API: full-text words and "phrases", exclusions, `host:`,
      `service:`, `source:`, `level:`, `@attribute:value`, time range, cursor
      paging, volume histogram and facet counts
- [x] Live tail: `GET /api/v1/logs/tail` (Server-Sent Events, not SignalR, see
      ADR-018), same query language, at most 32 viewers, dropped lines counted
- [x] Dashboard Logs page: search box, host/service/source/level filters, time
      range, volume chart, expandable records with "filter by" buttons, live tail
      with pause and resume; link from the host page
- [x] Viewer role can read logs; agents can only write them (ADR-016)
- [ ] Retention settings in the UI (configuration only for now)
- [x] Parsing structured (JSON) log lines into attributes (M5)
- [x] Alerts on log queries (M5)
- [ ] Load test of ingestion on the 2 vCPU / 4 GB target
- [ ] Live tail across several server replicas (single server today)

## M4 - Alerting

Status: merged to `main` (PR #12, 2026-12-06). Built before M3 at the maintainer's choice (2026-12-06). All results from
runs on 2026-12-06 in the cloud workspace (Ubuntu 24.04, 4 vCPU).

- [x] ADR-017 accepted by the maintainer (2026-12-06): evaluation inside the server, one evaluator at a time
      through a PostgreSQL advisory lock, state and history in PostgreSQL,
      notifications through an outbox table
- [x] Alert rule model and UI: host offline, CPU, memory, swap, disk (one alert
      per mount point), load per CPU, and any gauge metric with label filters;
      threshold over a window (avg, max, min, latest) held for a duration; host
      scope by name; admins manage, viewers read
- [x] Evaluator with leader lock and persisted state machine (ok, pending,
      firing, no data); ClickHouse errors recorded per rule without stopping
      the others
- [x] Outbox-based notifications: email (SMTP via MailKit), Slack, Microsoft
      Teams (Workflows webhook with an Adaptive Card), generic webhook (JSON,
      optional HMAC-SHA256 signature); retries with backoff for about 4 hours;
      channel secrets encrypted with AES-256-GCM (`HOSTLIGHT_SECRET_KEY`)
- [x] Recovery notifications, deduplication, silences (by rule, host or both,
      5 minutes to 30 days; silences stop notifications, not evaluation)
- [x] Alert history (30 days by default) and a list of undelivered notifications
- [x] Default alert pack for hosts, seeded by the migration: host not
      reporting, high CPU, high memory, disk almost full, disk full
- [x] Dashboard: Alerts page (active and history), firing count in the
      navigation, alert banner on the host page, rule editor with a live
      preview, Silences and Channels pages with a Test button
- [x] Tests
  - Server unit tests: 123 pass (40 new). Integration tests (real PostgreSQL 18,
    ClickHouse 26.8, Mailpit): 59 pass (8 new: default rules and roles, CPU
    alert from pending to firing to resolved with one notification each, host
    offline with a silence, disk alerts per mount point and no data, webhook,
    Slack and Teams payloads with retry backoff, email through Mailpit,
    ClickHouse outage, only the advisory lock holder evaluates).
  - Web unit tests (Vitest): 38 pass (7 new). ESLint and `tsc` clean.
  - Playwright: 18 tests in `scripts/e2e.sh` (3 new: channels and test sends,
    a rule that fires, notifies, is silenced and resolves, viewers read-only).
- [x] End to end: `scripts/e2e.sh 60` passed on a fresh stack with Mailpit and a
      webhook sink, including a final phase where the agent stops and "Host not
      reporting" fires (60 s threshold) and reaches the webhook. Idle memory:
      server 203 MiB, PostgreSQL 27 MiB, ClickHouse 113 MiB, agent 14.6 MiB.
- [x] Live verification after merge (2026-12-06) on the real stack: email
      (Mailpit), Slack and Teams against local receivers that validate payloads
      the way the services do (Block Kit limits; Adaptive Card parsed with the
      official `adaptivecards` library), signed webhook, silences (fires while
      silenced without a notice, notice when the silence ends, resolved notice
      during a silence), recovery notices, and failures: HTTP 500, Slack-style
      404, unknown host, a hanging endpoint, SMTP down and back (retried and
      delivered), give-up after 10 attempts, server restart with pending rows.
      Real Slack and Teams workspaces were not used (none available).
- [x] Fix from that run: a hanging endpoint delayed every other notification
      by its 10 s timeout; channels are now sent to in parallel (new
      integration test, 60 integration tests pass)
- [x] Private-address protection for webhook targets (M5, PR #15)
- [x] Repeat notifications (M5)
- [ ] Grouping of several alerts into one message

## M5 - First release (v0.1) readiness

Status: in progress (2026-12-06). Benchmarks paused at the maintainer's request
(suite built). Release status: `docs/release/v0.1-status.md`.

- [x] Security review (threat model in `system-design.md` section 12):
      `docs/security/review-v0.1.md`. Fixed: webhook SSRF (public addresses
      only unless `HOSTLIGHT_ALLOWED_PRIVATE_TARGETS`, checked on every
      connection), CSP and hardening headers (Playwright fails on any CSP
      violation; it caught Vite's inlined fonts), trusted proxies for
      `X-Forwarded-For`. PR #15, merged. Open gaps listed in the review.
- [x] Agent packages (.deb, .rpm, tarball for amd64 and arm64, `SHA256SUMS`) and
      `scripts/install-agent.sh`. Tested 2026-12-06: install, permissions,
      enrollment as the `hostlight` user, restart after the token file is
      deleted, and upgrade keeping the configuration, in Ubuntu 24.04 and 22.04,
      Debian 12, Rocky Linux 9 and Arch containers (no systemd there); Fedora 43
      installs the package (agent run not checked: no `su` in the image). Under
      systemd: CI job on a clean Ubuntu VM (`scripts/test-install.sh`).
  - Bug found and fixed: the agent refused to start when its
    `enrollment_token_file` was missing, which the installer causes on purpose
    after enrollment.
- [x] Backup and restore (`scripts/backup.sh`, `scripts/restore.sh`):
      `scripts/test-backup-restore.sh` passed 2026-12-06 (admin sign-in,
      encrypted channel, 3 hosts, 1,860 samples and 3,000 log lines identical
      after deleting every volume and restoring; agent keys still work). Bug
      found: the new ClickHouse backup volume is owned by root, fixed in the
      script.
- [x] Installation guide `docs/deployment/install.md`, followed by the CI job.
- [x] CHANGELOG, release checklist, draft-release workflow on tags
      (`.github/workflows/release.yml`, untested until the first tag).
- [~] Benchmark suite (`bench/`): load generator, resource sampler, drop and
      duplicate checks, query latency, recovery, sustained load, regression
      check, alternatives runner (Prometheus, VictoriaMetrics, Loki,
      VictoriaLogs), workflow `Benchmarks`. Local smoke run with short phases in
      the 4-vCPU workspace: every phase stored exactly what was acknowledged
      (0 missing, 0 duplicates), including ClickHouse stopped 30 s, server
      killed and PostgreSQL stopped. Not run on the 2-vCPU VM; no published
      numbers.
- [x] API keys (ingest keys, `hlik_`) for OpenTelemetry SDKs and Collectors:
      admin page **Administration > API keys**, `ingest-keys` CLI, write-only,
      a sent `hostlight.agent.id` is dropped. Guide:
      `docs/deployment/opentelemetry.md`. Tests: 4 integration, 2 web.
      Metrics from keys are stored but not charted yet (dashboard is per agent host).
- [x] Audit log: sign-ins and failures, sign-outs, passwords, users, API keys,
      enrollment tokens, agents, alert rules, channels, silences (web and CLI),
      page **Administration > Audit log**, `GET /api/v1/audit-events`, pruned
      after `Audit:RetentionDays` (365). Tests: 2 integration (incl. no secrets
      in entries), 2 web.
- [x] Log retention in the UI (**Administration > Data retention**), with storage
      used per table; saved in PostgreSQL `settings`, overrides
      `Logs:RetentionDays`, applied on save and on start. Tests: 1 integration
      (TTL, restart, audit), 2 web.
- [x] JSON log lines: a body that is one JSON object becomes message
      (`message`, `msg`, `@m`, `log`), level (`level`, `severity`, `@l`,
      `levelname`, pino numbers) and flattened attributes (`http.status`),
      searchable with `@field:value`. Server side, `Ingestion:ParseJsonLogs`
      (default on). Tests: 11 unit, 1 integration.
- [x] Repeat notifications: per rule "Notify while firing" (every 30 min to
      every day; API 5 min to 7 days), `[STILL FIRING]` reminders, none while
      silenced. Tests: 1 integration (interval, silence, resolve), 1 web.
- [x] Log-search alerts: signal `log_count` counts records matching a Logs page
      search over the window (one alert per rule, 0 when nothing matches, link
      to the search in notifications). Tests: 1 integration (fires, resolves,
      host scope, validation), 2 web.
- [ ] Performance tests against targets on the 2 vCPU / 4 GB VM (paused)
- [x] Code of Conduct contact (maintainer, 2026-12-07)
- [x] ADR-018 review: accepted (maintainer, 2026-12-07)

## M6 - Tracing and APM

- [ ] OTLP traces receiver and storage
- [ ] Trace search and span waterfall
- [ ] Service list with latency, error rate, throughput
- [ ] Service dependency map
- [ ] .NET instrumentation guide and dashboards

## M7 - Production hardening

- [ ] OIDC SSO, finer RBAC (audit log built in M5)
- [ ] Rate limiting and per-tenant quotas
- [ ] Signed release artifacts, SBOM
- [ ] Windows agent; macOS agent

## Change log of this tracker

- 2026-12-05: Initial tracker created during M0 foundation work.
- 2026-12-05: Decisions approved, renamed to Hostlight, dev stack added and validated.
- 2026-12-05: Repository published and configured; M0 foundation complete except the
  solution skeleton, which M1 will create.
- 2026-12-05: M1 implemented: agent, enrollment, OTLP ingestion, ClickHouse storage, e2e and CI.
- 2026-12-05: M1 merged to `main` (PR #5); Dependabot Actions bumps merged (PRs #1-#3).
- 2026-12-05: ADR-013 to ADR-015 accepted; M2 dashboard and query API built and verified.
- 2026-12-06: M2.1 user accounts merged (PR #11); M4 alerting built and verified ahead of M3.
- 2026-12-06: M3 logs built and verified: file and journald collection, search, live tail (ADR-018 proposed).
- 2026-12-06: M5 release readiness: security fixes merged (PR #15), packages, installer, backup and
  restore, docs; benchmark suite built, runs paused. API keys for OpenTelemetry SDKs and Collectors. Audit log. Log retention in the UI. JSON log parsing. Repeat notifications. Log-search alerts.
- 2026-12-06: Firefox and WebKit cross-browser e2e pass merged (PR #18).
- 2026-12-07: Maintainer set the Code of Conduct contact and accepted ADR-018; benchmarks stay paused.
- 2026-12-07: Pre-release validation (PR #20): independent end-to-end test by a fresh agent, fixes for
  every failure it found (PostgreSQL outage data loss, notification order, outage error pages, install
  docs), follow-up security review, README and documentation overhaul with real screenshots.
