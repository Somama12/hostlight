# Installing Hostlight

This guide installs the server with Docker Compose on one Linux machine and the
agent on the hosts you want to watch. CI follows these exact steps on a clean
Ubuntu 24.04 VM in every pull request (`scripts/test-install.sh`), and installs
the agent package on Ubuntu 22.04 and 24.04, Debian 12, Rocky Linux 9 and Arch
Linux containers (`scripts/test-install-distros.sh`).

> Until v0.1.0 is published, the server image is built from source (step 1
> takes a few minutes) and agent packages come from `scripts/package-agent.sh`.

## Requirements

| | Minimum | Notes |
|---|---|---|
| Server machine | 2 vCPU, 4 GB RAM, 20 GB disk | Linux with Docker Engine 24+ and Compose v2. |
| Agent hosts | Linux with systemd, amd64 or arm64 | Debian/Ubuntu (`.deb`), RHEL/Rocky/Alma/Fedora (`.rpm`), others (tarball). |
| Network | Agents reach the server over HTTPS | Put a TLS reverse proxy in front of the server (see below). |

## 1. Start the server

```bash
git clone https://github.com/Somama12/hostlight.git && cd hostlight
./scripts/dev-env.sh            # deploy/compose/.env: random database passwords and HOSTLIGHT_SECRET_KEY
docker compose -f deploy/compose/compose.yaml up -d --build --wait
```

Back up `deploy/compose/.env` now and keep it secret: `HOSTLIGHT_SECRET_KEY`
in it decrypts saved notification channels.

## 2. Create the administrator

```bash
docker compose -f deploy/compose/compose.yaml logs server | grep "setup code"
```

Open <http://127.0.0.1:8080>, enter the code and choose a user name and a
password of at least 12 characters. Do this before the server is reachable
from other machines: until an administrator exists, the setup code is the only
guard.

## 3. Put HTTPS in front of the server

The stack binds to `127.0.0.1`. Agents on other machines need HTTPS. Any
reverse proxy works; with Caddy, for example:

```text
hostlight.example.com {
    reverse_proxy 127.0.0.1:8080
}
```

Then set in `deploy/compose/.env` and restart the server
(`docker compose -f deploy/compose/compose.yaml up -d`):

| Variable | Value |
|---|---|
| `HOSTLIGHT_SECURE_COOKIE` | `true` (session cookie only over HTTPS) |
| `HOSTLIGHT_PUBLIC_URL` | `https://hostlight.example.com` (links in notifications) |
| `HOSTLIGHT_TRUSTED_PROXIES` | the address the server sees for the proxy, so sign-in rate limits see real client addresses. With Docker's published ports this is the bridge gateway, so `172.16.0.0/12` covers a proxy on the host or in a container |

## 4. Install the agent on a host

On the server, create an enrollment token (shown once):

```bash
docker compose -f deploy/compose/compose.yaml exec server \
  /app/hostlight-server enrollment-token create --ttl 24h --max-uses 10
```

On each host:

```bash
curl -fsSLO https://github.com/Somama12/hostlight/releases/download/v0.1.0/install-agent.sh
sudo sh install-agent.sh --server https://hostlight.example.com --token hlet_...
```

The script downloads the package for the distribution and CPU, checks it
against `SHA256SUMS`, writes `/etc/hostlight/agent.yaml`, enrolls, starts
`hostlight-agent` under systemd and deletes the token file. The host appears on
the **Hosts** page within a minute. From local files instead of a download:
`--package-dir DIR`. Logs are off until you list files or enable journald in
`/etc/hostlight/agent.yaml` (see the comments there), then
`sudo systemctl restart hostlight-agent`.

Check an agent: `systemctl status hostlight-agent`, `journalctl -u hostlight-agent`.
Remove it: `sudo apt-get remove hostlight-agent` or `sudo dnf remove hostlight-agent`.

## 5. Alert notifications

Admins add channels under **Alerting > Channels**. Email needs `SMTP_HOST` and
`SMTP_FROM` in `deploy/compose/.env` (see [README](README.md)). Slack, Teams and
webhook channels may only post to public internet addresses. To post to a chat
server on your own network, allow it explicitly:

```bash
HOSTLIGHT_ALLOWED_PRIVATE_TARGETS=chat.internal.example.com,10.20.0.0/16
```

## Upgrading

```bash
scripts/backup.sh                                   # always back up first
git pull && docker compose -f deploy/compose/compose.yaml up -d --build --wait
```

The server migrates its databases on start. Agents: run `install-agent.sh`
again with the new `--version`; the configuration is kept.

## Backups

See [backup and restore](backup-restore.md).
