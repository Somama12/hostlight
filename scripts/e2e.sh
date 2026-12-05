#!/usr/bin/env bash
# End-to-end check: start the full stack with Docker Compose, enroll the agent
# on this Linux host, let it report for a while, then verify in ClickHouse and
# PostgreSQL that the host's metrics and inventory arrived.
#
# Usage: scripts/e2e.sh [seconds-to-run-agent]   (default 40)
# Env:   COMPOSE_EXTRA=-f path/to/override.yaml   extra compose files
#        E2E_KEEP=1                               leave the stack running
set -euo pipefail

run_for="${1:-40}"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
compose_dir="${root}/deploy/compose"
# shellcheck disable=SC2086
dc() { docker compose -f "${compose_dir}/compose.yaml" ${COMPOSE_EXTRA:-} "$@"; }
work="$(mktemp -d)"
agent_pid=""

cleanup() {
  [[ -n "${agent_pid}" ]] && kill "${agent_pid}" 2>/dev/null || true
  if [[ "${E2E_KEEP:-0}" != "1" ]]; then dc down --volumes >/dev/null 2>&1 || true; fi
  rm -rf "${work}"
}
trap cleanup EXIT

"${root}/scripts/dev-env.sh" >/dev/null
set -a; . "${compose_dir}/.env"; set +a

echo "==> Starting the stack"
dc up -d --build --wait --wait-timeout 300

echo "==> Building the agent"
(cd "${root}/src/agent" && CGO_ENABLED=0 go build -trimpath -ldflags "-s -w -X main.version=e2e" -o "${work}/hostlight-agent" ./cmd/hostlight-agent)

echo "==> Creating an enrollment token"
token="$(dc exec -T server /app/hostlight-server enrollment-token create --ttl 30m --max-uses 1 --description e2e 2>/dev/null | tail -n1)"
[[ "${token}" == hlet_* ]] || { echo "token creation failed"; exit 1; }

echo "==> Running the agent for ${run_for}s"
HOSTLIGHT_SERVER_URL=http://127.0.0.1:8080 HOSTLIGHT_INSECURE=true HOSTLIGHT_INTERVAL=5s \
HOSTLIGHT_ENROLLMENT_TOKEN="${token}" HOSTLIGHT_STATE_DIR="${work}/state" \
  "${work}/hostlight-agent" run >"${work}/agent.log" 2>&1 &
agent_pid=$!
sleep "${run_for}"
kill -TERM "${agent_pid}"
wait "${agent_pid}" || { echo "agent exited with an error"; cat "${work}/agent.log"; exit 1; }
agent_pid=""
cat "${work}/agent.log"

ch() { dc exec -T clickhouse clickhouse-client --user hostlight --password "${CLICKHOUSE_PASSWORD}" --database hostlight --query "$1"; }
host="$(cat /proc/sys/kernel/hostname)"

echo "==> Samples per metric for host ${host}"
ch "SELECT s.metric_name, count() AS samples, uniqExact(s.series_id) AS series
    FROM metric_samples s
    WHERE s.series_id IN (SELECT series_id FROM metric_series WHERE labels['host.name'] = '${host}')
    GROUP BY s.metric_name ORDER BY s.metric_name FORMAT PrettyCompactMonoBlock"

missing=0
for m in system.cpu.utilization system.cpu.time system.cpu.load_average.1m system.memory.usage system.paging.usage \
  system.filesystem.usage system.disk.io system.network.io system.uptime hostlight.agent.memory.rss hostlight.agent.export.points; do
  n="$(ch "SELECT count() FROM metric_samples WHERE metric_name = '${m}' AND series_id IN (SELECT series_id FROM metric_series WHERE labels['host.name'] = '${host}')")"
  if [[ "${n}" -lt 1 ]]; then echo "MISSING: ${m}"; missing=1; fi
done

dupes="$(ch "SELECT count() FROM (SELECT series_id, ts, count() c FROM metric_samples GROUP BY series_id, ts HAVING c > 1)")"
echo "Duplicate (series, timestamp) pairs: ${dupes}"

echo "==> Agent inventory (PostgreSQL)"
dc exec -T server /app/hostlight-server agents list
heartbeat="$(dc exec -T postgres psql -U hostlight -d hostlight -Atc "SELECT count(*) FROM agents WHERE host_name = '${host}' AND last_heartbeat_at IS NOT NULL AND revoked_at IS NULL")"

if [[ "${missing}" -ne 0 || "${dupes}" -ne 0 || "${heartbeat}" -ne 1 ]]; then
  echo "E2E FAILED (missing=${missing} dupes=${dupes} heartbeat_rows=${heartbeat})"
  exit 1
fi
echo "E2E PASSED"
