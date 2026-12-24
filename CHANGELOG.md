# Changelog

All notable changes to Hostlight are recorded here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/spec/v2.0.0.html). Until 1.0, minor
versions may contain breaking changes; they are listed under **Changed**.

## [Unreleased]

### Added

- Administrators can change another user’s role under **Administration > Users**.
  This ends their sessions and records the change in the audit log.

- **Try it locally in one command**: `scripts/try-local.sh` (macOS, Linux) and
  `scripts/try-local.ps1` (Windows) start the released server with Docker,
  plus a demo agent and sample logs, and open the setup page with the setup
  code filled in. The same setup runs in GitHub Codespaces from
  `.devcontainer/try`. See [Try Hostlight](docs/try-hostlight.md).
- **Demo mode** (`Demo:Enabled`): a password-free, read-only viewer sign-in for
  public demo instances.
- The setup page accepts the setup code in the address (`/setup#code=...`).

### Changed

- Setup hints and the "wrong setup code" message point to
  `sudo hostlight setup-code` instead of searching the server log.

## [0.1.0] - 2026-12-08

First release: self-hosted host metrics, logs and alerts for small teams,
ingested over OpenTelemetry and sized for a single 2 vCPU / 4 GB VM.

### Added

- **Cross-browser tests**: the end-to-end suite runs a pass over the main
  screens in Firefox and WebKit (Safari's engine) as well as Chromium.
- **Agent** (Go, Linux, amd64 and arm64): CPU, memory, swap, load, processes,
  file systems, disk I/O and network collectors reading `/proc` and `/sys`;
  log collection from files (globs, rotation by rename and copy-truncate,
  multiline) and journald; token enrollment; bounded in-memory buffer for
  metrics and a disk spool for logs, so restarts and outages lose nothing;
  hardened systemd unit running as the unprivileged `hostlight` user.
- **Agent packages and installer**: `.deb`, `.rpm` and tarball for amd64 and
  arm64, `SHA256SUMS`, and `install-agent.sh`, which checks that the server
  answers, picks the right package, verifies its checksum, configures the
  agent, enrolls it and starts it. A rejected token stops the agent with a
  clear message; the token is never printed or logged.
- **Server installer**: `install-server.sh`, one command from the release tag.
  It checks the machine, installs Docker when it is missing, verifies the
  server bundle against `SHA256SUMS`, generates secrets into a 0600 file,
  enables a systemd service and prints the first-run setup code. It never
  overwrites an existing installation.
- **`hostlight` command**: `status`, `version`, `setup-code`, `enroll-token`,
  `logs`, `backup`, `restore`, `upgrade` (verified download, backup first,
  downgrades refused), `rollback` and `uninstall` (keeps data unless
  `--purge`; installing again reuses it).
- **Add host**: admins get a ready-to-copy agent install command with a new
  enrollment token from the Hosts page.
- **Version reporting**: the server reports its version and source commit in
  the sidebar, `GET /api/v1/version` and `hostlight-server version`;
  development builds report `0.0.0-dev`.
- **Release pipeline**: tests and a full-history secret scan run first; the
  workflow builds a multi-platform server image (amd64, arm64) pinned by
  digest, installs the real artifacts on clean Ubuntu 22.04 and 24.04 VMs,
  and only then drafts the release. `SHA256SUMS` covers every file; files are
  not signed.
- **Server** (ASP.NET Core, .NET 10): OTLP metrics and logs over HTTP
  (protobuf and JSON, gzip) and gRPC, with per-agent keys and API keys for
  OpenTelemetry SDKs and Collectors (Administration > API keys, or the
  `ingest-keys` CLI), request limits,
  partial success and deduplication of retried batches; ClickHouse storage with
  15-day metric and 7-day log retention (log retention can be changed under
  Administration > Data retention); PostgreSQL for users, agents and alerts.
- **Audit log**: sign-ins (including failures), user, API key, agent and
  alerting changes with actor, address and target, under Administration >
  Audit log and `GET /api/v1/audit-events`; kept 365 days by default.
- **Dashboard**: host list with status and latest values; per-host charts for
  CPU, load, memory, swap, disks, file systems and network from 15 minutes to
  7 days; log search with filters, volume chart and live tail. JSON log lines
  are parsed into message, level and searchable fields (`@http.status:502`).
- **Accounts**: first-run administrator setup with a one-time code from the
  server log, admin and viewer roles, sign-in rate limit and account lockout,
  server-side sessions, command-line user management.
- **Alerting**: default host alerts, rules on any host signal or gauge metric
  or on the number of log records matching a search,
  notifications by email, Slack, Microsoft Teams and signed webhooks when an
  alert fires and when it resolves, optional reminders while it keeps firing,
  silences, 30 days of history; channel
  settings encrypted with `HOSTLIGHT_SECRET_KEY`.
- **Operations**: `scripts/backup.sh` and `scripts/restore.sh` (PostgreSQL dump,
  ClickHouse backup and the key file), tested end to end in CI; Docker Compose
  stack with resource limits for 2 vCPU / 4 GB.
- **Benchmarks**: an automated suite (`bench/`) for throughput, request and
  query latency, CPU and memory, missing and duplicated data, recovery and
  sustained load, a regression check against a stored baseline, and the same
  workloads against Prometheus, VictoriaMetrics, Loki and VictoriaLogs.

### Security

- Slack, Teams and webhook notifications can only reach public addresses
  (server-side request forgery protection), checked against the resolved address
  on every connection; internal targets must be allowed with
  `HOSTLIGHT_ALLOWED_PRIVATE_TARGETS`.
- Content-Security-Policy and other hardening headers on every response.
- `X-Forwarded-For` is trusted only from `HOSTLIGHT_TRUSTED_PROXIES`.
- Passwords are hashed with PBKDF2-HMAC-SHA512 at 210,000 iterations; older
  hashes are upgraded at the next sign-in.
- The server container drops all Linux capabilities, and the session
  cookie's `Secure` flag follows HTTPS behind a trusted proxy by default.

### Resilience

- Agents keep sending through a PostgreSQL outage: known keys are accepted
  from a last-known-good cache, unknown ones get a retryable 503, and the
  agent retries failed batches for up to 15 minutes, so no data is lost.
- The web UI explains a PostgreSQL outage within seconds instead of showing a
  blank or bare error page.
- Each notification channel delivers in order, so a resolved notice never
  arrives before a firing notice that is still being retried.

### Known limitations

See [`docs/release/v0.1-known-limitations.md`](docs/release/v0.1-known-limitations.md).

[Unreleased]: https://github.com/Somama12/hostlight/compare/v0.1.0...HEAD
[0.1.0]: https://github.com/Somama12/hostlight/releases/tag/v0.1.0
