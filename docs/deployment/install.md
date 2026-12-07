# Installing Hostlight

This guide installs the server with Docker Compose on one Linux machine, and the
agent on every Linux host you want to watch. CI runs these steps on a clean
Ubuntu 24.04 VM in every pull request (`scripts/test-install.sh`) and installs
the agent package on Ubuntu 22.04 and 24.04, Debian 12, Rocky Linux 9 and Arch
Linux containers (`scripts/test-install-distros.sh`).

> **No release has been published yet.** Until v0.1.0 is out, you build the
> server image and the agent packages from this repository, as shown below.
> Commands that download from a GitHub release will start working with v0.1.0.

## Requirements

| | Minimum | Notes |
|---|---|---|
| Server machine | 2 vCPU, 4 GB RAM, 20 GB disk, Linux | Docker Engine 24+ with Compose v2 (`docker compose version`). |
| Build tools (until v0.1.0) | Go 1.26+ to build the agent | Go 1.21+ downloads the 1.26 toolchain by itself when it has internet access. `dpkg-deb` for `.deb` packages, `rpmbuild` for `.rpm` (Ubuntu: `sudo apt-get install rpm`). |
| Agent hosts | Linux with systemd, amd64 or arm64 | Debian/Ubuntu (`.deb`), RHEL/Rocky/Alma/Fedora (`.rpm`), others (tarball). arm64 packages are built but untested on hardware. |
| Network | Agents reach the server over HTTPS | Put a TLS reverse proxy in front of the server (step 3). |

## 1. Start the server

```bash
git clone https://github.com/Somama12/hostlight.git && cd hostlight
./scripts/dev-env.sh            # writes deploy/compose/.env: random database passwords and HOSTLIGHT_SECRET_KEY
docker compose -f deploy/compose/compose.yaml up -d --build --wait
```

The first build takes a few minutes (it compiles the server and the web UI).
`--wait` returns when the server, ClickHouse and PostgreSQL are healthy. Check:

```bash
docker compose -f deploy/compose/compose.yaml ps        # three services, all "healthy"
curl -fsS http://127.0.0.1:8080/readyz && echo ready     # PostgreSQL and ClickHouse reachable
```

Back up `deploy/compose/.env` now and keep it secret: `HOSTLIGHT_SECRET_KEY` in
it decrypts saved notification channels, and you need the same file to restore
a backup.

## 2. Create the administrator

On first start the server prints a one-time setup code (format `XXXX-XXXX-XXXX`):

```bash
docker compose -f deploy/compose/compose.yaml logs server | grep "setup code"
```

Open <http://127.0.0.1:8080>, enter the code, and choose a user name and a
password of at least 12 characters. The code changes every time the server
restarts and stops working once an administrator exists.

Do this before the server is reachable from other machines: until an
administrator exists, the setup code is the only guard.

Working on a remote machine? Forward the port first:
`ssh -L 8080:127.0.0.1:8080 you@server`, then open <http://127.0.0.1:8080> locally.

## 3. Put HTTPS in front of the server

The stack binds every port to `127.0.0.1`. Agents on other machines need HTTPS.
Any reverse proxy works; with [Caddy](https://caddyserver.com/), which gets a
certificate automatically:

```text
hostlight.example.com {
    reverse_proxy 127.0.0.1:8080
}
```

Then set these in `deploy/compose/.env` and apply them with
`docker compose -f deploy/compose/compose.yaml up -d`:

| Variable | Value |
|---|---|
| `HOSTLIGHT_SECURE_COOKIE` | `true`, so the session cookie is only sent over HTTPS |
| `HOSTLIGHT_PUBLIC_URL` | `https://hostlight.example.com`, used for links in notifications |
| `HOSTLIGHT_TRUSTED_PROXIES` | The address the server sees for the proxy, so sign-in rate limits and the audit log see real client addresses. With Docker's published ports this is the bridge gateway; `172.16.0.0/12` covers a proxy on the host or in a container |

The proxy only needs to forward HTTP to port 8080: the web UI, the API and
OTLP/HTTP ingestion all use it. Forward port 4317 (gRPC) only if
OpenTelemetry SDKs or Collectors send over gRPC. All settings:
[configuration reference](configuration.md).

## 4. Install the agent

### Create an enrollment token

On the server:

```bash
docker compose -f deploy/compose/compose.yaml exec server \
  /app/hostlight-server enrollment-token create --ttl 24h --max-uses 10
```

The token (`hlet_...`) is printed on its own line on standard output and shown
only once; the note about its expiry goes to standard error, so
`TOKEN=$(docker compose ... enrollment-token create)` captures just the token.
One token can enroll up to `--max-uses` hosts before it expires. Each host gets
its own key during enrollment; the token is not needed afterwards.

### Build the packages (until v0.1.0 is released)

On any Linux machine with Go, in the repository:

```bash
sudo apt-get install -y rpm                 # only if you need the .rpm (Debian/Ubuntu build machine)
scripts/package-agent.sh 0.1.0 amd64        # or: arm64, or both (the default)
ls dist/
# hostlight-agent_0.1.0_amd64.deb  hostlight-agent-0.1.0-1.x86_64.rpm
# hostlight-agent_0.1.0_linux_amd64.tar.gz  SHA256SUMS
```

Copy `dist/` and `scripts/install-agent.sh` to each host
(`scp -r dist scripts/install-agent.sh you@host:`).

### Install on each host

```bash
sudo sh install-agent.sh --package-dir ./dist \
  --server https://hostlight.example.com --token hlet_...
```

The script picks the package for the distribution and CPU, checks it against
`SHA256SUMS`, writes `/etc/hostlight/agent.yaml`, enrolls, starts
`hostlight-agent` under systemd and deletes the token file. The host appears on
the **Hosts** page within a minute.

Options: `--version` (default `0.1.0`; must match the packages you built),
`--no-start` (install and configure only), `--insecure` (allow an `http://`
server URL, for local tests only). After v0.1.0 is released, the same script
downloads the packages itself when you leave out `--package-dir`.

### Check and manage the agent

```bash
systemctl status hostlight-agent
journalctl -u hostlight-agent -f
sudo hostlight-agent collect -config /etc/hostlight/agent.yaml   # print what it measures, without sending
```

On the server: `docker compose -f deploy/compose/compose.yaml exec server /app/hostlight-server agents list`.

Remove it: `sudo apt-get remove hostlight-agent` (or `sudo dnf remove hostlight-agent`).
The `hostlight` system user, `/etc/hostlight/agent.yaml` and `/var/lib/hostlight`
are kept so a reinstall keeps its identity; delete them to remove everything
(`sudo apt-get purge hostlight-agent` also removes the configuration on Debian
and Ubuntu).

### Without packages

Build the binary and run it under systemd yourself:

```bash
cd src/agent && CGO_ENABLED=0 go build -trimpath -ldflags "-s -w" -o hostlight-agent ./cmd/hostlight-agent && cd ../..
sudo install -m 0755 src/agent/hostlight-agent /usr/bin/hostlight-agent
sudo useradd --system --no-create-home --shell /usr/sbin/nologin hostlight
sudo install -d -m 0755 /etc/hostlight
sudo install -m 0644 deploy/packaging/agent/agent.example.yaml /etc/hostlight/agent.yaml   # then edit server_url
echo 'hlet_...' | sudo install -m 0640 -g hostlight /dev/stdin /etc/hostlight/enrollment-token
sudo install -m 0644 deploy/packaging/agent/hostlight-agent.service /etc/systemd/system/
sudo systemctl daemon-reload && sudo systemctl enable --now hostlight-agent
```

### Quick try on the server machine

To see data without installing anything, run the agent in a terminal on the
server machine itself (plain HTTP is fine on `127.0.0.1`):

```bash
HOSTLIGHT_SERVER_URL=http://127.0.0.1:8080 HOSTLIGHT_INSECURE=true \
HOSTLIGHT_ENROLLMENT_TOKEN=hlet_... HOSTLIGHT_STATE_DIR=/tmp/hostlight-agent \
./src/agent/hostlight-agent run
```

## 5. Collect logs

Log collection is off until you tell the agent what to read. In
`/etc/hostlight/agent.yaml`:

```yaml
logs:
  files:
    - paths: ["/var/log/nginx/*.log"]
      service: nginx
  journald:
    enabled: true
    units: ["nginx.service", "ssh.service"]   # empty: the whole journal
```

Then `sudo systemctl restart hostlight-agent`. Without a file, set
`HOSTLIGHT_LOG_FILES=/var/log/app/*.log` and `HOSTLIGHT_JOURNALD=true`.
Details, the search language and live tail: [logs guide](../guides/logs.md).

## 6. Set up notifications

Five host alert rules exist from the start. To be notified, an admin adds a
channel under **Alerts > Channels**: email, Slack, Microsoft Teams or a webhook.
Email needs `SMTP_HOST` and `SMTP_FROM` in `deploy/compose/.env`. Slack, Teams
and webhook channels may only post to public internet addresses unless you
allow internal ones with `HOSTLIGHT_ALLOWED_PRIVATE_TARGETS`. See the
[alerting guide](../guides/alerting.md).

## Upgrading

```bash
scripts/backup.sh                                   # always back up first
git pull && docker compose -f deploy/compose/compose.yaml up -d --build --wait
```

The server migrates its databases on start. Agents: build the new packages and
run `install-agent.sh` again with the new `--version`; the configuration and
the agent's identity are kept.

## Backups

See [backup and restore](backup-restore.md).

## Something not working?

See [troubleshooting](../troubleshooting.md).
