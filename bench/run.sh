#!/usr/bin/env bash
# Hostlight benchmark suite. Starts the production Compose stack (deploy/compose/compose.yaml,
# unchanged resource limits), drives it with bench/loadgen, samples CPU and memory once a
# second, checks every stored row against what was acknowledged, and writes
# results.json and report.md. See bench/README.md for the method.
#
# Usage: bench/run.sh [OUT_DIR]
# Environment (defaults in brackets):
#   BENCH_HOSTS [100]          simulated hosts, each with BENCH_SERIES series every 10 s
#   BENCH_SERIES [60]          series per simulated host (agent-like)
#   BENCH_STEADY_MIN [5]       steady-load phase
#   BENCH_MAX_MIN [3]          each maximum-throughput phase
#   BENCH_SUSTAIN_MIN [30]     sustained mixed load
#   BENCH_BACKFILL_DAYS [7]    days of history added before the query phase
#   BENCH_QUERY_SEC [60]       each query phase
#   BENCH_PHASES [all]         comma list: idle,steady,max,query,recovery,sustained
#   BENCH_COMPOSE_EXTRA        extra compose -f flags (local sandboxes only)
#   BENCH_KEEP=1               leave the stack running
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
out="${1:-${root}/bench/out/$(date -u +%Y%m%dT%H%M%SZ)}"
mkdir -p "${out}"
out="$(cd "${out}" && pwd)"
hosts="${BENCH_HOSTS:-100}"
series="${BENCH_SERIES:-60}"
steady_min="${BENCH_STEADY_MIN:-5}"
max_min="${BENCH_MAX_MIN:-3}"
sustain_min="${BENCH_SUSTAIN_MIN:-30}"
backfill_days="${BENCH_BACKFILL_DAYS:-7}"
query_sec="${BENCH_QUERY_SEC:-60}"
phases=",${BENCH_PHASES:-idle,steady,max,query,recovery,sustained},"
base="http://127.0.0.1:8080"
compose_dir="${root}/deploy/compose"
# shellcheck disable=SC2086
dc() { docker compose -f "${compose_dir}/compose.yaml" ${BENCH_COMPOSE_EXTRA:-} "$@"; }
work="${out}/work"
mkdir -p "${work}"
sampler_pid=""
agent_pid=""

log() { echo "[$(date -u +%H:%M:%S)] $*"; }
now() { date +%s.%N; }
since() { python3 -c "import sys; print(round(float(sys.argv[2]) - float(sys.argv[1]), 3))" "$1" "$(now)"; }
phase_start() { phase_name="$1"; phase_t0="$(now)"; log "phase ${phase_name}"; }
phase_end() { printf '{"name":"%s","start":%s,"end":%s}\n' "${phase_name}" "${phase_t0}" "$(now)" >>"${out}/phases.jsonl"; }
event() { printf '{"event":"%s","t":%s}\n' "$1" "$(now)" >>"${out}/events.jsonl"; }
want() { [[ "${phases}" == *",$1,"* || "${phases}" == ",all," ]]; }

cleanup() {
  [[ -n "${agent_pid}" ]] && kill "${agent_pid}" 2>/dev/null || true
  [[ -n "${sampler_pid}" ]] && kill "${sampler_pid}" 2>/dev/null || true
  dc logs --no-color >"${work}/compose.log" 2>&1 || true
  if [[ "${BENCH_KEEP:-0}" != "1" ]]; then dc down --volumes >/dev/null 2>&1 || true; fi
}
trap cleanup EXIT

log "==> Environment"
"${root}/bench/scripts/environment.sh" >"${out}/environment.json"
cat "${out}/environment.json"

log "==> Building the load generator, the agent and the server image"
(cd "${root}/bench/loadgen" && CGO_ENABLED=0 go build -trimpath -o "${work}/loadgen" .)
(cd "${root}/src/agent" && CGO_ENABLED=0 go build -trimpath -ldflags "-s -w -X main.version=bench" -o "${work}/hostlight-agent" ./cmd/hostlight-agent)
[[ -f "${compose_dir}/.env" ]] || "${root}/scripts/dev-env.sh"
set -a
# shellcheck disable=SC1091
source "${compose_dir}/.env"
set +a
dc build server >"${work}/build.log" 2>&1 || { tail -n 40 "${work}/build.log"; exit 1; }
lg() { "${work}/loadgen" "$@"; }
ch() { dc exec -T clickhouse clickhouse-client --user hostlight --password "${CLICKHOUSE_PASSWORD}" --database hostlight --query "$1"; }

wait_ready() { # prints seconds until /readyz answered 200
  local t0
  t0="$(now)"
  for _ in $(seq 1 1200); do
    if curl -fs -o /dev/null "${base}/readyz"; then since "${t0}"; return 0; fi
    sleep 0.25
  done
  return 1
}

log "==> Starting the stack"
dc down --volumes >/dev/null 2>&1 || true
dc up -d --wait >"${work}/up.log" 2>&1 || { cat "${work}/up.log"; dc logs --tail 50; exit 1; }
wait_ready >/dev/null

python3 "${root}/bench/scripts/sampler.py" --out "${out}/samples.csv" &
sampler_pid=$!

log "==> First-run setup, enrollment of ${hosts} simulated hosts and one real agent"
setup_code="$(dc logs server 2>&1 | grep -oE 'setup code [0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}' | tail -n1 | awk '{print $3}')"
admin_password="bench-$(head -c 12 /dev/urandom | base64 | tr -dc 'A-Za-z0-9')"
curl -fsS -H 'X-Hostlight-Client: bench' -H 'Content-Type: application/json' \
  -d "{\"setup_code\":\"${setup_code}\",\"user_name\":\"bench\",\"password\":\"${admin_password}\"}" "${base}/api/v1/auth/setup" >/dev/null
token="$(dc exec -T server /app/hostlight-server enrollment-token create --ttl 2h --max-uses "$((hosts + 1))" --description bench 2>/dev/null | tail -n1)"
[[ "${token}" == hlet_* ]] || { echo "token creation failed"; exit 1; }
HOSTLIGHT_SERVER_URL="${base}" HOSTLIGHT_INSECURE=true HOSTLIGHT_INTERVAL=10s HOSTLIGHT_ENROLLMENT_TOKEN="${token}" \
  HOSTLIGHT_STATE_DIR="${work}/agent-state" "${work}/hostlight-agent" run >>"${work}/agent.log" 2>&1 &
agent_pid=$!
enroll_t0="$(now)"
lg enroll -server "${base}" -token "${token}" -hosts "${hosts}" -out "${work}/keys.json"
printf '{"event":"enrolled","hosts":%s,"seconds":%s,"t":%s}\n' "${hosts}" "$(since "${enroll_t0}")" "$(now)" >>"${out}/events.jsonl"

# verify NAME KIND RESULT_JSON: compares the rows stored between the run's start and
# end (from the load generator's result) with what it acknowledged. The window starts
# exactly at the run's start, so a previous phase's last batch is never counted.
verify() {
  local name="$1" kind="$2" from to q
  read -r from to < <(python3 -c "import json,sys,datetime as d
r=json.load(open(sys.argv[1])); f=lambda s: d.datetime.fromisoformat(s.replace('Z','+00:00')).timestamp()
print(f'{f(r[\"started_at\"]):.3f} {f(r[\"ended_at\"]) + 5:.3f}')" "$3")
  if [[ "${kind}" == metrics ]]; then
    q="SELECT count() AS stored_rows, uniqExact(series_id, ts) AS distinct_rows FROM metric_samples
        WHERE metric_name LIKE 'bench.%' AND ts >= toDateTime64(${from}, 3) AND ts <= toDateTime64(${to}, 3) FORMAT JSONEachRow"
  else
    q="SELECT count() AS stored_rows, uniqExact(body) AS distinct_rows FROM logs
        WHERE service_name = 'bench' AND ts >= toDateTime64(${from}, 9) AND ts <= toDateTime64(${to}, 9) FORMAT JSONEachRow"
  fi
  ch "${q}" | python3 -c "import json,sys; r=json.loads(sys.stdin.read()); r['name']='${name}'; print(json.dumps(r))" >>"${out}/verify.jsonl"
}

# ingest NAME KIND ARGS...: one load-generator run with its own time window and verification.
ingest() {
  local name="$1" kind="$2"
  shift 2
  lg "${kind}" -url "${base}/v1/${kind}" -keys "${work}/keys.json" -hosts "${hosts}" -run-id "${name//_/-}-$(date +%s)" \
    -out "${out}/${name}.json" "$@"
  sleep 2
  verify "${name}" "${kind}" "${out}/${name}.json"
}

if want idle; then
  phase_start idle
  sleep 60
  phase_end
fi

if want steady; then
  phase_start steady_metrics
  ingest steady_metrics metrics -series "${series}" -interval 10s -duration "${steady_min}m"
  phase_end
  phase_start steady_logs
  ingest steady_logs logs -rate 1000 -batch 100 -duration "${steady_min}m"
  phase_end
fi

if want max; then
  phase_start max_metrics_agentlike
  ingest max_metrics_agentlike metrics -mode max -concurrency "$((hosts < 32 ? hosts : 32))" -series "${series}" -duration "${max_min}m"
  phase_end
  phase_start max_metrics_collectorlike
  ingest max_metrics_collectorlike metrics -mode max -concurrency "$((hosts < 8 ? hosts : 8))" -series 2000 -duration "${max_min}m"
  phase_end
  phase_start max_logs
  ingest max_logs logs -mode max -concurrency "$((hosts < 8 ? hosts : 8))" -batch 1000 -duration "${max_min}m"
  phase_end
fi

if want query; then
  phase_start backfill
  # History for the query phase: every agent-like bench series (the first
  # BENCH_SERIES/4 metric names) gets one sample per 10 s for the previous
  # BENCH_BACKFILL_DAYS days, written straight into ClickHouse one day at a time.
  # It is query data only, outside every verified time window, never an ingestion result.
  first_ts="$(ch "SELECT toUnixTimestamp(min(ts)) FROM metric_samples WHERE metric_name LIKE 'bench.%'")"
  names="$(python3 -c "import sys; print(','.join(\"'bench.metric.%02d'\" % i for i in range(int(sys.argv[1]) // 4)))" "${series}")"
  bf_t0="$(now)"
  for day in $(seq 0 $((backfill_days - 1))); do
    ch "INSERT INTO metric_samples SELECT tenant_id, metric_name, series_id,
          toDateTime64(${first_ts} - 10 * (${day} * 8640 + n.number + 1), 3),
          round(50 + 40 * sin((${first_ts} - 10 * (${day} * 8640 + n.number)) / 300 + series_id % 97), 2)
        FROM (SELECT DISTINCT tenant_id, metric_name, series_id FROM metric_samples WHERE metric_name IN (${names})) AS s
        CROSS JOIN numbers(8640) AS n
        SETTINGS max_execution_time = 0, max_insert_threads = 2, max_threads = 2"
  done
  # Let background merges of the new parts finish (at most 15 minutes) so they do
  # not run during the query phases.
  for _ in $(seq 1 180); do
    [[ "$(ch "SELECT count() FROM system.merges WHERE database = 'hostlight'")" == 0 ]] && break
    sleep 5
  done
  rows="$(ch "SELECT count() FROM metric_samples")"
  printf '{"event":"backfill","days":%s,"rows_total":%s,"seconds":%s,"t":%s}\n' "${backfill_days}" "${rows}" "$(since "${bf_t0}")" "$(now)" >>"${out}/events.jsonl"
  phase_end
  # Queries run while agent-like ingestion continues, as on a real install.
  lg metrics -url "${base}/v1/metrics" -keys "${work}/keys.json" -hosts "${hosts}" -series "${series}" -interval 10s \
    -duration "$((query_sec * 2 + 30))s" -run-id "query-bg-$(date +%s)" -out "${work}/query_background.json" &
  bg=$!
  sleep 10
  phase_start query_1user
  BENCH_PASSWORD="${admin_password}" lg query -server "${base}" -user bench -keys "${work}/keys.json" -concurrency 1 -duration "${query_sec}s" -out "${out}/query_1user.json"
  phase_end
  phase_start query_8users
  BENCH_PASSWORD="${admin_password}" lg query -server "${base}" -user bench -keys "${work}/keys.json" -concurrency 8 -duration "${query_sec}s" -out "${out}/query_8users.json"
  phase_end
  wait "${bg}"
fi

if want recovery; then
  # Each case runs steady metrics and logs, breaks something at 60 s and measures
  # how long until the server is ready and ingestion is acknowledged again.
  recovery() {
    local name="$1" action="$2" restore="$3" outage="$4"
    phase_start "recovery_${name}"
    lg metrics -url "${base}/v1/metrics" -keys "${work}/keys.json" -hosts "${hosts}" -series "${series}" -interval 10s \
      -duration 4m -drain 5m -run-id "rec-${name}-m-$(date +%s)" -out "${out}/recovery_${name}_metrics.json" &
    local m=$!
    lg logs -url "${base}/v1/logs" -keys "${work}/keys.json" -hosts "${hosts}" -rate 500 -batch 50 \
      -duration 4m -drain 5m -run-id "rec-${name}-l-$(date +%s)" -out "${out}/recovery_${name}_logs.json" &
    local l=$!
    sleep 60
    event "${name}_break"
    eval "${action}"
    sleep "${outage}"
    event "${name}_restore"
    eval "${restore}"
    local ready
    ready="$(wait_ready)"
    printf '{"event":"%s_ready","after_restore_s":%s,"t":%s}\n' "${name}" "${ready}" "$(now)" >>"${out}/events.jsonl"
    wait "${m}" "${l}"
    sleep 2
    verify "recovery_${name}_metrics" metrics "${out}/recovery_${name}_metrics.json"
    verify "recovery_${name}_logs" logs "${out}/recovery_${name}_logs.json"
    phase_end
  }
  recovery clickhouse_stop "dc stop clickhouse >/dev/null 2>&1" "dc start clickhouse >/dev/null 2>&1" 30
  recovery server_kill "dc kill -s SIGKILL server >/dev/null 2>&1" "dc start server >/dev/null 2>&1" 10
  recovery postgres_stop "dc stop postgres >/dev/null 2>&1" "dc start postgres >/dev/null 2>&1" 30
fi

if want sustained; then
  phase_start sustained
  lg metrics -url "${base}/v1/metrics" -keys "${work}/keys.json" -hosts "${hosts}" -series "${series}" -interval 10s \
    -duration "${sustain_min}m" -run-id "sus-m-$(date +%s)" -out "${out}/sustained_metrics.json" &
  m=$!
  lg logs -url "${base}/v1/logs" -keys "${work}/keys.json" -hosts "${hosts}" -rate 500 -batch 50 \
    -duration "${sustain_min}m" -run-id "sus-l-$(date +%s)" -out "${out}/sustained_logs.json" &
  l=$!
  # A person keeps the dashboard open: one user every 30 s.
  (
    end=$(($(date +%s) + sustain_min * 60))
    while [[ $(date +%s) -lt ${end} ]]; do
      BENCH_PASSWORD="${admin_password}" lg query -server "${base}" -user bench -keys "${work}/keys.json" -concurrency 1 -duration 3s -ranges 1h -out /dev/null 2>/dev/null || true
      sleep 27
    done
  ) &
  q=$!
  wait "${m}" "${l}" "${q}"
  sleep 2
  verify sustained_metrics metrics "${out}/sustained_metrics.json"
  verify sustained_logs logs "${out}/sustained_logs.json"
  phase_end
fi

log "==> Storage and agent"
ch "SELECT table, sum(rows) AS rows, sum(data_compressed_bytes) AS compressed_bytes, sum(data_uncompressed_bytes) AS uncompressed_bytes
    FROM system.parts WHERE active AND database = 'hostlight' GROUP BY table FORMAT JSONEachRow" >"${out}/storage.jsonl" || true
kill "${agent_pid}" 2>/dev/null || true
agent_pid=""
kill "${sampler_pid}" 2>/dev/null || true
wait "${sampler_pid}" 2>/dev/null || true
sampler_pid=""

log "==> Report"
python3 "${root}/bench/scripts/report.py" "${out}"
log "results: ${out}/results.json, ${out}/report.md"
