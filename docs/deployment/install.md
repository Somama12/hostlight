# Installing Hostlight

Hostlight has two parts:

* The **server** runs on one Linux machine. It is the web UI, API and OTLP
  ingestion, with ClickHouse and PostgreSQL, run as a Docker Compose stack
  under systemd.
* The **agent** runs on every Linux host you want to watch.

The installers download versioned files from the
[GitHub release](https://github.com/Somama12/hostlight/releases) and check them
against its `SHA256SUMS` before installing anything. Release files have
SHA-256 checksums but are **not signed** yet (planned).

## Requirements

| | Minimum | Notes |
|---|---|---|
| Server machine | 2 vCPU, 4 GB RAM, 20 GB disk | Linux with systemd, amd64 or arm64. The installer stops below 2 GB RAM or 5 GB free disk, and warns below 4 GB or 20 GB. |
| Docker | Engine 24+ with the Compose plugin | Installed for you when missing on Ubuntu, Debian, Fedora, RHEL, Rocky and Alma, unless you pass `--no-install-docker`. |
| Ports on the server | 8080, 4317 and 4318 free | They listen on `127.0.0.1` by default (see `--bind`). |
| Agent hosts | Linux with systemd, amd64 or arm64 | `.deb` for Debian and Ubuntu, `.rpm` for RHEL, Rocky, Alma, Fedora and SUSE, and a tarball for the rest. |
| Network | The server reaches `github.com` and `ghcr.io`; agents reach the server over HTTPS | Put a TLS reverse proxy in front of the server (step 3). |

### What is tested

Tested means a script checked it on a clean machine in CI. Everything else in
the table above is expected to work but has not been tested.

| | Tested | Not tested |
|---|---|---|
| Server installer | Ubuntu 22.04 and 24.04, amd64, GitHub-hosted VMs. Covers a fresh install, installing Docker, the first admin, adding a host, logs, a server outage, Docker and service restarts, a refused second install, backup, upgrade, rollback, uninstall and reinstall (`scripts/test-release-install.sh`). | Debian, RHEL family and Fedora servers. arm64 servers: the image is built for arm64 and starts under emulation in CI, but has not run on arm64 hardware. A real reboot: CI restarts Docker and the service instead. |
| Agent | Package installs on Ubuntu 22.04 and 24.04, Debian 12, Rocky Linux 9 and Arch Linux containers. Under systemd on Ubuntu 22.04 and 24.04 VMs. | arm64 hardware (the binary runs under emulation in CI). SUSE, Fedora and Alma. |

## 1. Install the server

On the server machine:

```bash
curl -fsSL https://raw.githubusercontent.com/Somama12/hostlight/v0.1.0/scripts/install-server.sh | sudo bash
```

The URL names a release tag, so the script and the files it downloads always
belong together. To read the script before running it:

```bash
curl -fsSLO https://raw.githubusercontent.com/Somama12/hostlight/v0.1.0/scripts/install-server.sh
less install-server.sh
sudo bash install-server.sh
```

The installer shows each step as it goes. It:

1. Checks that the machine runs Linux with systemd on amd64 or arm64, and has
   enough memory and disk, and that the ports are free. It explains anything
   it cannot work with.
2. Installs Docker Engine and the Compose plugin if they are missing, using
   Docker's own packages, and enables Docker at boot.
3. Downloads `hostlight-server_0.1.0.tar.gz` and checks it against the
   release's `SHA256SUMS`. A corrupt or altered file stops the installation
   before anything is changed.
4. Unpacks the files to `/opt/hostlight`. Writes `/etc/hostlight/server.env`
   with random database passwords and an encryption key (mode 0600; it never
   prints them). Installs the `hostlight` command and the `hostlight` systemd
   service, which starts the stack at boot.
5. Downloads the container images and starts the server, ClickHouse and
   PostgreSQL. The server image is pinned by digest. It waits until all three
   are healthy.
6. Prints the dashboard address, the one-time setup code and the next steps.

Data lives in the Docker volumes `hostlight_clickhouse-data` and
`hostlight_postgres-data`.

| Option | Meaning |
|---|---|
| `--bind ADDR` | Address the ports listen on. The default `127.0.0.1` allows only this machine (use a reverse proxy or an SSH tunnel). `0.0.0.0` listens on every interface: use it only behind a firewall or for a trial on a trusted network. |
| `--no-install-docker` | Stop instead of installing Docker when it is missing. |
| `--version V` | Install another release. Prefer the script from that release's tag. |
| `--artifact-dir DIR` | Install from a downloaded `hostlight-server_<v>.tar.gz` and `SHA256SUMS`, for machines without access to GitHub. |
| `--image-archive FILE` | Load the server image from a `docker save` file instead of pulling it from `ghcr.io`. |

The installer never overwrites an existing installation. If Hostlight is
already installed, it stops and points you to `hostlight upgrade`. If it finds
the settings and data of an uninstalled installation, it reuses them (see
[Uninstalling](#uninstalling)).

## 2. Create the administrator

Open the dashboard and enter the setup code the installer printed. Then choose
a user name and a password of at least 12 characters. The server only listens
on `127.0.0.1`, so from your computer forward the port first:

```bash
ssh -L 8080:127.0.0.1:8080 you@your-server     # then open http://127.0.0.1:8080
```

Lost the code? `sudo hostlight setup-code` shows it again. It changes when the
server restarts, and stops working once an administrator exists. Until then the
code is the only guard, so create the administrator before you make the server
reachable from other machines.

## 3. Put HTTPS in front of the server

The stack binds every port to `127.0.0.1`. Agents on other machines need HTTPS.
Any reverse proxy works; with [Caddy](https://caddyserver.com/), which gets a
certificate automatically:

```text
hostlight.example.com {
    reverse_proxy 127.0.0.1:8080
}
```

Then set these in `/etc/hostlight/server.env` and apply them with
`sudo systemctl restart hostlight` (from a source install: `deploy/compose/.env`
and `docker compose -f deploy/compose/compose.yaml up -d`):

| Variable | Value |
|---|---|
| `HOSTLIGHT_SECURE_COOKIE` | `true`, so the session cookie is only sent over HTTPS |
| `HOSTLIGHT_PUBLIC_URL` | `https://hostlight.example.com`, used for links in notifications |
| `HOSTLIGHT_TRUSTED_PROXIES` | The address the server sees for the proxy, so sign-in rate limits and the audit log see real client addresses. With Docker's published ports this is the bridge gateway; `172.16.0.0/12` covers a proxy on the host or in a container |

The proxy only needs to forward HTTP to port 8080: the web UI, the API and
OTLP/HTTP ingestion all use it. Forward port 4317 (gRPC) only if
OpenTelemetry SDKs or Collectors send over gRPC. All settings:
[configuration reference](configuration.md).

## 4. Add hosts

In the dashboard, open **Hosts > Add host** (admins only). Check the server URL
agents will use, choose how long the token stays valid and how many hosts may
use it, and copy the command. It looks like this:

```bash
curl -fsSL https://raw.githubusercontent.com/Somama12/hostlight/v0.1.0/scripts/install-agent.sh | \
  sudo sh -s -- --server https://hostlight.example.com --token hlet_...
```

Run it on the host. The script:

1. Checks that the server answers. It uses the same TLS verification as the
   agent, so a certificate problem shows up before anything is installed.
2. Downloads the `.deb`, `.rpm` or tarball for the host's distribution and CPU,
   and checks it against `SHA256SUMS`.
3. Installs the agent, writes `/etc/hostlight/agent.yaml`, and starts the
   `hostlight-agent` service as the unprivileged `hostlight` user.
4. Waits until the agent has enrolled. Then it deletes the token file: the
   agent now has its own key.

The host shows up on the **Hosts** page within a minute.

If the server rejects the token (mistyped, expired, used up or revoked), the
script says so, stops the agent and deletes the token file. Create a new token
and run the command again. The token is never printed or logged. It does
appear on the command line and in your shell history, so give it a short
lifetime and a small number of uses.

Command-line alternative to the dashboard: `sudo hostlight enroll-token --ttl 1h --max-uses 1`.

Options: `--version` (default: the release the script came from),
`--package-dir DIR` (install from downloaded packages), `--no-start` (install
and configure only), `--insecure` (allow an `http://` server URL, for trials
only) and `--skip-server-check`.

### Check and manage the agent

```bash
systemctl status hostlight-agent
journalctl -u hostlight-agent -f
sudo hostlight-agent collect -config /etc/hostlight/agent.yaml   # print what it measures, without sending
```

Upgrade the agent by running the install command from the newer release. You
don't need a token: the configuration and the host's identity are kept.

Remove it: `sudo apt-get remove hostlight-agent` (or `sudo dnf remove hostlight-agent`).
This keeps the `hostlight` system user, `/etc/hostlight/agent.yaml` and
`/var/lib/hostlight`, so a reinstall keeps the host's identity. To remove
everything, delete them too (`sudo apt-get purge hostlight-agent` removes the
configuration on Debian and Ubuntu). Revoke the agent on the server as well:
`sudo hostlight compose exec server /app/hostlight-server agents revoke <agent-id>`.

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
Email needs `SMTP_HOST` and `SMTP_FROM` in `/etc/hostlight/server.env`. Slack, Teams
and webhook channels may only post to public internet addresses unless you
allow internal ones with `HOSTLIGHT_ALLOWED_PRIVATE_TARGETS`. See the
[alerting guide](../guides/alerting.md).

## Managing the server

The `hostlight` command manages an installed server. See the
[command reference](../reference/cli.md#the-hostlight-command) for every
command.

```bash
sudo hostlight status            # service, containers and readiness
sudo hostlight logs server -f    # server log
sudo hostlight backup            # to /var/backups/hostlight/
sudo hostlight version           # installed and running versions
```

Settings are in `/etc/hostlight/server.env` (see the
[configuration reference](configuration.md)). After a change, run
`sudo systemctl restart hostlight`.

## Upgrading

```bash
sudo hostlight upgrade --check   # what is installed, what is available
sudo hostlight upgrade
```

`hostlight upgrade` finds the newest published release on GitHub, or the one
you name with `--version`. It:

1. Downloads the release's server bundle and checks it against `SHA256SUMS`.
2. Backs up all data and settings to
   `/var/backups/hostlight/pre-upgrade-<from>-to-<to>-<time>`. Skip this with
   `--no-backup`.
3. Downloads the new images while the old version keeps running.
4. Switches to the new version and restarts. The server migrates its databases
   on start.
5. Waits until the new version is ready.

Your settings and data are kept. Only one older release stays on disk, for
rollback. It never upgrades by itself, and it refuses to go to an older version,
because database migrations only go forward.

If the new version does not become ready, the command shows the server log and
the way back:

```bash
sudo hostlight rollback                                       # previous release's files
sudo hostlight restore /var/backups/hostlight/pre-upgrade-... # only if the old version then fails on the migrated database
```

## Uninstalling

```bash
sudo hostlight uninstall          # keeps your data
sudo hostlight uninstall --purge  # deletes everything
```

`hostlight uninstall` asks for confirmation. Then it stops and removes the
service, the containers, `/opt/hostlight` and the `hostlight` command. It
**keeps** the data volumes and `/etc/hostlight/server.env`. Run the install
command again and Hostlight comes back with the same accounts, hosts and
history. Agents reconnect by themselves.

`--purge` also deletes the data volumes and `server.env`, after you type
`delete all data`. It cannot be undone, so back up first if you might want the
data. Backups in `/var/backups/hostlight` and Docker itself stay installed.

## Install from source

To run a development version, or to build everything yourself:

### Server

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

### Administrator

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

Enrollment tokens:
`docker compose -f deploy/compose/compose.yaml exec server /app/hostlight-server enrollment-token create --ttl 24h --max-uses 10`.
Upgrade a source install with `scripts/backup.sh`, then `git pull`, then
`docker compose -f deploy/compose/compose.yaml up -d --build --wait`.

### Agent packages

On any Linux machine with Go 1.26+ (and `rpm` for `.rpm` packages):

```bash
scripts/package-agent.sh 0.1.0 amd64        # or arm64, or both (the default)
sudo sh scripts/install-agent.sh --package-dir ./dist --server https://hostlight.example.com --token hlet_...
```

### Agent without packages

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

## Backups

See [backup and restore](backup-restore.md).

## Something not working?

See [troubleshooting](../troubleshooting.md).
