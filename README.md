<h1 align="center">Hostlight</h1>

<p align="center">
  <strong>Self-hosted, open-source observability for small teams.</strong><br/>
  Host metrics, logs and alerts for your Linux servers, running in minutes on one small VM, built on OpenTelemetry.
</p>

<p align="center">
  <a href="LICENSE"><img alt="License: Apache-2.0" src="https://img.shields.io/badge/license-Apache--2.0-blue"></a>
  <img alt="Status: pre-release" src="https://img.shields.io/badge/status-pre--release-orange">
  <img alt="Server: .NET 10" src="https://img.shields.io/badge/server-.NET%2010-512bd4">
  <img alt="Agent: Go" src="https://img.shields.io/badge/agent-Go-00add8">
  <img alt="Ingestion: OTLP" src="https://img.shields.io/badge/ingestion-OpenTelemetry%20OTLP-425cc7">
</p>

<p align="center">
  <a href="#quick-start">Quick start</a> ·
  <a href="#features">Features</a> ·
  <a href="#screenshots">Screenshots</a> ·
  <a href="docs/README.md">Documentation</a> ·
  <a href="#roadmap">Roadmap</a>
</p>

![Hostlight host page: CPU, load, memory, disk and network charts for one server](docs/assets/screenshots/host-detail.png)

## What is Hostlight?

Hostlight watches your Linux servers and tells you when something is wrong.
Install a small agent on each host and you get live CPU, memory, disk and
network charts, searchable logs with live tail, and alerts by email, Slack,
Microsoft Teams or webhook, all in one web dashboard that you host yourself.

It is built for teams that have outgrown `ssh` and `top` but do not want to
run (or pay for) a large monitoring platform:

* **One small machine.** One application server plus ClickHouse and PostgreSQL,
  started with Docker Compose. The whole stack is sized for 2 vCPU and 4 GB RAM.
* **Working in minutes.** Start the server, create an admin, run one command per
  host. Five useful alert rules exist from the start.
* **Standards, not lock-in.** Everything arrives over OpenTelemetry (OTLP). Use
  the Hostlight agent, or send metrics and logs from any OpenTelemetry SDK or
  Collector with an API key.
* **Nothing held back.** Apache-2.0, no enterprise edition, no telemetry back to
  us. Roles, audit log and API keys are in the open-source core.

> **Status: pre-release.** Hostlight works end to end and is tested in CI on
> every change, but v0.1 has not been released yet: you build the server image
> and agent packages from this repository. See
> [known limitations](docs/release/v0.1-known-limitations.md) before using it
> for anything important.

## Features

| | |
|---|---|
| **Host metrics** | CPU by mode, load, memory and swap, disk throughput and operations, file systems, network traffic and errors, processes, uptime, every 15 seconds. Ranges from 15 minutes to 7 days, auto-refresh, shareable URLs. [Guide](docs/guides/metrics.md) |
| **Logs** | Follows log files (with rotation) and the systemd journal; parses JSON logs; full-text search with filters such as `service:nginx level:error -healthz`; volume chart; live tail. No lost or duplicated lines across restarts and outages. [Guide](docs/guides/logs.md) |
| **Alerting** | Default host rules (host down, CPU, memory, disk), your own rules on any host signal, metric or log search; email, Slack, Teams and signed webhooks for firing and resolved; reminders, silences, 30 days of history. [Guide](docs/guides/alerting.md) |
| **Users and access** | First-run admin setup, admin and viewer roles enforced by the API, server-side sessions, account lockout, audit log, API keys for OpenTelemetry senders. [Guide](docs/guides/users-and-access.md) |
| **Linux agent** | One static Go binary (about 9 MB), reads `/proc` and `/sys` directly, runs as an unprivileged systemd service, buffers during outages. `.deb`, `.rpm` and tarball for amd64 and arm64. |
| **Operations** | Health and readiness endpoints, backup and restore scripts, data retention settings, degraded-mode UI when a database is down. |

## Screenshots

All screenshots are from a running Hostlight instance with real data: three
agents on one 4-vCPU VM (`web-01` on the VM itself, `api-01` and `db-01` in
containers, so their CPU and memory figures are the VM's), nginx serving real
requests, and a demo service writing JSON logs. A small data disk on `web-01`
was filled on purpose so that a disk alert fires. Captured 2026-12-07.

| | |
|---|---|
| ![Hosts list with status, CPU, memory, fullest disk, load and uptime](docs/assets/screenshots/hosts.png) **Hosts**: every host with status and latest values | ![Host page with charts](docs/assets/screenshots/host-detail.png) **Host page**: stat tiles and charts for any time range |
| ![Log search filtered to the checkout service](docs/assets/screenshots/logs-search.png) **Logs**: search, filters and volume chart | ![Live tail of logs from all hosts](docs/assets/screenshots/logs-live.png) **Live tail**: new lines within a second |
| ![Active alerts](docs/assets/screenshots/alerts-active.png) **Alerts**: what is firing, where, and since when | ![Alert rule editor](docs/assets/screenshots/alert-rule-editor.png) **Rule editor**: the rule as a sentence while you type |
| ![Alert rules list](docs/assets/screenshots/alert-rules.png) **Rules**: state and last check of every rule | ![Notification channels](docs/assets/screenshots/alert-channels.png) **Channels**: email, Slack, Teams and webhooks |

More: [sign-in](docs/assets/screenshots/login.png),
[audit log](docs/assets/screenshots/audit-log.png),
[log record details](docs/assets/screenshots/logs-detail.png).

## Architecture

```mermaid
flowchart LR
    subgraph Hosts["Your Linux hosts"]
        A["hostlight-agent<br/>metrics · log files · journald"]
    end
    O["OpenTelemetry SDKs<br/>and Collectors"]
    U["Browser"]
    subgraph Server["Docker Compose on one machine"]
        P["TLS reverse proxy<br/>(yours)"]
        S["hostlight-server<br/>OTLP ingestion · REST API<br/>alerting · web UI"]
        CH[("ClickHouse<br/>metrics and logs")]
        PG[("PostgreSQL<br/>users, agents, rules,<br/>alert state, audit log")]
    end
    N["Email · Slack · Teams · webhooks"]
    A -- "OTLP/HTTP + agent key" --> P
    O -- "OTLP + API key" --> P
    U -- "HTTPS" --> P
    P --> S
    S --> CH
    S --> PG
    S -- "notifications" --> N
```

* **Agent** (Go): collects every 15 s, keeps data in memory (metrics) and on
  disk (logs) while the server is unreachable, and resends with batch ids so
  nothing is stored twice.
* **Server** (ASP.NET Core, .NET 10): one process for ingestion, queries,
  alert evaluation and notifications, and the React web UI. A modular monolith,
  so there is one thing to run and upgrade.
* **ClickHouse** stores metrics (15 days) and logs (7 days by default, with a
  full-text index); **PostgreSQL** stores everything else.

Details: [architecture](docs/architecture/README.md) and the
[architecture decision records](docs/architecture/decisions.md).

## Quick start

You need a Linux machine with **Docker Engine 24+ and Compose v2** (2 vCPU and
4 GB RAM is enough for a small fleet) and **Go 1.26+** to build the agent until
packages are published (an older Go downloads 1.26 by itself unless
`GOTOOLCHAIN=local` is set).

The Compose project is named `hostlight`. If this machine already runs a
Hostlight stack you want to keep separate, add `-p <another-name>` to every
`docker compose` command below and set `HOSTLIGHT_BIND` in
`deploy/compose/.env` to another local address (for example `127.0.0.2`).

### 1. Start the server

```bash
git clone https://github.com/Somama12/hostlight.git && cd hostlight
./scripts/dev-env.sh                                       # random passwords and keys in deploy/compose/.env
docker compose -f deploy/compose/compose.yaml up -d --build --wait
```

The first build takes a few minutes. When the command returns, three containers
are healthy.

### 2. Create the administrator

```bash
docker compose -f deploy/compose/compose.yaml logs server | grep "setup code"
```

Open <http://127.0.0.1:8080>, enter the code, and choose a user name and a
password (12 characters or more).

### 3. Watch this machine

```bash
TOKEN=$(docker compose -f deploy/compose/compose.yaml exec -T server \
  /app/hostlight-server enrollment-token create --ttl 1h --max-uses 1)
cd src/agent && CGO_ENABLED=0 go build -trimpath -ldflags "-s -w" -o hostlight-agent ./cmd/hostlight-agent
HOSTLIGHT_SERVER_URL=http://127.0.0.1:8080 HOSTLIGHT_INSECURE=true \
HOSTLIGHT_ENROLLMENT_TOKEN=$TOKEN HOSTLIGHT_STATE_DIR=/tmp/hostlight-agent \
HOSTLIGHT_LOG_FILES='/var/log/*.log' ./hostlight-agent run
```

Within a minute the host appears on the **Hosts** page with live charts. The
agent follows the `/var/log/*.log` files your user can read from their current
end, so lines written from now on appear on the **Logs** page (set
`start_at: beginning` to read existing lines, see the
[logs guide](docs/guides/logs.md)). Stop the agent with Ctrl+C.

The agent's identity comes from the machine ID: enrolling the same machine
again (for example installing the package after this trial) replaces this
agent's key, so stop the trial agent first.

That is a local trial. For real hosts (HTTPS, packages, systemd), follow the
[installation guide](docs/deployment/install.md).

## Installation

| Step | Guide |
|---|---|
| Requirements, server, first admin | [Install: 1 and 2](docs/deployment/install.md#1-start-the-server) |
| HTTPS reverse proxy (needed before other machines connect) | [Install: 3](docs/deployment/install.md#3-put-https-in-front-of-the-server) |
| Agent packages and `install-agent.sh` on each host | [Install: 4](docs/deployment/install.md#4-install-the-agent) |
| Log collection | [Install: 5](docs/deployment/install.md#5-collect-logs) |
| Notifications | [Install: 6](docs/deployment/install.md#6-set-up-notifications) |
| Upgrading | [Install: upgrading](docs/deployment/install.md#upgrading) |

**Docker Compose** is the supported deployment ([ADR-006](docs/architecture/decisions.md#adr-006-docker-compose-is-the-supported-deployment)): one server, one
ClickHouse, one PostgreSQL on a single machine. Kubernetes and Helm are not
supported yet.

### Linux agent

The agent runs on any Linux with systemd (amd64, arm64). Install it with the
packages and `install-agent.sh`:

```bash
scripts/package-agent.sh 0.1.0 amd64                     # on a build machine: dist/*.deb, *.rpm, *.tar.gz, SHA256SUMS
sudo sh install-agent.sh --package-dir ./dist \
  --server https://hostlight.example.com --token hlet_...  # on each host
```

Configuration lives in `/etc/hostlight/agent.yaml`:

```yaml
server_url: https://hostlight.example.com
enrollment_token_file: /etc/hostlight/enrollment-token   # used once, then the agent has its own key
labels:
  deployment.environment.name: production
logs:
  files:
    - paths: ["/var/log/nginx/*.log"]
      service: nginx
  journald:
    enabled: true
```

`hostlight-agent collect` prints what the agent measures without sending
anything. All options: [configuration reference](docs/deployment/configuration.md#agent).

## Configuration

Server settings go in `deploy/compose/.env`. The most important ones:

| Variable | Purpose |
|---|---|
| `HOSTLIGHT_SECRET_KEY` | Encrypts notification channel settings. Generated by `dev-env.sh`; back it up. |
| `HOSTLIGHT_PUBLIC_URL` | Dashboard URL for links in notifications |
| `HOSTLIGHT_SECURE_COOKIE`, `HOSTLIGHT_TRUSTED_PROXIES` | Settings for running behind a TLS reverse proxy |
| `SMTP_HOST`, `SMTP_FROM`, `SMTP_USER`, `SMTP_PASSWORD` | Email notifications |
| `HOSTLIGHT_ALLOWED_PRIVATE_TARGETS` | Internal addresses webhooks may post to (default: public only) |

Every setting, with defaults: [configuration reference](docs/deployment/configuration.md).

## Using Hostlight

* **[Metrics](docs/guides/metrics.md)**: what each chart shows, how values are
  computed (for example why "used memory" differs slightly from `free`), and
  every metric the agent sends.
* **[Logs](docs/guides/logs.md)**: collecting files and the journal, the search
  language (`"phrase"`, `-exclude`, `host:`, `service:`, `level:warn`,
  `@attribute:value`), live tail and retention.
* **[Alerting](docs/guides/alerting.md)**: the default rules, writing your own,
  setting up email, Slack, Teams and webhooks (with HMAC signature
  verification), silences and delivery guarantees.
* **[Users, roles and API access](docs/guides/users-and-access.md)**: admin and
  viewer permissions, sessions, agent keys, API keys and the audit log.

### API

The dashboard is built on a JSON REST API that you can script against with a
session cookie:

```bash
H='-H Content-Type:application/json -H X-Hostlight-Client:script'
curl -s -c cookies.txt $H -X POST http://127.0.0.1:8080/api/v1/auth/login \
  -d '{"user_name":"alice","password":"..."}'
curl -s -b cookies.txt http://127.0.0.1:8080/api/v1/hosts | jq '.hosts[] | {host_name, status}'
curl -s -b cookies.txt "http://127.0.0.1:8080/api/v1/logs?q=service:nginx%20level:error&range=1h" | jq '.records[].body'
```

Telemetry comes in over standard OTLP (`/v1/metrics` and `/v1/logs` over
HTTP, or gRPC on port 4317). Point any OpenTelemetry SDK or Collector at
Hostlight with an API key ([guide](docs/deployment/opentelemetry.md)):

```bash
OTEL_EXPORTER_OTLP_ENDPOINT=https://hostlight.example.com
OTEL_EXPORTER_OTLP_HEADERS="Authorization=Bearer hlik_..."
```

Full reference: [API documentation](docs/api/README.md) and
[server command line](docs/reference/cli.md).

## Security

* All dashboard and API access needs a signed-in user; viewers are read-only,
  enforced by the server. Passwords are hashed with PBKDF2-HMAC-SHA512 (210,000
  iterations); sessions are server-side, HTTP-only and `SameSite=Strict`.
* Agents and OpenTelemetry senders use their own write-only keys, stored as
  hashes. An agent key can only write its own host's data.
* Compose binds every port to `127.0.0.1`. Put a TLS reverse proxy in front
  before anything else connects, and **finish the first-run setup before
  exposing the server**: until an admin exists, the setup code in the log is
  the only guard.
* Webhook, Slack and Teams channels cannot reach private or cloud metadata
  addresses unless you allow them; channel settings are encrypted at rest.
* The server container runs as non-root with a read-only file system and no
  Linux capabilities; responses carry a strict Content Security Policy.

Read the [security review](docs/security/review-v0.1.md) for what was checked,
what was fixed and the open risks. Report vulnerabilities privately as
described in [SECURITY.md](SECURITY.md).

## Backup and restore

```bash
scripts/backup.sh /var/backups/hostlight/$(date +%F)     # PostgreSQL, ClickHouse and the .env, while running
scripts/restore.sh /var/backups/hostlight/2026-12-07     # same or new machine
```

A backup includes `deploy/compose/.env`, which holds the database passwords and
the channel encryption key: store backups like credentials. See
[backup and restore](docs/deployment/backup-restore.md).

## Troubleshooting

The most common problems (build behind a corporate proxy, ClickHouse open-file
limit, hosts stuck in Pending, missing logs, notifications not arriving) and
their fixes are in [troubleshooting](docs/troubleshooting.md). Start with
`docker compose -f deploy/compose/compose.yaml logs server` and
`journalctl -u hostlight-agent`; every error in the UI shows a correlation id
you can search for in the server log.

## Development

```bash
cd src/agent && go test ./...                                     # agent
cd src/server && dotnet build Hostlight.slnx && \
  dotnet test --project ../../tests/server/Hostlight.UnitTests    # server (integration tests need Docker)
cd src/web && npm ci && npm test && npm run dev                   # web UI on :5173
./scripts/e2e.sh                                                  # full stack, real agent, browser tests
```

CI runs on every pull request: Go, .NET unit and integration tests (real
PostgreSQL and ClickHouse), web unit tests, an end-to-end run with a real agent
and Playwright in Chromium, Firefox and WebKit, an install test on a clean VM
with systemd, package installs on five distributions, backup and restore,
vulnerability scans and a secret scan. See the
[development guide](docs/development/README.md) and
[CONTRIBUTING.md](CONTRIBUTING.md).

## Roadmap

**Available today** (in this repository, not yet released): the Linux agent
and host metrics, logs with search and live tail, alerting by email, Slack,
Microsoft Teams and webhooks, accounts with admin and viewer roles, API keys
for OpenTelemetry senders, an audit log, agent packages, and backup and
restore. See the [known limitations](docs/release/v0.1-known-limitations.md).

**Planned** (none of this exists yet; order and scope may change):

* **First stable release:** published performance benchmarks on a 2 vCPU /
  4 GB VM, then v0.1 with prebuilt server images and agent packages.
* **Distributed tracing:** trace ingestion over OTLP, trace search and views,
  and service maps.
* **Access control:** OIDC single sign-on and more granular roles and
  permissions.
* **Ingestion limits:** rate limits and usage quotas per key and per source.
* **More platforms:** Windows and macOS agents.
* **Supply chain:** signed releases and a software bill of materials (SBOM).

Ideas and requests are welcome as
[feature requests](https://github.com/Somama12/hostlight/issues/new/choose).

## License and project

Hostlight is licensed under the [Apache License 2.0](LICENSE).
Contributions are welcome under the [Developer Certificate of Origin](CONTRIBUTING.md#developer-certificate-of-origin);
please read the [Code of Conduct](CODE_OF_CONDUCT.md). Changes are listed in the
[CHANGELOG](CHANGELOG.md).
