# Development

The full local setup guide is written together with the first application code
(milestone M0, solution skeleton). It is only considered done after someone
follows it on a clean machine.

## Prerequisites (planned)

* .NET 10 SDK
* Go (version pinned in `src/agent/go.mod`)
* Node.js LTS and pnpm
* Docker with Compose v2

## Development databases (available now)

ClickHouse and PostgreSQL run in Docker Compose, sized for the 2 vCPU / 4 GB
target:

```bash
./scripts/dev-env.sh                                        # once: random passwords in deploy/compose/.env
docker compose -f deploy/compose/compose.dev.yaml up -d --wait
docker compose -f deploy/compose/compose.dev.yaml down       # add --volumes to delete data
```

| Service | Address | User / database |
|---|---|---|
| ClickHouse HTTP | `http://127.0.0.1:8123` | `hostlight` / `hostlight` |
| ClickHouse native | `127.0.0.1:9000` | `hostlight` / `hostlight` |
| PostgreSQL | `127.0.0.1:5432` | `hostlight` / `hostlight` |

Passwords are in `deploy/compose/.env` (git-ignored, mode 600). Compose refuses
to start without that file, so there are no default credentials.

If ClickHouse fails to start with `error setting rlimit`, your container runtime
does not allow the recommended open-file limit (262,144). Lower it in a local,
uncommitted `compose.override.yaml`.

## Repository settings

* [Repository settings and branch protection](repository-settings.md)
