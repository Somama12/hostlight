# Command line reference

Hostlight has two command-line tools:

* **`hostlight`** manages a server installed with `install-server.sh`: status,
  upgrades, backups and uninstalling.
* **`hostlight-server`** is the server binary. It runs inside the server
  container and manages tokens, agents, API keys and users.

## The hostlight command

Installed as `/usr/local/bin/hostlight`. Commands that change something need
`sudo`.

| Command | What it does |
|---|---|
| `hostlight status` | Shows the service state, whether it starts at boot, the containers, and whether the server is ready. Exits 1 when it is not ready. |
| `hostlight version` | Shows the installed release and the version the running server reports. |
| `hostlight setup-code` | Shows the one-time setup code for the first administrator, while no administrator exists. |
| `hostlight enroll-token [--ttl 24h] [--max-uses N] [--description TEXT]` | Creates an enrollment token for `install-agent.sh`. The dashboard does the same under **Hosts > Add host**. |
| `hostlight logs [server\|clickhouse\|postgres] [-f] [--tail N]` | Shows container logs. |
| `hostlight backup [DIR]` | Backs up PostgreSQL, ClickHouse and `server.env` to DIR (default `/var/backups/hostlight/hostlight-<version>-<time>`). See [backup and restore](../deployment/backup-restore.md). |
| `hostlight restore DIR [--yes]` | Replaces all data with a backup. Asks first unless `--yes`. |
| `hostlight upgrade [--version V] [--check] [--yes] [--no-backup] [--artifact-dir DIR]` | Upgrades to the newest release or to V: verifies the download, backs up, switches and restarts. `--check` only reports. Refuses downgrades. See [upgrading](../deployment/install.md#upgrading). |
| `hostlight rollback [--yes]` | Switches back to the release that was installed before the last upgrade. |
| `hostlight uninstall [--purge] [--yes]` | Removes the service, containers and program files. Keeps data and settings unless `--purge`. See [uninstalling](../deployment/install.md#uninstalling). |
| `hostlight compose ARGS...` | Runs `docker compose` with this installation's files, for example `hostlight compose ps` or `hostlight compose exec server /app/hostlight-server users list`. |

Files: releases are in `/opt/hostlight/releases/<version>`, and
`/opt/hostlight/current` points to the active one. Settings and secrets are in
`/etc/hostlight/server.env` (mode 0600). The systemd unit is
`/etc/systemd/system/hostlight.service`. Data is in the Docker volumes
`hostlight_clickhouse-data` and `hostlight_postgres-data`.

## The server binary (hostlight-server)

The server binary has management commands. Run them inside the server
container:

```bash
sudo hostlight compose exec server /app/hostlight-server <command>                    # installed server
docker compose -f deploy/compose/compose.yaml exec server /app/hostlight-server <command>  # source install
```

Use `exec -T` when you pipe a password in. Commands use the server's own
configuration, so they work on the running installation's databases. Changes
are recorded in the audit log with actor `cli`.

| Command | What it does |
|---|---|
| `enrollment-token create [--ttl 24h] [--max-uses N] [--description TEXT]` | Creates a token for enrolling agents. The token is printed alone on standard output (shown once); the expiry note goes to standard error. `--ttl` accepts `30m`, `24h`, `7d`. Without `--max-uses` the token works for any number of hosts until it expires. |
| `agents list` | Enrolled agents: id, host, OS, version, last heartbeat, status |
| `agents revoke <agent-id>` | Revokes an agent's key (it stops working within 60 seconds) |
| `ingest-keys list` | API keys for OpenTelemetry senders (never the secret) |
| `ingest-keys create <name>` | Creates an API key; prints the `hlik_...` secret once |
| `ingest-keys revoke <key-id>` | Revokes an API key |
| `users list` | Users with role and last sign-in |
| `users create <user-name> [--role admin\|viewer] [--display-name TEXT]` | Creates a user; reads the password from standard input |
| `users reset-password <user-name>` | Sets a new password from standard input, ends the user's sessions, clears a lockout |
| `migrate` | Applies database migrations and exits (the server also does this on start) |
| `version` | Prints the version and source commit (`0.0.0-dev` for development builds) |
| `healthcheck [url]` | Exits 0 when `/healthz` answers (used by the container health check) |
| `help` | Prints this list |

Examples:

```bash
DC="docker compose -f deploy/compose/compose.yaml"
TOKEN=$($DC exec -T server /app/hostlight-server enrollment-token create --ttl 1h --max-uses 1)
printf '%s\n' 'a long new password' | $DC exec -T server /app/hostlight-server users reset-password alice
```

Exit codes: 0 success, 1 the command failed (message on standard error),
2 wrong usage.
