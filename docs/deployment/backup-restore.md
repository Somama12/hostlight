# Backup and restore

On a server installed with `install-server.sh`, use `sudo hostlight backup` and
`sudo hostlight restore`. They run `scripts/backup.sh` and `scripts/restore.sh`
from the installed release with the installed files. From a source checkout, run
the scripts directly. Both work on a running Compose stack.
CI runs `scripts/test-backup-restore.sh` on every pull request: it fills a stack
with an administrator, an encrypted webhook channel, three hosts, metrics and
logs, backs it up, deletes every volume, restores into an empty stack and checks
that sign-in, the channel, the hosts, the agent keys and the exact row counts
came back.

## What a backup contains

| File | Contents |
|---|---|
| `postgres.dump` | Users, sessions, agents and keys, alert rules, channels, history (`pg_dump -Fc`) |
| `clickhouse/` | Metrics and logs (`BACKUP DATABASE hostlight`) |
| `env` | `/etc/hostlight/server.env` (source install: `deploy/compose/.env`): database passwords and `HOSTLIGHT_SECRET_KEY` (mode 0600) |
| `manifest.json` | Time, row counts, server image |

The `env` file is a secret: anyone with it and the dump can read your
notification channel URLs. Store backups like credentials (encrypted, off the
machine).

## Back up

```bash
sudo hostlight backup                   # installed server: /var/backups/hostlight/hostlight-<version>-<UTC time>/
sudo hostlight backup /mnt/backup/hostlight-$(date +%F)
scripts/backup.sh                       # source install: ./backups/hostlight-<UTC time>/ (git-ignored)
scripts/backup.sh /mnt/backup/hostlight-$(date +%F)
```

Prefer a destination outside the repository. If you start the stack with extra
Compose files, pass them the same way to both scripts:
`COMPOSE_EXTRA="-f deploy/compose/my-override.yaml" scripts/backup.sh`.

The server keeps running. PostgreSQL and ClickHouse are dumped one after the
other, so a few seconds of telemetry that arrive in between can be in one and
not the other; agents keep their own data until it is acknowledged, so nothing
is lost on the agents' side. Size: about the compressed size of the ClickHouse
data (see `system.parts`), plus a few MB for PostgreSQL.

Schedule it with cron, for example daily at 03:00, keeping 7 days:

```cron
0 3 * * * /usr/local/bin/hostlight backup /var/backups/hostlight/daily-$(date +\%F) && find /var/backups/hostlight -mindepth 1 -maxdepth 1 -name 'daily-*' -mtime +7 -exec rm -rf {} +
```

## Restore

On the same machine:

```bash
sudo hostlight restore /var/backups/hostlight/hostlight-0.1.0-20261206T030000Z
```

On a new machine, put the backup's settings in place first, so the installer
reuses the same passwords and key, then install and restore:

```bash
sudo install -d -m 0755 /etc/hostlight
sudo install -m 0600 /path/to/backup/env /etc/hostlight/server.env
curl -fsSL https://raw.githubusercontent.com/Somama12/hostlight/v0.1.0/scripts/install-server.sh | sudo bash
sudo hostlight restore /path/to/backup --yes
```

From a source checkout:

```bash
scripts/restore.sh ./backups/hostlight-20261206T030000Z
# on a new machine:
git clone https://github.com/Somama12/hostlight.git && cd hostlight
cp /path/to/backup/env deploy/compose/.env          # same key and passwords
docker compose -f deploy/compose/compose.yaml up -d --build --wait
scripts/restore.sh /path/to/backup
```

`restore.sh` asks for confirmation (or pass `--yes`), stops the server,
replaces both databases, and starts the server again. It refuses to run when
`HOSTLIGHT_SECRET_KEY` differs from the backup's, because saved channels would
not decrypt; `--yes` overrides that. Agents keep working with their existing
keys. Metrics and logs sent while the server was stopped are delivered when it
is back, because agents retry.
