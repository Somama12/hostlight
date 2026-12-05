# Deployment

> Pre-alpha. This works end to end for host metrics, but there is no UI yet and
> no released images. Do not run it in production.

## Server stack (Docker Compose)

```bash
./scripts/dev-env.sh                                            # random database passwords in deploy/compose/.env
docker compose -f deploy/compose/compose.yaml up -d --build --wait
docker compose -f deploy/compose/compose.yaml exec server /app/hostlight-server enrollment-token create --ttl 24h --max-uses 10
```

The server listens on 8080 (API and OTLP/HTTP), 4318 (OTLP/HTTP) and 4317
(OTLP/gRPC), bound to 127.0.0.1 unless `HOSTLIGHT_BIND` is set. Put a TLS
reverse proxy in front of it before agents on other machines connect; the agent
refuses plain `http://` unless `insecure: true` is set.

Health: `GET /healthz` (process up), `GET /readyz` (PostgreSQL and ClickHouse reachable).

## Agent (Linux)

Build: `cd src/agent && CGO_ENABLED=0 go build -trimpath -ldflags "-s -w" -o hostlight-agent ./cmd/hostlight-agent`.
Packages and an install script are planned (M5). Manual install:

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
