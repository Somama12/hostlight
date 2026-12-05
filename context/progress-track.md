# Development Progress

> Authoritative tracker. A task is **done** only when implementation, validation,
> tests and documentation are all satisfactory. Status markers:
> `[ ]` not started · `[~]` in progress · `[!]` blocked · `[x]` done.

Last updated: 2026-12-05 (M1)

## Current status

| | |
|---|---|
| Project stage | Building the MVP |
| Current milestone | M1 (agent and metrics ingestion): merged to `main` |
| Overall status | Linux agent reports host metrics end to end into ClickHouse; M1 merged to `main` (PR #5); ADR-013, ADR-014 and ADR-015 accepted |
| Code written | Go agent (`src/agent`), ASP.NET Core server (`src/server`), tests (`tests/server`, Go tests next to code), Compose stack, server image, CI |
| Published | <https://github.com/Somama12/hostlight> (public since 2026-12-05) |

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

1. **Code of Conduct contact:** pending until the maintainer provides one.
   `CODE_OF_CONDUCT.md` keeps a clearly marked placeholder. Do not invent one.
2. **Trademark registers:** USPTO/EUIPO/UKIPO searches for "Hostlight" not yet
   done (not reachable from the build environment). Maintainer to run before
   investing in branding.
3. **Maintainer's Mac toolchain** not inspected (no folder connected).
4. **Docker image builds in the cloud workspace** need the workspace proxy CA
   injected locally (not committed); GitHub runners build the Dockerfile as is.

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
      CONTRIBUTING, CODE_OF_CONDUCT (contact pending), SECURITY, .gitignore,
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
- [ ] Ingest keys for OTel SDKs and Collectors (only agent keys exist) - moves to M2
- [ ] Histogram metric types (refused with partial success for now) - M3 per ADR-003
- [ ] Agent packages (.deb, .rpm) and install script - M5 as planned
- [ ] Agent tested on a second distribution and on arm64 hardware (arm64 is only cross-compiled)

## M2 - Monitoring UI

- [ ] Web app skeleton with design tokens from `theme.md`
- [ ] Authentication (local accounts, sessions, roles) and first-admin setup
- [ ] Host inventory list with status
- [ ] Host detail page with automatic dashboards
- [ ] Time-series query API with rollups and result caps
- [ ] Time-range picker and refresh interval
- [ ] Playwright end-to-end tests for the main flows

## M3 - Log management

- [ ] OTLP logs receiver
- [ ] Agent: file and journald log collection
- [ ] Log storage schema and retention
- [ ] Log search, filters, severity, time range
- [ ] Live tail (SignalR)
- [ ] Retention settings in UI

## M4 - Alerting

- [ ] Alert rule model and UI
- [ ] Evaluator with leader lock and persisted state machine
- [ ] Outbox-based notifications: email, Slack, Microsoft Teams, webhook
- [ ] Recovery notifications, deduplication, silences
- [ ] Alert history
- [ ] Default alert pack for hosts

## M5 - First release (v0.1) readiness

- [ ] Security review (threat model in `system-design.md` section 12)
- [ ] Performance tests against targets
- [ ] Failure recovery tests (ClickHouse down, PG down, network partition, restarts)
- [ ] Backup and restore tested
- [ ] Installation documentation verified on clean Ubuntu and Debian VMs
- [ ] Agent packages (.deb, .rpm, tarball) and install script
- [ ] CHANGELOG and release process

## M6 - Tracing and APM

- [ ] OTLP traces receiver and storage
- [ ] Trace search and span waterfall
- [ ] Service list with latency, error rate, throughput
- [ ] Service dependency map
- [ ] .NET instrumentation guide and dashboards

## M7 - Production hardening

- [ ] OIDC SSO, finer RBAC, audit log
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
