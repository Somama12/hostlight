#!/usr/bin/env bash
# Runs the same OTLP workloads as bench/run.sh against open-source alternatives
# that accept OTLP natively, one at a time on the same machine, and writes one
# results.json + report.md per system:
#   metrics: Prometheus (OTLP receiver), VictoriaMetrics
#   logs:    Grafana Loki (OTLP endpoint), VictoriaLogs
# Only ingestion (throughput, request latency, stored-vs-acknowledged) and
# resource use are compared; see bench/README.md for why queries are not.
#
# Usage: bench/alternatives.sh [OUT_DIR]   (BENCH_HOSTS, BENCH_SERIES, BENCH_STEADY_MIN,
#        BENCH_MAX_MIN as in run.sh; BENCH_SYSTEMS=prometheus,victoriametrics,loki,victorialogs)
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
out_root="${1:-${root}/bench/out/alternatives-$(date -u +%Y%m%dT%H%M%SZ)}"
mkdir -p "${out_root}"
out_root="$(cd "${out_root}" && pwd)"
hosts="${BENCH_HOSTS:-100}"
series="${BENCH_SERIES:-60}"
steady_min="${BENCH_STEADY_MIN:-5}"
max_min="${BENCH_MAX_MIN:-3}"
systems="${BENCH_SYSTEMS:-prometheus,victoriametrics,loki,victorialogs}"

# Pinned images (latest stable releases on 2026-12-06).
PROMETHEUS_IMAGE="prom/prometheus:v3.16.0"
VICTORIAMETRICS_IMAGE="victoriametrics/victoria-metrics:v1.157.0"
LOKI_IMAGE="grafana/loki:3.7.11"
VICTORIALOGS_IMAGE="victoriametrics/victoria-logs:v1.55.0"

work="${out_root}/work"
mkdir -p "${work}"
(cd "${root}/bench/loadgen" && CGO_ENABLED=0 go build -trimpath -o "${work}/loadgen" .)
lg() { "${work}/loadgen" "$@"; }
log() { echo "[$(date -u +%H:%M:%S)] $*"; }
now() { date +%s.%N; }
sampler_pid=""
cleanup() {
  [[ -n "${sampler_pid}" ]] && kill "${sampler_pid}" 2>/dev/null || true
  docker rm -f bench-alt >/dev/null 2>&1 || true
}
trap cleanup EXIT

wait_url() {
  for _ in $(seq 1 240); do curl -fs -o /dev/null "$1" && return 0; sleep 0.5; done
  echo "not ready: $1"; docker logs --tail 50 bench-alt; return 1
}

# count_promql BASE START END: samples stored for the bench metrics in [START, END].
count_promql() {
  local q="sum(count_over_time({__name__=~\"bench[._]metric[._].*\"}[$(($3 - $2))s]))"
  curl -fsS "$1/api/v1/query" --data-urlencode "query=${q}" --data-urlencode "time=$3" |
    python3 -c "import json,sys; r=json.load(sys.stdin)['data']['result']; print(int(float(r[0]['value'][1])) if r else 0)"
}
count_loki() {
  local q="sum(count_over_time({service_name=\"bench\"}[$(($3 - $2))s]))"
  curl -fsS "$1/loki/api/v1/query" --data-urlencode "query=${q}" --data-urlencode "time=$3" |
    python3 -c "import json,sys; r=json.load(sys.stdin)['data']['result']; print(int(float(r[0]['value'][1])) if r else 0)"
}
count_vlogs() {
  local s e
  s="$(date -u -d "@$2" +%Y-%m-%dT%H:%M:%SZ)"
  e="$(date -u -d "@$3" +%Y-%m-%dT%H:%M:%SZ)"
  curl -fsS "$1/select/logsql/query" --data-urlencode "query=_time:[${s},${e}] service.name:=bench | stats count() as c" |
    python3 -c "import json,sys; print(int(json.loads(sys.stdin.readline())['c']))"
}

run_system() {
  local name="$1" kind="$2" image="$3" url="$4" ready="$5" query_base="$6" counter="$7"
  shift 7
  local out="${out_root}/${name}"
  mkdir -p "${out}"
  "${root}/bench/scripts/environment.sh" >"${out}/environment.json"
  log "==> ${name} (${image})"
  docker rm -f bench-alt >/dev/null 2>&1 || true
  docker volume rm -f bench-alt-data >/dev/null 2>&1 || true
  docker run -d --name bench-alt --network host -v bench-alt-data:/data "$@" >/dev/null
  wait_url "${ready}"
  local version
  version="$(docker image inspect --format '{{index .RepoTags 0}}' "${image}")"
  printf '{"name":"%s","image":"%s"}\n' "${name}" "${version}" >"${out}/system.json"
  python3 "${root}/bench/scripts/sampler.py" --out "${out}/samples.csv" &
  sampler_pid=$!
  phase() { # NAME then loadgen args
    local pname="$1" t0 t1 ts
    shift
    t0="$(date +%s)"
    ts="$(now)"
    log "phase ${pname}"
    lg "${kind}" -url "${url}" -hosts "${hosts}" -run-id "${pname//_/-}-$(date +%s)" -out "${out}/${pname}.json" "$@"
    printf '{"name":"%s","start":%s,"end":%s}\n' "${pname}" "${ts}" "$(now)" >>"${out}/phases.jsonl"
    sleep 5
    t1="$(($(date +%s) + 1))"
    local n
    n="$(${counter} "${query_base}" "$((t0 - 1))" "${t1}")"
    # These backends drop (Prometheus, Loki) or cannot tell apart exact repeats, so stored = distinct.
    printf '{"name":"%s","stored_rows":%s,"distinct_rows":%s}\n' "${pname}" "${n}" "${n}" >>"${out}/verify.jsonl"
  }
  local t_idle
  t_idle="$(now)"
  sleep 60
  printf '{"name":"idle","start":%s,"end":%s}\n' "${t_idle}" "$(now)" >>"${out}/phases.jsonl"
  if [[ "${kind}" == metrics ]]; then
    phase steady_metrics -series "${series}" -interval 10s -duration "${steady_min}m"
    phase max_metrics_agentlike -mode max -concurrency "$((hosts < 32 ? hosts : 32))" -series "${series}" -duration "${max_min}m"
    phase max_metrics_collectorlike -mode max -concurrency "$((hosts < 8 ? hosts : 8))" -series 2000 -duration "${max_min}m"
  else
    phase steady_logs -rate 1000 -batch 100 -duration "${steady_min}m"
    phase max_logs -mode max -concurrency "$((hosts < 8 ? hosts : 8))" -batch 1000 -duration "${max_min}m"
  fi
  docker exec bench-alt du -sb /data 2>/dev/null | awk '{printf "{\"table\":\"data_dir\",\"rows\":0,\"compressed_bytes\":%s,\"uncompressed_bytes\":0}\n", $1}' >"${out}/storage.jsonl" || true
  kill "${sampler_pid}" 2>/dev/null || true
  wait "${sampler_pid}" 2>/dev/null || true
  sampler_pid=""
  docker logs bench-alt >"${work}/${name}.log" 2>&1 || true
  docker rm -f bench-alt >/dev/null
  docker volume rm -f bench-alt-data >/dev/null 2>&1 || true
  python3 "${root}/bench/scripts/report.py" "${out}"
}

loki_config="${work}/loki.yaml"
cp "${root}/bench/alternatives/loki.yaml" "${loki_config}"

for s in ${systems//,/ }; do
  case "${s}" in
    prometheus)
      run_system prometheus metrics "${PROMETHEUS_IMAGE}" http://127.0.0.1:9090/api/v1/otlp/v1/metrics \
        http://127.0.0.1:9090/-/ready http://127.0.0.1:9090 count_promql \
        --user root "${PROMETHEUS_IMAGE}" --config.file=/etc/prometheus/prometheus.yml --storage.tsdb.path=/data \
        --web.enable-otlp-receiver ;;
    victoriametrics)
      run_system victoriametrics metrics "${VICTORIAMETRICS_IMAGE}" http://127.0.0.1:8428/opentelemetry/v1/metrics \
        http://127.0.0.1:8428/health http://127.0.0.1:8428 count_promql \
        "${VICTORIAMETRICS_IMAGE}" -storageDataPath=/data -retentionPeriod=15d ;;
    loki)
      run_system loki logs "${LOKI_IMAGE}" http://127.0.0.1:3100/otlp/v1/logs \
        http://127.0.0.1:3100/ready http://127.0.0.1:3100 count_loki \
        --user root -v "${loki_config}:/etc/loki/bench.yaml:ro" "${LOKI_IMAGE}" -config.file=/etc/loki/bench.yaml ;;
    victorialogs)
      run_system victorialogs logs "${VICTORIALOGS_IMAGE}" http://127.0.0.1:9428/insert/opentelemetry/v1/logs \
        http://127.0.0.1:9428/health http://127.0.0.1:9428 count_vlogs \
        "${VICTORIALOGS_IMAGE}" -storageDataPath=/data -retentionPeriod=7d ;;
    *) echo "unknown system ${s}"; exit 2 ;;
  esac
done
log "results in ${out_root}/*/results.json"
