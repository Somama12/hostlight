# Deployment

> Start with the [install guide](install.md) and [backup and restore](backup-restore.md).
> To send data from OpenTelemetry SDKs or Collectors, see [OpenTelemetry](opentelemetry.md).
> This page is the configuration reference. There is no released image yet
> (v0.1 is being prepared); the server is built from source.

## Server stack (Docker Compose)

```bash
./scripts/dev-env.sh                                            # random database passwords in deploy/compose/.env
docker compose -f deploy/compose/compose.yaml up -d --build --wait
docker compose -f deploy/compose/compose.yaml exec server /app/hostlight-server enrollment-token create --ttl 24h --max-uses 10
```

Open <http://127.0.0.1:8080> for the dashboard. The server listens on 8080 (web UI, API and OTLP/HTTP), 4318 (OTLP/HTTP) and 4317
(OTLP/gRPC), bound to 127.0.0.1 unless `HOSTLIGHT_BIND` is set. Put a TLS
reverse proxy in front of it before agents on other machines connect; the agent
refuses plain `http://` unless `insecure: true` is set.

Health: `GET /healthz` (process up), `GET /readyz` (PostgreSQL and ClickHouse reachable).

## Alert notifications

Alert rules run inside the server; a default set for hosts is created on first
start. Add channels under **Alerting > Channels** (admins). Settings in
`deploy/compose/.env`:

| Variable | Purpose |
|---|---|
| `HOSTLIGHT_SECRET_KEY` | Encrypts channel settings (webhook URLs) in PostgreSQL. `scripts/dev-env.sh` generates it for new installs; add one to older `.env` files. Back it up with the database. |
| `HOSTLIGHT_PUBLIC_URL` | Dashboard URL used for links in notifications, e.g. `https://hostlight.example.com`. |
| `SMTP_HOST`, `SMTP_PORT` (587), `SMTP_USER`, `SMTP_PASSWORD`, `SMTP_FROM`, `SMTP_SECURITY` (`auto`, `starttls`, `tls`, `none`) | Email notifications. `SMTP_HOST` and `SMTP_FROM` are required for email channels. |
| `HOSTLIGHT_ALERT_INTERVAL` | Seconds between evaluations (default 30). |
| `HOSTLIGHT_ALLOWED_PRIVATE_TARGETS` | Internal addresses Slack, Teams and webhook channels may post to: CIDR ranges, addresses or host names, comma-separated. Empty (default): public addresses only. |
| `HOSTLIGHT_AUDIT_RETENTION_DAYS` | Days to keep audit log entries (default 365; 0 keeps them forever). |
| `HOSTLIGHT_TRUSTED_PROXIES` | Reverse proxies whose `X-Forwarded-For` is trusted (addresses or CIDR ranges). |

Slack: create an incoming webhook for a channel and paste its URL. Microsoft
Teams: add the Workflows template "Post to a channel when a webhook request is
received" and paste its URL (Hostlight sends an Adaptive Card). Use **Test** on
the Channels page to check a channel.

## Agent (Linux)

Use the packages and `install-agent.sh` ([install guide](install.md)). Manual
install from a self-built binary
(`cd src/agent && CGO_ENABLED=0 go build -trimpath -ldflags "-s -w" -o hostlight-agent ./cmd/hostlight-agent`):

```bash
sudo install -m 0755 hostlight-agent /usr/bin/hostlight-agent
sudo useradd --system --no-create-home --shell /usr/sbin/nologin hostlight
sudo install -d -m 0755 /etc/hostlight
sudo install -m 0644 deploy/packaging/agent/agent.example.yaml /etc/hostlight/agent.yaml   # edit server_url
echo 'hlet_...' | sudo install -m 0600 -o hostlight /dev/stdin /etc/hostlight/enrollment-token
sudo install -m 0644 deploy/packaging/agent/hostlight-agent.service /etc/systemd/system/
sudo systemctl daemon-reload && sudo systemctl enable --now hostlight-agent
```

Check it: `journalctl -u hostlight-agent`, and on the server
`docker compose -f deploy/compose/compose.yaml exec server /app/hostlight-server agents list`.
