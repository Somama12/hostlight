# Server command line

The server binary has management commands. With Docker Compose, run them
inside the server container:

```bash
docker compose -f deploy/compose/compose.yaml exec server /app/hostlight-server <command>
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
