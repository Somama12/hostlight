# Hostlight

> **Status: pre-alpha.** Linux host monitoring works end to end: the agent
> reports over OpenTelemetry, the server stores metrics in ClickHouse, and the
> web dashboard shows them behind a sign-in with admin and viewer roles, and
> alerts notify you by email, Slack, Teams or webhook. See
> [`context/progress-track.md`](context/progress-track.md).

Self-hosted, open-source observability for small teams: metrics, logs and alerts
in minutes, built on OpenTelemetry.

## Why

* **Simple to run.** One application server plus ClickHouse and PostgreSQL, installed
  with Docker Compose. Target: the full stack on a 2 vCPU / 4 GB VM.
* **Standards-based.** Everything is ingested over OpenTelemetry (OTLP). Use our
  agent, any OpenTelemetry SDK, or an OpenTelemetry Collector.
* **Nothing held back.** No enterprise edition. SSO, roles and audit logs are planned
  for the open-source core.

## What works today

* Linux host agent (Go, single static binary) with token enrollment
* Host dashboard: overview of all hosts with status and last seen, and per host
  CPU by mode, load average, memory and swap, disk throughput and operations,
  file system usage, network traffic and packets, uptime
* Time ranges from 15 minutes to 7 days, automatic refresh, shareable URLs
* User accounts: first-run administrator setup, sign-in and sign-out, admin
  and viewer roles, user management, password change, account lockout
* Alerting: a default set of host alerts (host not reporting, high CPU, high
  memory, disk almost full, disk full), your own rules on any host signal or
  gauge metric, notifications by email, Slack, Microsoft Teams or webhook when
  an alert fires and when it resolves, silences, and 30 days of alert history
* Logs from files and journald: search with filters, volume chart and live tail
* Query API (`/api/v1/hosts...`, `/api/v1/logs...`, `/api/v1/alerts...`) used by
  the dashboard, available only to signed-in users
* Agent packages (`.deb`, `.rpm`, tarball) with an install script, and
  backup and restore scripts

Next: the v0.1 release ([status](docs/release/v0.1-status.md),
[known limitations](docs/release/v0.1-known-limitations.md)). Roadmap:
[`context/progress-track.md`](context/progress-track.md).

## Install

You need a Linux machine with Docker and Docker Compose v2 (2 vCPU and 4 GB RAM
is enough for a small fleet), plus Go 1.26 or newer to build the agent until
packages are published.

### 1. Start the server

```bash
git clone https://github.com/Somama12/hostlight.git && cd hostlight
./scripts/dev-env.sh                                   # random database passwords in deploy/compose/.env
docker compose -f deploy/compose/compose.yaml up -d --build --wait
```

The first build takes a few minutes (it compiles the server and the web UI).

### 2. Create the administrator account

On first start the server prints a one-time setup code to its log:

```bash
docker compose -f deploy/compose/compose.yaml logs server | grep "setup code"
```

Open **<http://127.0.0.1:8080>**, enter the code (format `XXXX-XXXX-XXXX`),
and choose a user name and a password of at least 12 characters. You are signed
in and see the empty Hosts page with these same instructions. The code changes
each time the server restarts and stops working once an administrator exists.

Add more people under **Users** (admins only) as **Admin** (can manage users)
or **Viewer** (read-only). From the command line (the password is read from
standard input, so it stays out of your shell history):

```bash
printf '%s\n' "$PASSWORD" | docker compose -f deploy/compose/compose.yaml exec -T server \
  /app/hostlight-server users create alice --role viewer
docker compose -f deploy/compose/compose.yaml exec server /app/hostlight-server users list
```

Forgot a password, or locked out after 5 wrong attempts? Reset it (this also
ends that user's sessions):

```bash
printf '%s\n' "$NEW_PASSWORD" | docker compose -f deploy/compose/compose.yaml exec -T server \
  /app/hostlight-server users reset-password alice
```

### 3. Create an enrollment token

```bash
docker compose -f deploy/compose/compose.yaml exec server \
  /app/hostlight-server enrollment-token create --ttl 24h --max-uses 10
```

The last line printed is the token (`hlet_...`). It is shown once.

### 4. Run the agent on a host

Build it (any machine with Go; the binary is static):

```bash
cd src/agent && CGO_ENABLED=0 go build -trimpath -ldflags "-s -w" -o hostlight-agent ./cmd/hostlight-agent
```

Quick try on the same machine as the server:

```bash
HOSTLIGHT_SERVER_URL=http://127.0.0.1:8080 HOSTLIGHT_INSECURE=true \
HOSTLIGHT_ENROLLMENT_TOKEN=hlet_... HOSTLIGHT_STATE_DIR=/tmp/hostlight-agent \
./hostlight-agent run
```

For a permanent install as a systemd service (packages and `install-agent.sh`),
and for agents on other machines (they need HTTPS in front of the server),
follow [`docs/deployment/install.md`](docs/deployment/install.md). Back up with
`scripts/backup.sh` ([guide](docs/deployment/backup-restore.md)).

### 5. Use the dashboard

* **Hosts** lists every enrolled host with its status (Online: metrics in the
  last 2 minutes; Stale; Offline; Pending: enrolled but nothing received yet),
  last seen time and latest CPU, memory, fullest disk, load and uptime. Filter by
  name; click a host to open it.
* **Host page**: stat tiles for the latest values, charts for the selected time
  range, and a file system table. Pick the range (15m, 1h, 6h, 24h, 7d) and the
  automatic refresh interval (default 30 s) in the top bar; both are kept in the
  URL, so a link opens the same view. Hover a chart for exact values; the
  crosshair is shared across charts. Gaps in a chart mean no data was received.
* If ClickHouse is unavailable, the host list still loads (with a warning) and
  charts show an error with a retry button; they recover by themselves.

## Security note

The dashboard and query API need a signed-in user; agents authenticate with
their own keys. Sessions are server-side and end on sign-out, after 12 hours
idle or 7 days at most; passwords are hashed with PBKDF2 (ASP.NET Core
Identity). The Compose file binds every port to `127.0.0.1`, so only the server
machine can reach it. To reach it from elsewhere, put a TLS reverse proxy in
front of the server and set `HOSTLIGHT_SECURE_COOKIE=true` in
`deploy/compose/.env` so the session cookie is only sent over HTTPS. Finish the first-run setup before you
expose the server: until an administrator exists, anyone who has the setup code
from the log can create one. Design: ADR-016 in
[`context/system-design.md`](context/system-design.md).

## Verify an installation

```bash
./scripts/e2e.sh        # Linux + Docker + Go + Node.js: full stack, real agent, browser tests, failure test
```

## Documentation

| | |
|---|---|
| Install | [`docs/deployment/install.md`](docs/deployment/install.md) |
| Backup and restore | [`docs/deployment/backup-restore.md`](docs/deployment/backup-restore.md) |
| Deployment reference | [`docs/deployment/`](docs/deployment/README.md) |
| Security review | [`docs/security/review-v0.1.md`](docs/security/review-v0.1.md) |
| Release | [`CHANGELOG.md`](CHANGELOG.md), [`docs/release/`](docs/release/checklist.md) |
| Benchmarks | [`bench/`](bench/README.md) |
| API | [`docs/api/`](docs/api/README.md) |
| Development | [`docs/development/`](docs/development/README.md) |
| Product overview | [`context/project-overview.md`](context/project-overview.md) |
| Architecture and decisions | [`context/system-design.md`](context/system-design.md) |
| Design system | [`context/theme.md`](context/theme.md) |

## Contributing

Contributions are welcome. Read [CONTRIBUTING.md](CONTRIBUTING.md) and the
[Code of Conduct](CODE_OF_CONDUCT.md). Report security issues privately as
described in [SECURITY.md](SECURITY.md).

## License

[Apache License 2.0](LICENSE).
