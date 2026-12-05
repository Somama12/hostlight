# Hostlight

> **Status: pre-alpha.** Linux host monitoring works end to end: the agent
> reports over OpenTelemetry, the server stores metrics in ClickHouse, and the
> web dashboard shows them. There is **no login yet** (see
> [Security note](#security-note)). See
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
* Query API (`/api/v1/hosts...`) used by the dashboard

Next: user accounts and login, then log management and alerting. See the
roadmap in [`context/progress-track.md`](context/progress-track.md).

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
Open **<http://127.0.0.1:8080>**: you see the empty Hosts page with these same
instructions.

### 2. Create an enrollment token

```bash
docker compose -f deploy/compose/compose.yaml exec server \
  /app/hostlight-server enrollment-token create --ttl 24h --max-uses 10
```

The last line printed is the token (`hlet_...`). It is shown once.

### 3. Run the agent on a host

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

For a permanent install as a systemd service, and for agents on other machines
(they need HTTPS in front of the server), follow
[`docs/deployment/`](docs/deployment/README.md).

### 4. Use the dashboard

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

The dashboard and query API have **no authentication yet** (user accounts are
the next milestone). The Compose file binds every port to `127.0.0.1`, so only
the server machine can reach them. To accept agents from other machines, put a
TLS reverse proxy in front of the server and expose only `/v1/metrics` and
`/api/v1/agents/` publicly, or protect the rest with your proxy's
authentication. Do not publish port 8080 to the internet as is.

## Verify an installation

```bash
./scripts/e2e.sh        # Linux + Docker + Go + Node.js: full stack, real agent, browser tests, failure test
```

## Documentation

| | |
|---|---|
| Deployment | [`docs/deployment/`](docs/deployment/README.md) |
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
