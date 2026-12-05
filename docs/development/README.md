# Development

## Prerequisites

* .NET 10 SDK (version floor in `global.json`)
* Go (version in `src/agent/go.mod`)
* Docker with Compose v2 (integration tests use Testcontainers)
* Node.js LTS and pnpm (from M2, for the web app)

## Layout

| Path | What |
|---|---|
| `src/agent/` | Go agent. Tests live next to the code; fixture `/proc` trees in `internal/procfs/testdata/`. |
| `src/server/` | ASP.NET Core server, solution `Hostlight.slnx`. |
| `tests/server/` | `Hostlight.UnitTests` and `Hostlight.IntegrationTests` (real PostgreSQL and ClickHouse in containers). |
| `deploy/compose/` | `compose.yaml` (full stack), `compose.dev.yaml` (databases only). |
| `deploy/docker/` | `server.Dockerfile` (build context: repository root). |
| `deploy/packaging/agent/` | systemd unit and example agent configuration. |
| `scripts/` | `dev-env.sh` (creates passwords), `e2e.sh` (end-to-end check). |

## Agent

```bash
cd src/agent
go test -race ./...
go run ./cmd/hostlight-agent collect      # what the agent sees on this machine, no server needed
```

## Server

```bash
cd src/server
dotnet build Hostlight.slnx
dotnet test --project ../../tests/server/Hostlight.UnitTests
dotnet test --project ../../tests/server/Hostlight.IntegrationTests   # needs Docker
```

`global.json` opts into Microsoft.Testing.Platform, which `dotnet test` on the
.NET 10 SDK requires for xUnit v3.

Run the server against the development databases:

```bash
./scripts/dev-env.sh
docker compose -f deploy/compose/compose.dev.yaml up -d --wait
set -a; . deploy/compose/.env; set +a
cd src/server
ConnectionStrings__Postgres="Host=127.0.0.1;Database=hostlight;Username=hostlight;Password=$POSTGRES_PASSWORD" \
ClickHouse__Password="$CLICKHOUSE_PASSWORD" \
dotnet run --project Hostlight.Server
```

Management commands use the same binary, for example
`dotnet run --project Hostlight.Server -- enrollment-token create --ttl 1h`.

Schema changes: PostgreSQL through EF Core migrations
(`dotnet ef migrations add <Name> -p Hostlight.Storage.Postgres -s Hostlight.Storage.Postgres -o Migrations`
after `dotnet tool restore`); ClickHouse through a new numbered file in
`Hostlight.Storage.ClickHouse/Migrations/`. Both are applied at server start.

## End to end

```bash
./scripts/e2e.sh 40
```

Builds the server image, starts the full stack, enrolls and runs the agent on
this Linux machine for 40 seconds, then checks metrics in ClickHouse, the
inventory and heartbeat in PostgreSQL, and that no sample is duplicated. CI runs
the same script.

## Development databases

ClickHouse and PostgreSQL alone, sized for the 2 vCPU / 4 GB target:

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
uncommitted override file passed with an extra `-f`.

## Repository settings

* [Repository settings and branch protection](repository-settings.md)
