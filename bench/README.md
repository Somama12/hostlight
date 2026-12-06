# Benchmarks

An automated, reproducible benchmark suite for Hostlight, plus the same
workloads against open-source alternatives. Results of a run are in
`results.json` (machine-readable, used for regression checks) and `report.md`.

> Status (2026-12-06): built and smoke-tested locally with short phases. The
> full run on the 2-vCPU reference VM, the comparison with alternatives and the
> v0.1 baseline (`bench/baselines/v0.1.0.json`) are paused at the maintainer's
> request, so no published numbers exist yet.

## What runs

`bench/run.sh` starts the production Compose stack (`deploy/compose/compose.yaml`
with its resource limits unchanged: ClickHouse 2 CPU / 1.5 GB, PostgreSQL 1 CPU /
512 MB, server 2 CPU / 768 MB), enrolls simulated hosts through the real
enrollment API, runs one real agent on the machine, and then runs these phases:

| Phase | What it does | What it measures |
|---|---|---|
| `idle` | Nothing for 60 s (one real agent reporting) | Baseline CPU and memory |
| `steady_metrics` | 100 hosts x 60 series every 10 s (600 samples/s), 5 min | Request latency, CPU, memory, stored vs acknowledged |
| `steady_logs` | 1,000 log lines/s in batches of 100, 5 min | Same, for logs |
| `max_metrics_agentlike` | 32 senders, 60 samples per request (an agent's batch), as fast as acknowledged, 3 min | Throughput with agent-sized requests |
| `max_metrics_collectorlike` | 8 senders, 2,000 samples per request (an OTel Collector's batch), 3 min | Throughput with large requests |
| `max_logs` | 8 senders, 1,000 lines per request, 3 min | Log throughput |
| `backfill` | Writes 7 days of 10 s history for every simulated series straight into ClickHouse | Data volume for the query phase (not an ingestion result) |
| `query_1user`, `query_8users` | Signed-in API calls a dashboard makes (host list, host charts for 1 h, 24 h and 7 d, log search, log histogram) in a loop, 60 s each, while agent-like ingestion continues | Latency per endpoint (p50, p95, p99), errors |
| `recovery_clickhouse_stop` | Steady metrics + 500 lines/s; ClickHouse stopped for 30 s, then started | Time until `/readyz` is OK and until writes are acknowledged again; data loss |
| `recovery_server_kill` | Same; server killed with SIGKILL, restarted after 10 s | Same |
| `recovery_postgres_stop` | Same; PostgreSQL stopped for 30 s | Same |
| `sustained` | Steady metrics + 500 lines/s + one dashboard user every 30 s, 30 min | Memory trend (first vs last 5 minutes, slope), drops and duplicates |

### Drops and duplicates

The load generator (`bench/loadgen`) sends deterministic data and retries a
batch with the same batch id until it is acknowledged, exactly like the agent.
After each phase, `run.sh` counts in ClickHouse the rows stored in the phase's
time window and the distinct rows (series and timestamp for metrics, the
unique body for logs):

* **missing** = acknowledged - distinct stored (data the server confirmed but lost)
* **duplicates** = stored - distinct stored
* **never acked** = data still unacknowledged when the phase's drain time ran out

### Resource sampling

`bench/scripts/sampler.py` reads each container's cgroup once a second (CPU time
and memory without page cache, as `docker stats` shows it), the agent's and the
load generator's processes from `/proc`, and the whole VM from `/proc/stat` and
`/proc/meminfo`. CPU is in cores: 1.0 means one vCPU fully busy.

## Running it

```sh
bench/run.sh                     # full suite, about 90 minutes
bench/alternatives.sh            # alternatives, about 45 minutes
BENCH_PHASES=steady,max bench/run.sh /tmp/bench   # a subset
```

Needs Docker with Compose, Go, Python 3 and curl. Every phase length and the
host count are environment variables (see the top of each script).

On GitHub: **Actions > Benchmarks > Run workflow**. It runs on the standard
`ubuntu-24.04` runner (for a private repository a 2-vCPU VM), runs Hostlight and
then the alternatives on the same VM, compares with the baseline, and uploads
all raw data as the `bench-results` artifact.

## Regression check

```sh
python3 bench/scripts/compare.py bench/baselines/v0.1.0.json path/to/results.json
```

Fails when throughput drops more than 15 %, a p95 latency grows more than
30 to 50 % (plus a few milliseconds), memory grows more than 20 %, recovery takes
more than 10 s longer, or any data is missing, duplicated or never
acknowledged. The tolerances are wide because shared CI runners vary between
runs; correctness has no tolerance.

## Alternatives

`bench/alternatives.sh` sends the same OTLP bodies from the same generator to:

* **Prometheus** (OTLP receiver, `--web.enable-otlp-receiver`)
* **VictoriaMetrics** (`/opentelemetry/v1/metrics`)
* **Grafana Loki** (`/otlp/v1/logs`, ingestion limits raised in `alternatives/loki.yaml`)
* **VictoriaLogs** (`/insert/opentelemetry/v1/logs`)

Each runs as a single container with default settings except where noted, with
data on a Docker volume, and is torn down before the next one. Stored rows are
counted with each system's own query API. Only ingestion and resource use are
compared: the query languages and data models differ too much for a fair query
comparison with the same data.
