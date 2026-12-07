# Troubleshooting

Start with the logs: `docker compose -f deploy/compose/compose.yaml logs server`
(JSON lines; add `--since 10m`) on the server, and
`journalctl -u hostlight-agent -e` on a host. Every API error carries a
correlation id (`trace_id`, also shown in the UI); search the server log for it.

In the commands below, `DC` is `docker compose -f deploy/compose/compose.yaml`.

## Installing the server

| Symptom | Cause and fix |
|---|---|
| `docker compose up --build` fails in `npm ci` or `dotnet restore` with a certificate error (`UNABLE_TO_GET_ISSUER_CERT`, `UntrustedRoot`) | A proxy on your network intercepts HTTPS. Add its CA certificate to the build: copy `deploy/docker/server.Dockerfile`, add `COPY` of the CA and `update-ca-certificates` (SDK stage) / `NODE_EXTRA_CA_CERTS` (Node stage), and build with that file. |
| ClickHouse does not start: `error setting rlimit type 7` or `Too many open files` | The container runtime cannot give ClickHouse 262,144 open files. Create an override file that lowers `ulimits.nofile` for `clickhouse` (20,000 works for small installs) and pass it with a second `-f`. |
| `POSTGRES_PASSWORD` / `run scripts/dev-env.sh` error | `deploy/compose/.env` is missing. Run `./scripts/dev-env.sh` (it never overwrites an existing file). |
| `up --wait` reports the server unhealthy | `$DC logs server`: "Databases not ready" means it is still waiting (up to 2 minutes); a configuration error is printed on start. |
| No "setup code" line in the log | An administrator already exists (sign in), or the log rolled: the code is printed on every start until setup is done, so `$DC restart server` and look again. |
| Forgot the admin password, or locked out | `printf '%s\n' "$NEW" \| $DC exec -T server /app/hostlight-server users reset-password <name>` |
| "Too many requests" when signing in | 20 attempts per minute per address. Behind a reverse proxy, set `HOSTLIGHT_TRUSTED_PROXIES` so each client is counted separately. |

## Agents and hosts

| Symptom | Cause and fix |
|---|---|
| Agent log: `enrollment failed ... 401 ... invalid, expired, revoked or used up` | Create a new token (`enrollment-token create`); check `--ttl` and `--max-uses`. |
| Agent refuses to start: `http:// server URL ... insecure` | Use HTTPS, or `insecure: true` for local tests only. |
| Agent log: `x509: certificate signed by unknown authority` | The server's certificate is from a private CA: set `ca_file` in `agent.yaml`. |
| Agent log: `the server no longer accepts this agent's key` | The agent was revoked, or the same machine was enrolled again by another agent (for example a second copy of the agent). Stop the extra agent; or delete `/var/lib/hostlight/credentials.json` and restart with a new token. |
| Agent log: `export failed, will retry` | The server is unreachable or answered 503 (database down). The agent keeps up to 64 MiB / 2 hours of metrics in memory and logs on disk, and sends them when the server is back (`export recovered` is logged). Nothing to do unless it lasts. |
| Host stays **Pending** | Enrolled, but no metrics arrived: check the agent log for export errors. |
| Host shows **Stale** or **Offline** | No metrics for 2 to 5 minutes (Stale) or more than 5 (Offline). Is the agent running? Can it reach the server? |
| Two entries for one machine | Hosts are identified by `/etc/machine-id`. Cloned VMs with the same id share one entry; give each clone a new id (`systemd-machine-id-setup`). |
| Memory "used" differs from `free` | Hostlight excludes reclaimable kernel memory; see [metrics](guides/metrics.md#memory). |
| Disk size differs from `df` | Hostlight shows usable size (used + available); see [metrics](guides/metrics.md#file-systems). |

## Dashboard

| Symptom | Cause and fix |
|---|---|
| "Could not check your session" with a Retry button | PostgreSQL is unreachable. `$DC ps`, `$DC logs postgres`. The page tries again every 10 seconds and recovers by itself once it is back; no data from agents is lost (they retry). |
| Host list shows a warning and charts show an error | ClickHouse is unreachable. `$DC ps`, `$DC logs clickhouse`. Agents buffer meanwhile; charts fill in afterwards. |
| A chart has a gap | No samples arrived for that time (agent stopped, host down, network). |
| Signed out unexpectedly | Sessions end after 12 hours idle or 7 days. With `HOSTLIGHT_SECURE_COOKIE=true` the cookie is only sent over HTTPS; open the HTTPS address, not `http://127.0.0.1:8080`. |

## Logs

| Symptom | Cause and fix |
|---|---|
| No logs at all | Collection is off by default: configure `logs.files` or `logs.journald` ([logs guide](guides/logs.md)) and restart the agent. |
| A file is listed but nothing arrives | Permissions: the packaged agent runs as `hostlight` in groups `adm` and `systemd-journal`. The agent log says `cannot open log file ... permission denied`. Grant read access (ACL) to that file. Also, existing files start at their end (`start_at: end`): only new lines are sent. |
| journald records missing | `journalctl` must be installed, and the agent user must be in `systemd-journal`. |
| Search finds nothing | Check the time range, and that filters like `level:` are minimums (`level:error` hides warnings). Words match anywhere in the message; use quotes for phrases. |

## Alerts and notifications

| Symptom | Cause and fix |
|---|---|
| Email channel test fails: "Email is not set up on the server" | Set `SMTP_HOST` and `SMTP_FROM` in `deploy/compose/.env`, then `$DC up -d`. |
| Saving a webhook/Slack/Teams channel fails: address is private | SSRF protection allows public addresses only. For an internal service, add it to `HOSTLIGHT_ALLOWED_PRIVATE_TARGETS`. |
| Teams channel test fails | Use a Workflows webhook URL ("Post to a channel when a webhook request is received"); Office 365 connector URLs no longer work. |
| An alert fired but no message arrived | Admins: `GET /api/v1/alerts/deliveries?status=failed` (or `pending`) shows each attempt's error. Failed deliveries retry for about 4 hours. Is the rule's channel selected, or the channel set to receive all alerts? Is a silence active? |
| A resolved message arrived during a silence | By design: when the firing message was sent before the silence, its resolution is sent too. |
| Rule shows "Check failed" | The evaluation failed, usually because ClickHouse is unreachable; hover for the reason. The alert keeps its previous state until checks succeed. |

## Backups

| Symptom | Cause and fix |
|---|---|
| `restore.sh` refuses: secret key differs | The `env` in the backup has another `HOSTLIGHT_SECRET_KEY` than `deploy/compose/.env`; saved channels would not decrypt. Copy the backup's `env` to `deploy/compose/.env` first, or pass `--yes` to accept re-entering channel settings. |
| Backups fill the repository folder | The default destination is `./backups` (git-ignored). Pass a path outside, e.g. `scripts/backup.sh /var/backups/hostlight/$(date +%F)`. |

Still stuck? Open an issue with the server and agent log lines and the
correlation id (never paste tokens or keys; they start with `hlet_`, `hlak_`,
`hlik_` or `hlst_`).
