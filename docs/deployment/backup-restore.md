# Backup and restore

`scripts/backup.sh` and `scripts/restore.sh` work on a running Compose stack.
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
| `env` | `deploy/compose/.env`: database passwords and `HOSTLIGHT_SECRET_KEY` (mode 0600) |
| `manifest.json` | Time, row counts, server image |

The `env` file is a secret: anyone with it and the dump can read your
notification channel URLs. Store backups like credentials (encrypted, off the
machine).

## Back up

```bash
scripts/backup.sh                       # ./backups/hostlight-<UTC time>/ (git-ignored)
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
0 3 * * * cd /opt/hostlight && scripts/backup.sh /var/backups/hostlight/$(date +\%F) && find /var/backups/hostlight -mindepth 1 -maxdepth 1 -mtime +7 -exec rm -rf {} +
```

## Restore

On the same machine:

```bash
scripts/restore.sh ./backups/hostlight-20261206T030000Z
```

On a new machine:

```bash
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
