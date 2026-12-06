#!/usr/bin/env bash
# End-to-end test of scripts/backup.sh and scripts/restore.sh: builds a stack with
# an admin, an encrypted webhook channel, enrolled hosts, metrics and logs; backs
# it up; destroys every volume; starts an empty stack; restores; and checks that
# sign-in, the channel (decrypted with the same key), hosts, metrics and logs are
# all back, with identical row counts.
# Usage: scripts/test-backup-restore.sh      (COMPOSE_EXTRA as for e2e.sh)
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
compose_dir="${root}/deploy/compose"
# shellcheck disable=SC2086
dc() { docker compose -f "${compose_dir}/compose.yaml" ${COMPOSE_EXTRA:-} "$@"; }
work="$(mktemp -d)"
base="http://127.0.0.1:8080"
cleanup() {
    if [[ "${KEEP:-0}" != "1" ]]; then dc down --volumes >/dev/null 2>&1 || true; fi
    rm -rf "${work}"
}
trap cleanup EXIT
fail() { echo "FAIL: $*" >&2; exit 1; }

[[ -f "${compose_dir}/.env" ]] || "${root}/scripts/dev-env.sh"
set -a
# shellcheck disable=SC1091
source "${compose_dir}/.env"
set +a
ch() { dc exec -T clickhouse clickhouse-client --user hostlight --password "${CLICKHOUSE_PASSWORD}" --database hostlight --query "$1"; }
wait_ready() { for _ in $(seq 1 120); do curl -fs -o /dev/null "${base}/readyz" && return 0; sleep 1; done; fail "server not ready"; }
api() { curl -fsS -b "${work}/jar" -c "${work}/jar" -H 'X-Hostlight-Client: test' -H 'Content-Type: application/json' "$@"; }

echo "==> Fresh stack"
dc down --volumes >/dev/null 2>&1 || true
dc up -d --build --wait >"${TMPDIR:-/tmp}/hostlight-up.$$.log" 2>&1 || { tail -n 50 "${TMPDIR:-/tmp}/hostlight-up.$$.log"; echo "docker compose up failed"; exit 1; }
wait_ready
code="$(dc logs server 2>&1 | grep -oE 'setup code [0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}' | tail -n1 | awk '{print $3}')"
password="backup-test-$(head -c 9 /dev/urandom | base64 | tr -dc A-Za-z0-9)"
api -d "{\"setup_code\":\"${code}\",\"user_name\":\"admin\",\"password\":\"${password}\"}" "${base}/api/v1/auth/setup" >/dev/null
api -d "{\"user_name\":\"admin\",\"password\":\"${password}\"}" "${base}/api/v1/auth/login" >/dev/null
api -d '{"name":"Ops hook","type":"webhook","url":"https://hooks.example.com/hostlight/secret-path","secret":"s3cret"}' "${base}/api/v1/alerts/channels" >/dev/null

echo "==> Data: 3 simulated hosts, metrics and logs"
(cd "${root}/bench/loadgen" && CGO_ENABLED=0 go build -o "${work}/loadgen" .)
token="$(dc exec -T server /app/hostlight-server enrollment-token create --ttl 30m --max-uses 3 2>/dev/null | tail -n1)"
"${work}/loadgen" enroll -server "${base}" -token "${token}" -hosts 3 -out "${work}/keys.json"
"${work}/loadgen" metrics -url "${base}/v1/metrics" -keys "${work}/keys.json" -hosts 3 -series 60 -interval 2s -duration 20s -out "${work}/m.json"
"${work}/loadgen" logs -url "${base}/v1/logs" -keys "${work}/keys.json" -hosts 3 -rate 300 -batch 50 -duration 10s -out "${work}/l.json"
sleep 2
before_samples="$(ch "SELECT count() FROM metric_samples")"
before_logs="$(ch "SELECT count() FROM logs")"
before_hosts="$(api "${base}/api/v1/hosts" | python3 -c 'import json,sys; print(len(json.load(sys.stdin)["hosts"]))')"
echo "before: ${before_samples} samples, ${before_logs} log records, ${before_hosts} hosts"
[[ "${before_samples}" -gt 0 && "${before_logs}" -gt 0 && "${before_hosts}" -eq 3 ]] || fail "test data was not stored"

echo "==> Backup"
"${root}/scripts/backup.sh" "${work}/backup"
[[ "$(stat -c %a "${work}/backup/env")" == 600 ]] || fail "env file in the backup is not mode 0600"

echo "==> Destroy every volume, start an empty stack"
dc down --volumes >/dev/null 2>&1
dc up -d --wait >"${TMPDIR:-/tmp}/hostlight-up.$$.log" 2>&1 || { tail -n 50 "${TMPDIR:-/tmp}/hostlight-up.$$.log"; echo "docker compose up failed"; exit 1; }
wait_ready
[[ "$(ch "SELECT count() FROM metric_samples")" == 0 ]] || fail "new stack is not empty"

echo "==> Restore"
"${root}/scripts/restore.sh" "${work}/backup" --yes
rm -f "${work}/jar"
api -d "{\"user_name\":\"admin\",\"password\":\"${password}\"}" "${base}/api/v1/auth/login" >/dev/null || fail "admin cannot sign in after restore"
after_samples="$(ch "SELECT count() FROM metric_samples")"
after_logs="$(ch "SELECT count() FROM logs")"
after_hosts="$(api "${base}/api/v1/hosts" | python3 -c 'import json,sys; print(len(json.load(sys.stdin)["hosts"]))')"
echo "after:  ${after_samples} samples, ${after_logs} log records, ${after_hosts} hosts"
[[ "${after_samples}" == "${before_samples}" ]] || fail "metric samples differ"
[[ "${after_logs}" == "${before_logs}" ]] || fail "log records differ"
[[ "${after_hosts}" == "${before_hosts}" ]] || fail "hosts differ"
api "${base}/api/v1/alerts/channels" | python3 -c '
import json, sys
ch = [c for c in json.load(sys.stdin)["channels"] if c["name"] == "Ops hook"]
assert ch and ch[0]["url_hint"] == "https://hooks.example.com/…" and ch[0]["has_secret"], ch
' || fail "the webhook channel did not decrypt after restore"
# An agent key from before the backup still works.
"${work}/loadgen" metrics -url "${base}/v1/metrics" -keys "${work}/keys.json" -hosts 3 -series 4 -interval 1s -duration 3s -out "${work}/m2.json"
python3 -c 'import json,sys; r=json.load(open(sys.argv[1])); assert r["acked"] > 0 and r["rejected"] == 0, r' "${work}/m2.json" || fail "agent keys do not work after restore"
echo "PASS: backup and restore"
