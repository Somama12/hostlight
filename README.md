<h1 align="center">Hostlight</h1>

<p align="center">
  <strong>Self-hosted, open-source observability for small teams.</strong><br/>
  Host metrics, logs and alerts for your Linux servers, running in minutes on one small VM, built on OpenTelemetry.
</p>

<p align="center">
  <a href="LICENSE"><img alt="License: Apache-2.0" src="https://img.shields.io/badge/license-Apache--2.0-blue"></a>
  <a href="https://github.com/Somama12/hostlight/releases"><img alt="Release" src="https://img.shields.io/github/v/release/Somama12/hostlight?label=release"></a>
  <img alt="Server: .NET 10" src="https://img.shields.io/badge/server-.NET%2010-512bd4">
  <img alt="Agent: Go" src="https://img.shields.io/badge/agent-Go-00add8">
  <img alt="Ingestion: OTLP" src="https://img.shields.io/badge/ingestion-OpenTelemetry%20OTLP-425cc7">
</p>

<p align="center">
  <a href="docs/assets/demo/hostlight-demo.mp4">Demo video</a> ·
  <a href="#quick-start">Quick start</a> ·
  <a href="#features">Features</a> ·
  <a href="#screenshots">Screenshots</a> ·
  <a href="docs/README.md">Documentation</a> ·
  <a href="#roadmap">Roadmap</a>
</p>

<p align="center">
  <a href="docs/assets/demo/hostlight-demo.mp4"><img alt="Hostlight in action: hosts list, host charts, log live tail and a firing disk alert" src="docs/assets/demo/hostlight-demo-preview.gif" width="880"></a><br/>
  <a href="docs/assets/demo/hostlight-demo.mp4"><strong>▶ Watch the 90-second demo with narration</strong></a>: install, first sign-in, adding a host, charts, logs, alerts and users.
</p>

## What is Hostlight?

Hostlight watches your Linux servers and tells you when something is wrong.
Install a small agent on each host and you get live CPU, memory, disk and
network charts, searchable logs with live tail, and alerts by email, Slack,
Microsoft Teams or webhook, all in one web dashboard that you host yourself.

It is built for teams that have outgrown `ssh` and `top` but do not want to
run (or pay for) a large monitoring platform:

* **One small machine.** One application server plus ClickHouse and PostgreSQL,
  started with Docker Compose. The whole stack is sized for 2 vCPU and 4 GB RAM.
* **One command to install.** One command installs the server, and the
  dashboard gives you one command per host. Five useful alert rules exist from
  the start.
* **Standards, not lock-in.** Everything arrives over OpenTelemetry (OTLP). Use
  the Hostlight agent, or send metrics and logs from any OpenTelemetry SDK or
  Collector with an API key.
* **Nothing held back.** Apache-2.0, no enterprise edition, no telemetry back to
  us. Roles, audit log and API keys are in the open-source core.

> **Status: first release (v0.1.0).** Hostlight works end to end and CI tests
> it on every change, including installing it on clean VMs. It is young
> software: read the [known limitations](docs/release/v0.1-known-limitations.md)
> before you use it for anything important.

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

You need a Linux server with systemd (amd64 or arm64), 2 vCPU, 4 GB RAM and
20 GB of disk. Docker is installed for you if it is missing.

### 1. Install the server

```bash
curl -fsSL https://raw.githubusercontent.com/Somama12/hostlight/v0.1.0/scripts/install-server.sh | sudo bash
```

The installer:

* checks the machine
* downloads the v0.1.0 release and verifies its SHA-256 checksum
* generates the database passwords and keys
* starts Hostlight as a systemd service that is enabled at boot
* prints the dashboard address and a one-time setup code

To read the script first, download it, read it, then run
`sudo bash install-server.sh`.

### 2. Create the administrator

Hostlight listens on `127.0.0.1:8080`. From your computer, forward the port
with `ssh -L 8080:127.0.0.1:8080 you@your-server` and open
<http://127.0.0.1:8080>. Enter the setup code, then choose a user name and
password.

### 3. Add a monitored server

In the dashboard, open **Hosts > Add host** and copy the command it shows. Run
it on each Linux host you want to watch:

```bash
curl -fsSL https://raw.githubusercontent.com/Somama12/hostlight/v0.1.0/scripts/install-agent.sh | \
  sudo sh -s -- --server https://hostlight.example.com --token hlet_...
```

The host appears within a minute, with live charts. Agents on other machines
connect over HTTPS, so put a reverse proxy such as Caddy in front of port 8080
first ([how](docs/deployment/install.md#3-put-https-in-front-of-the-server)).

### Manage it

```bash
sudo hostlight status       # is everything running?
sudo hostlight backup       # back up data and settings
sudo hostlight upgrade      # move to the newest release (backs up first)
sudo hostlight uninstall    # remove it (keeps data unless --purge)
```

## Installation

The [installation guide](docs/deployment/install.md) has every detail:

| Topic | Guide |
|---|---|
| Requirements, and which distributions are tested | [Requirements](docs/deployment/install.md#requirements) |
| What the server installer does, and its options | [Install the server](docs/deployment/install.md#1-install-the-server) |
| HTTPS reverse proxy (needed before other machines connect) | [Put HTTPS in front](docs/deployment/install.md#3-put-https-in-front-of-the-server) |
| Adding hosts, the agent installer, removing an agent | [Add hosts](docs/deployment/install.md#4-add-hosts) |
| Log collection and notifications | [Collect logs](docs/deployment/install.md#5-collect-logs), [notifications](docs/deployment/install.md#6-set-up-notifications) |
| Upgrading, rolling back, uninstalling | [Upgrading](docs/deployment/install.md#upgrading), [uninstalling](docs/deployment/install.md#uninstalling) |
| Building from source | [Install from source](docs/deployment/install.md#install-from-source) |

**Docker Compose** is the supported deployment ([ADR-006](docs/architecture/decisions.md#adr-006-docker-compose-is-the-supported-deployment)):
one server, one ClickHouse and one PostgreSQL on a single machine. Kubernetes
and Helm are not supported yet.

Each release has the server bundle, the agent packages (`.deb`, `.rpm` and a
tarball, for amd64 and arm64), both install scripts and `SHA256SUMS`. The
server image is `ghcr.io/somama12/hostlight-server`. The installers verify
every download against `SHA256SUMS`. Release files are not signed yet.

### Linux agent

The agent's configuration lives in `/etc/hostlight/agent.yaml`:

```yaml
server_url: https://hostlight.example.com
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

Server settings go in `/etc/hostlight/server.env`; apply them with
`sudo systemctl restart hostlight`. The most important ones:

| Variable | Purpose |
|---|---|
| `HOSTLIGHT_SECRET_KEY` | Encrypts notification channel settings. Generated by the installer; back it up. |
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
sudo hostlight backup                                   # PostgreSQL, ClickHouse and server.env, while running
sudo hostlight restore /var/backups/hostlight/<backup>  # same or new machine
```

A backup includes `server.env`, which holds the database passwords and the
channel encryption key: store backups like credentials. See
[backup and restore](docs/deployment/backup-restore.md).

## Troubleshooting

The most common problems (build behind a corporate proxy, ClickHouse open-file
limit, hosts stuck in Pending, missing logs, notifications not arriving) and
their fixes are in [troubleshooting](docs/troubleshooting.md). Start with
`sudo hostlight status`, `sudo hostlight logs server` and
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
and Playwright in Chromium, Firefox and WebKit, the server installer's whole
lifecycle on a clean VM (install, add a host, upgrade, rollback, uninstall,
reinstall), package installs on five distributions, backup and restore,
vulnerability scans and a secret scan. See the
[development guide](docs/development/README.md) and
[CONTRIBUTING.md](CONTRIBUTING.md).

## Roadmap

**Available in v0.1.0:**

* the Linux agent and host metrics
* logs with search and live tail
* alerting by email, Slack, Microsoft Teams and webhooks
* accounts with admin and viewer roles, API keys for OpenTelemetry senders, and an audit log
* one-command install, upgrade and uninstall
* backup and restore

See the [known limitations](docs/release/v0.1-known-limitations.md).

**Planned** (none of this exists yet; order and scope may change):

* **Performance benchmarks:** published, measured figures on a 2 vCPU / 4 GB
  VM. The benchmark suite is in [`bench/`](bench/README.md); no figures are
  claimed until it has run.
* **Distributed tracing:** trace ingestion over OTLP, trace search and views,
  and service maps.
* **Access control:** OIDC single sign-on and more granular roles and
  permissions.
* **Ingestion limits:** rate limits and usage quotas per key and per source.
* **More platforms:** Windows and macOS agents, and tested arm64 and
  non-Ubuntu servers.
* **Supply chain:** signed release artifacts and a software bill of materials
  (SBOM). v0.1.0 ships SHA-256 checksums only.

## License and project

Hostlight is licensed under the [Apache License 2.0](LICENSE).
Contributions are welcome under the [Developer Certificate of Origin](CONTRIBUTING.md#developer-certificate-of-origin);
please read the [Code of Conduct](CODE_OF_CONDUCT.md). Changes are listed in the
[CHANGELOG](CHANGELOG.md).
