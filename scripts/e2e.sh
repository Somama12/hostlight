#!/usr/bin/env bash
# End-to-end check of the whole product on this Linux host:
#   1. start the full stack with Docker Compose (server image includes the web UI)
#   2. browser tests: first-run setup with the code from the server log, sign-in
#      and sign-out, then the "no hosts" state
#   3. enroll and run the real agent on this host, tailing a log file that is
#      written, rotated and read across an agent restart, plus journald when readable
#   4. verify metrics and inventory in ClickHouse and PostgreSQL
#   5. browser tests against the live dashboard (all charts, all time ranges)
#      and user management (admin adds a viewer; the viewer cannot manage users)
#      and alerting (channels tested against Mailpit and a webhook sink, a rule on the
#      real host fires, notifies, is silenced and resolves; viewers cannot change rules)
#   6. stop ClickHouse, then PostgreSQL: API and UI degrade as designed and recover
#   7. every log line written arrived exactly once (through restart, rotation and
#      the ClickHouse outage); record resource usage
#   8. stop the agent: the "Host not reporting" alert fires and is delivered
#
# Usage: scripts/e2e.sh [seconds-to-run-agent-before-checks]   (default 60)
# Env:   COMPOSE_EXTRA="-f path/to/override.yaml"   extra compose files
#        E2E_KEEP=1                                  leave the stack running
#        E2E_SKIP_UI=1                               skip the browser tests
#        E2E_SCREENSHOTS=/path                       save dashboard screenshots
set -euo pipefail

run_for="${1:-60}"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
compose_dir="${root}/deploy/compose"
web="${root}/src/web"
# shellcheck disable=SC2086
# compose.e2e.yaml adds Mailpit and a webhook sink and evaluates alerts every 5 s.
dc() { docker compose -f "${compose_dir}/compose.yaml" -f "${compose_dir}/compose.e2e.yaml" ${COMPOSE_EXTRA:-} "$@"; }
work="$(mktemp -d)"
agent_pid=""
setup_code=""
admin_user="e2e-admin"
admin_password="e2e-$(head -c 12 /dev/urandom | base64 | tr -dc 'A-Za-z0-9')"
jar="${work}/cookies"
# Signed-in API calls: the session cookie from the admin's sign-in.
api() { curl -fsS -b "${jar}" "$@"; }
base="http://127.0.0.1:8080"

writer_pid=""
journald=0
cleanup() {
  [[ -n "${writer_pid}" ]] && kill "${writer_pid}" 2>/dev/null || true
  [[ -n "${agent_pid}" ]] && kill "${agent_pid}" 2>/dev/null || true
  if [[ "${E2E_KEEP:-0}" != "1" ]]; then dc down --volumes >/dev/null 2>&1 || true; fi
  rm -rf "${work}"
}
trap cleanup EXIT

ui() {
  [[ "${E2E_SKIP_UI:-0}" == "1" ]] && return 0
  (cd "${web}" && E2E_PHASE="$1" E2E_HOST_NAME="${host}" HOSTLIGHT_URL="${base}" \
    E2E_SETUP_CODE="${setup_code}" E2E_ADMIN_USER="${admin_user}" E2E_ADMIN_PASSWORD="${admin_password}" \
    E2E_JOURNALD="${journald}" npx playwright test)
}

wait_ready() {
  for _ in $(seq 1 60); do
    if [[ "$(curl -s -o /dev/null -w '%{http_code}' "${base}/readyz")" == "200" ]]; then return 0; fi
    sleep 2
  done
  echo "server did not become ready"; return 1
}

[[ -n "${E2E_SCREENSHOTS:-}" ]] && mkdir -p "${E2E_SCREENSHOTS}"
"${root}/scripts/dev-env.sh" >/dev/null
set -a; . "${compose_dir}/.env"; set +a
host="$(cat /proc/sys/kernel/hostname)"

if [[ "${E2E_SKIP_UI:-0}" != "1" && ! -d "${web}/node_modules" ]]; then
  (cd "${web}" && npm ci --no-audit --no-fund)
fi

echo "==> Starting the stack"
dc up -d --build --wait --wait-timeout 300
wait_ready

echo "==> First-run setup"
# The server prints a one-time setup code while no user exists (ADR-016).
setup_code="$(dc logs server 2>&1 | grep -oE 'setup code [0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}' | tail -n1 | awk '{print $3}')"
[[ -n "${setup_code}" ]] || { echo "no setup code in the server log"; dc logs server | tail -n 20; exit 1; }
echo "setup code found in the server log"
code="$(curl -s -o /dev/null -w '%{http_code}' "${base}/api/v1/hosts")"
echo "host list without a session: HTTP ${code}"
[[ "${code}" == "401" ]] || { echo "expected 401"; exit 1; }

echo "==> UI on a fresh install (setup, sign-in, empty state)"
ui empty
if [[ "${E2E_SKIP_UI:-0}" == "1" ]]; then
  curl -fsS -H 'X-Hostlight-Client: e2e' -H 'Content-Type: application/json' \
    -d "{\"setup_code\":\"${setup_code}\",\"user_name\":\"${admin_user}\",\"password\":\"${admin_password}\"}" \
    "${base}/api/v1/auth/setup" >/dev/null
fi
curl -fsS -c "${jar}" -H 'X-Hostlight-Client: e2e' -H 'Content-Type: application/json' \
  -d "{\"user_name\":\"${admin_user}\",\"password\":\"${admin_password}\"}" "${base}/api/v1/auth/login" >/dev/null
echo "signed in as ${admin_user}"

echo "==> Building the agent"
(cd "${root}/src/agent" && CGO_ENABLED=0 go build -trimpath -ldflags "-s -w -X main.version=e2e" -o "${work}/hostlight-agent" ./cmd/hostlight-agent)

echo "==> Creating an enrollment token"
token="$(dc exec -T server /app/hostlight-server enrollment-token create --ttl 30m --max-uses 1 --description e2e 2>/dev/null | tail -n1)"
[[ "${token}" == hlet_* ]] || { echo "token creation failed"; exit 1; }

# Log collection: a file the test writes (and rotates) plus journald when this user can read it.
logdir="${work}/logs"
mkdir -p "${logdir}"
: >"${logdir}/app.log"
journald=0
# Only when a probe written through systemd-cat can be read back (journal readable by this user).
if command -v systemd-cat >/dev/null && command -v journalctl >/dev/null; then
  probe="hostlight-e2e-probe-${RANDOM}${RANDOM}"
  echo "${probe}" | systemd-cat -t hostlight-e2e-probe 2>/dev/null || true
  for _ in 1 2 3 4 5; do
    if journalctl -t hostlight-e2e-probe --no-pager --quiet 2>/dev/null | grep -q "${probe}"; then journald=1; break; fi
    sleep 1
  done
fi
echo "journald readable: ${journald}"

start_agent() {
  HOSTLIGHT_SERVER_URL="${base}" HOSTLIGHT_INSECURE=true HOSTLIGHT_INTERVAL=5s \
  HOSTLIGHT_ENROLLMENT_TOKEN="${token}" HOSTLIGHT_STATE_DIR="${work}/state" \
  HOSTLIGHT_LOG_FILES="${logdir}/*.log" HOSTLIGHT_JOURNALD="$([[ ${journald} == 1 ]] && echo true || echo false)" \
    "${work}/hostlight-agent" run >>"${work}/agent.log" 2>&1 &
  agent_pid=$!
}

# Writes numbered lines at mixed levels, about 5 per second, and renames the file
# after line 150 (rotation by rename and create). The count is in lines.count.
log_writer() {
  local i=0 levels=(INFO INFO WARN ERROR DEBUG INFO)
  while [[ ! -f "${logdir}/stop" ]]; do
    i=$((i + 1))
    printf '%s %s e2e-log %06d checkout step %d for order %d\n' "$(date -u +%Y-%m-%dT%H:%M:%S.%3NZ)" "${levels[$((i % 6))]}" "${i}" "$((i % 7))" "$((1000 + i))" >>"${logdir}/app.log"
    echo "${i}" >"${logdir}/lines.count"
    if [[ ${i} -eq 150 ]]; then mv "${logdir}/app.log" "${logdir}/app.log.1"; : >"${logdir}/app.log"; fi
    sleep 0.2
  done
}

echo "==> Running the agent (checks start after ${run_for}s)"
start_agent
for _ in $(seq 1 30); do grep -q "following log file" "${work}/agent.log" && break; sleep 1; done
grep -q "following log file" "${work}/agent.log" || { echo "agent does not follow the log file"; cat "${work}/agent.log"; exit 1; }
log_writer &
writer_pid=$!
sleep "$((run_for / 2))"
echo "==> Restarting the agent while lines keep coming (checkpoints and spool)"
kill -TERM "${agent_pid}"; wait "${agent_pid}" || { echo "agent exited with an error"; cat "${work}/agent.log"; exit 1; }
sleep 2
start_agent
if [[ ${journald} == 1 ]]; then echo "e2e journald marker ${RANDOM}${RANDOM}" | systemd-cat -t hostlight-e2e -p err; fi
sleep "$((run_for - run_for / 2))"
kill -0 "${agent_pid}" || { echo "agent died"; cat "${work}/agent.log"; exit 1; }

ch() { dc exec -T clickhouse clickhouse-client --user hostlight --password "${CLICKHOUSE_PASSWORD}" --database hostlight --query "$1"; }
agent_id="$(dc exec -T postgres psql -U hostlight -d hostlight -Atc "SELECT id FROM agents WHERE host_name = '${host}' AND revoked_at IS NULL")"
[[ -n "${agent_id}" ]] || { echo "agent not in inventory"; exit 1; }

echo "==> Samples per metric for host ${host} (agent ${agent_id})"
ch "SELECT s.metric_name, count() AS samples, uniqExact(s.series_id) AS series
    FROM metric_samples s
    WHERE s.series_id IN (SELECT series_id FROM metric_series WHERE labels['hostlight.agent.id'] = '${agent_id}')
    GROUP BY s.metric_name ORDER BY s.metric_name FORMAT PrettyCompactMonoBlock"

missing=0
for m in system.cpu.utilization system.cpu.time system.cpu.load_average.1m system.cpu.load_average.5m system.cpu.load_average.15m \
  system.memory.usage system.memory.limit system.paging.usage system.filesystem.usage system.filesystem.utilization \
  system.disk.io system.disk.operations system.network.io system.network.packets system.uptime \
  hostlight.agent.memory.rss hostlight.agent.export.points; do
  n="$(ch "SELECT count() FROM metric_samples WHERE metric_name = '${m}' AND series_id IN (SELECT series_id FROM metric_series WHERE labels['hostlight.agent.id'] = '${agent_id}')")"
  if [[ "${n}" -lt 1 ]]; then echo "MISSING: ${m}"; missing=1; fi
done

dupes="$(ch "SELECT count() FROM (SELECT series_id, ts, count() c FROM metric_samples GROUP BY series_id, ts HAVING c > 1)")"
echo "Duplicate (series, timestamp) pairs: ${dupes}"

# ADR-015: no unstable attributes (OS release, kernel, agent version) in series labels.
unstable="$(ch "SELECT count() FROM metric_series WHERE hasAny(mapKeys(labels), ['os.version','os.description','host.kernel','service.version','hostlight.agent.version'])")"
echo "Series with unstable identity labels: ${unstable}"

echo "==> Query API"
api "${base}/api/v1/hosts" | python3 -c "import json,sys; d=json.load(sys.stdin); h=[x for x in d['hosts'] if x['host_name']=='${host}'][0]; print('status', h['status'], 'cpu', h['summary']['cpu_utilization'], 'mem', h['summary']['memory_utilization']); assert h['status']=='online' and h['summary']['cpu_utilization'] is not None"
for r in 15m 1h 6h 24h 7d; do
  api "${base}/api/v1/hosts/${agent_id}/timeseries?metric=system.network.io&group_by=network.io.direction&range=${r}" \
    | python3 -c "import json,sys; d=json.load(sys.stdin); n=sum(v is not None for s in d['series'] for v in s['values']); print('${r}: step', d['step_seconds'], 's, points with data', n); assert n>0"
done

echo "==> Logs API"
api "${base}/api/v1/logs?q=e2e-log&range=15m&limit=5" | python3 -c "import json,sys; d=json.load(sys.stdin); r=d['records']; print(len(r), 'records, newest:', r[0]['body'] if r else None); assert r and r[0]['host_name']=='${host}' and r[0]['source'].endswith('.log')"
api "${base}/api/v1/logs/histogram?q=e2e-log&range=15m" | python3 -c "import json,sys; d=json.load(sys.stdin); print('histogram total', d['total'], 'levels', sorted(d['counts'])); assert d['total']>0 and 'error' in d['counts']"
if [[ ${journald} == 1 ]]; then
  api "${base}/api/v1/logs?q=e2e%20journald%20marker&range=15m" | python3 -c "import json,sys; r=json.load(sys.stdin)['records']; print('journald record:', r[0]['service'], r[0]['level'], r[0]['attributes'].get('hostlight.log.source')); assert r[0]['service']=='hostlight-e2e' and r[0]['level']=='error'"
fi

echo "==> UI against the live agent"
ui live

echo "==> Failure: ClickHouse stopped"
dc stop clickhouse >/dev/null
code="$(curl -s -b "${jar}" -o /dev/null -w '%{http_code}' "${base}/api/v1/hosts/${agent_id}/timeseries?metric=system.cpu.utilization&range=1h")"
echo "timeseries while ClickHouse is down: HTTP ${code}"
[[ "${code}" == "503" ]] || { echo "expected 503"; exit 1; }
code="$(curl -s -b "${jar}" -o /dev/null -w '%{http_code}' "${base}/api/v1/logs?range=15m")"
echo "log search while ClickHouse is down: HTTP ${code}"
[[ "${code}" == "503" ]] || { echo "expected 503"; exit 1; }
api "${base}/api/v1/hosts" | python3 -c "import json,sys; d=json.load(sys.stdin); print('hosts while ClickHouse is down: metrics_available', d['metrics_available'], len(d['hosts']), 'hosts'); assert not d['metrics_available'] and d['hosts']"
ui clickhouse-down
dc start clickhouse >/dev/null
wait_ready
sleep 15
api "${base}/api/v1/hosts/${agent_id}/timeseries?metric=system.cpu.utilization&range=15m" >/dev/null && echo "recovered: chart queries answer 200 again"

echo "==> Failure: PostgreSQL stopped"
dc stop postgres >/dev/null
# With a valid session cookie the answer must be 503 (retry later), not 401 (sign in again).
out="$(curl -s -b "${jar}" -o /dev/null -w '%{http_code} %{time_total}' --max-time 90 "${base}/api/v1/hosts" || true)"
code="${out%% *}"; secs="${out##* }"
echo "host list while PostgreSQL is down: HTTP ${code} after ${secs}s"
[[ "${code}" == "503" ]] || { echo "expected 503"; exit 1; }
dc start postgres >/dev/null
wait_ready
api "${base}/api/v1/hosts" >/dev/null && echo "recovered: host list answers 200 again (same session)"

echo "==> Logs: every line written arrived exactly once"
touch "${logdir}/stop"; wait "${writer_pid}"; writer_pid=""
written="$(cat "${logdir}/lines.count")"
stored=0; distinct=0
for _ in $(seq 1 60); do
  read -r stored distinct < <(ch "SELECT count(), uniqExact(body) FROM logs WHERE body LIKE '%e2e-log %' FORMAT TSV")
  [[ "${distinct}" -ge "${written}" ]] && break
  sleep 2
done
echo "log lines written ${written}, stored ${stored}, distinct ${distinct} (across an agent restart, a rotation and a ClickHouse outage)"
log_ok=1
[[ "${stored}" -eq "${written}" && "${distinct}" -eq "${written}" ]] || log_ok=0
ch "SELECT severity_text, count() FROM logs WHERE body LIKE '%e2e-log %' GROUP BY 1 ORDER BY 1 FORMAT PrettyCompactMonoBlock"
grep -E "spool|journal|log file" "${work}/agent.log" | tail -n 8 || true

echo "==> Resource usage"
docker stats --no-stream --format 'table {{.Name}}\t{{.CPUPerc}}\t{{.MemUsage}}'
ps -o rss=,pcpu=,etime= -p "${agent_pid}" | awk '{printf "agent: RSS %.1f MiB, CPU %s%% (lifetime average), up %s\n", $1/1024, $2, $3}'

kill -TERM "${agent_pid}"
wait "${agent_pid}" || { echo "agent exited with an error"; cat "${work}/agent.log"; exit 1; }
agent_pid=""
tail -n 5 "${work}/agent.log"

echo "==> Alerting: the stopped agent raises \"Host not reporting\""
# Lower the seeded rule to 60 s so the check does not wait the default 5 minutes.
rule_id="$(api "${base}/api/v1/alerts/rules" | python3 -c "import json,sys; print([r['id'] for r in json.load(sys.stdin)['rules'] if r['signal']=='host_offline'][0])")"
api -X PUT -H 'X-Hostlight-Client: e2e' -H 'Content-Type: application/json' \
  -d '{"name":"Host not reporting","signal":"host_offline","severity":"critical","threshold":60,"for_seconds":0}' \
  "${base}/api/v1/alerts/rules/${rule_id}" >/dev/null
offline=""
for _ in $(seq 1 40); do
  offline="$(api "${base}/api/v1/alerts/active" | python3 -c "import json,sys; a=[x for x in json.load(sys.stdin)['alerts'] if x['signal']=='host_offline' and x['state']=='firing' and x['host_name']=='${host}']; print(a[0]['value'] if a else '')")"
  [[ -n "${offline}" ]] && break
  sleep 5
done
[[ -n "${offline}" ]] || { echo "host-offline alert did not fire"; exit 1; }
echo "host-offline alert firing: no data for ${offline} s"
delivered=""
for _ in $(seq 1 12); do
  delivered="$(curl -fsS http://127.0.0.1:9099/requests | python3 -c "import json,sys; r=[json.loads(x['body']) for x in json.load(sys.stdin)]; print('yes' if any(b.get('status')=='firing' and b.get('rule_name')=='Host not reporting' and b.get('host_name')=='${host}' for b in r) else '')")"
  [[ -n "${delivered}" ]] && break
  sleep 5
done
[[ -n "${delivered}" ]] || { echo "host-offline notification not delivered to the webhook"; exit 1; }
echo "host-offline notification delivered to the webhook"
curl -fsS http://127.0.0.1:8025/api/v1/messages | python3 -c "import json,sys; print('emails received:'); [print('  ', m['Subject']) for m in json.load(sys.stdin)['messages']]"

echo "==> Agent inventory (PostgreSQL)"
dc exec -T server /app/hostlight-server agents list
heartbeat="$(dc exec -T postgres psql -U hostlight -d hostlight -Atc "SELECT count(*) FROM agents WHERE host_name = '${host}' AND last_heartbeat_at IS NOT NULL AND revoked_at IS NULL")"

if [[ "${missing}" -ne 0 || "${dupes}" -ne 0 || "${heartbeat}" -ne 1 || "${unstable}" -ne 0 || "${log_ok}" -ne 1 ]]; then
  echo "E2E FAILED (missing=${missing} dupes=${dupes} heartbeat_rows=${heartbeat} unstable_labels=${unstable} logs_exact=${log_ok})"
  exit 1
fi
echo "E2E PASSED"
