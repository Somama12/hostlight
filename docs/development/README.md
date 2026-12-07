# Development

## Prerequisites

* .NET 10 SDK (version floor in `global.json`)
* Go (version in `src/agent/go.mod`)
* Docker with Compose v2 (integration tests use Testcontainers)
* Node.js 22 LTS with npm (web app in `src/web`)

## Layout

| Path | What |
|---|---|
| `src/agent/` | Go agent. Tests live next to the code; fixture `/proc` trees in `internal/procfs/testdata/`. |
| `src/server/` | ASP.NET Core server, solution `Hostlight.slnx`. |
| `src/web/` | React + TypeScript + Vite dashboard; Vitest unit tests in `src/`, Playwright tests in `e2e/`. |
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
.NET 10 SDK requires for xUnit v3. To run some tests only, pass xUnit's own
filters to `dotnet test` (`--filter-class`, `--filter-method`), or run the
built test program directly with its shorter options (`-class`, `-method`):

```bash
dotnet test --project ../../tests/server/Hostlight.UnitTests --filter-class "Hostlight.UnitTests.SeriesMathTests"
../../tests/server/Hostlight.IntegrationTests/bin/Debug/net10.0/Hostlight.IntegrationTests -method "*Postgres*"
```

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

## Web UI

```bash
cd src/web
npm ci
npm run dev          # http://127.0.0.1:5173, proxies /api to the server on :8080 (HOSTLIGHT_API_URL to change)
npm run lint && npm run typecheck && npm test
npm run build        # dist/, copied into the server image as wwwroot
```

Charts use uPlot. Colors, spacing and type come from `src/styles/tokens.css`,
which implements the [UI design system](ui-design.md). The dashboard has no mock data: run a server
and an agent (below) to see something.

## End to end

```bash
./scripts/e2e.sh 60
```

Builds the server image (with the web UI), starts the full stack, checks the
empty dashboard in a browser, enrolls and runs the agent on this Linux machine,
checks metrics in ClickHouse and the inventory in PostgreSQL (no duplicates, no
unstable identity labels), runs the Playwright dashboard tests against the live
data for every time range, stops ClickHouse to check the degraded API and UI,
starts it again, and prints resource usage. Set `E2E_SCREENSHOTS=dir` to save
screenshots. Playwright needs Chromium (`npx playwright install chromium`).
CI runs the same script.

Set `E2E_BROWSERS=chromium,firefox,webkit` to also run the cross-browser pass
(`e2e/browsers.spec.ts`: sign-in form and cookie, host charts, log search and
live tail over server-sent events, settings forms, alert rule form, CSP and
script errors) in Firefox and WebKit, the engine behind Safari. Chromium runs
every spec. Install the engines first:
`npx playwright install --with-deps chromium firefox webkit`. CI runs all three.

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
