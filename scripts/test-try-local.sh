#!/usr/bin/env bash
# Checks the "try it locally" experience end to end: runs scripts/try-local.sh
# (or the PowerShell version with --pwsh), creates the administrator with the
# printed setup code, then waits for the demo host's metrics and the sample logs,
# runs the script again (must be a no-op), stops, starts and removes everything.
#
# Usage: scripts/test-try-local.sh [--pwsh] [--keep]
# Uses the released server image and agent unless HOSTLIGHT_SERVER_IMAGE /
# HOSTLIGHT_DOWNLOAD_URL point elsewhere.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
pwsh=false
keep=false
for a in "$@"; do
    case "${a}" in
        --pwsh) pwsh=true ;;
        --keep) keep=true ;;
        *) echo "unknown option ${a}" >&2; exit 2 ;;
    esac
done
export HOSTLIGHT_TRY_DIR="${HOSTLIGHT_TRY_DIR:-$(mktemp -d)/try}" NO_BROWSER=1
log="$(mktemp)"

try() {
    if [[ "${pwsh}" == true ]]; then
        # As in the README: the script text piped to Invoke-Expression, with this checkout's Compose file.
        HOSTLIGHT_TRY_COMPOSE="${root}/deploy/try/compose.yaml" HOSTLIGHT_TRY_COMMAND="${1:-start}" pwsh -NoProfile -Command "Get-Content '${root}/scripts/try-local.ps1' -Raw | Invoke-Expression"
    else
        bash "${root}/scripts/try-local.sh" "${1:-start}"
    fi
}
fail() { echo "FAIL: $*" >&2; exit 1; }
pass() { echo "PASS: $*"; }

cleanup() { [[ "${keep}" == true ]] || try remove >/dev/null 2>&1 || true; }
trap cleanup EXIT

start=$(date +%s)
try start | tee "${log}"
port="$(sed -n 's/^HOSTLIGHT_PORT=//p' "${HOSTLIGHT_TRY_DIR}/.env")"
base="http://127.0.0.1:${port}"
code="$(grep -oE '[0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}' "${log}" | head -n1)"
[[ -n "${code}" ]] || fail "no setup code in the output"
[[ "${code}" == "$(try setup-code | tr -d '\r')" ]] || fail "setup-code prints a different code"
pass "printed setup code ${code}, dashboard on ${base} after $(( $(date +%s) - start )) s"

jar="$(mktemp)"
H=(-H 'Content-Type: application/json' -H 'X-Hostlight-Client: test')
curl -fsS -c "${jar}" "${H[@]}" -X POST "${base}/api/v1/auth/setup" \
    -d "{\"setup_code\":\"${code}\",\"user_name\":\"admin\",\"password\":\"correct horse battery\"}" >/dev/null \
    || fail "setup with the printed code failed"
pass "administrator created with the printed setup code"

host_id=""
for _ in $(seq 1 60); do
    host_id="$(curl -fsS -b "${jar}" "${base}/api/v1/hosts" | jq -r '.hosts[] | select(.host_name == "docker-host" and .status == "online") | .id' || true)"
    [[ -n "${host_id}" ]] && break
    sleep 3
done
[[ -n "${host_id}" ]] || fail "the demo host did not come online"
pass "demo host online after $(( $(date +%s) - start )) s"

for _ in $(seq 1 40); do
    n="$(curl -fsS -b "${jar}" "${base}/api/v1/logs?q=service:checkout&range=15m" | jq '.records | length' || echo 0)"
    (( n > 0 )) && break
    sleep 3
done
(( n > 0 )) || fail "no sample logs arrived"
pass "sample logs searchable (${n} checkout records)"

try start >/dev/null
[[ "$(sed -n 's/^HOSTLIGHT_PORT=//p' "${HOSTLIGHT_TRY_DIR}/.env")" == "${port}" ]] || fail "running again changed the port"
curl -fsS -b "${jar}" "${base}/api/v1/hosts" >/dev/null || fail "running again ended the session or the server"
pass "running the command again keeps the server, port and session"

try stop >/dev/null
curl -fsS --max-time 3 "${base}/healthz" >/dev/null 2>&1 && fail "still answering after stop"
try start >/dev/null
curl -fsS -c "${jar}" "${H[@]}" -X POST "${base}/api/v1/auth/login" -d '{"user_name":"admin","password":"correct horse battery"}' >/dev/null \
    || fail "the administrator is gone after stop and start"
pass "stop and start keep the data"

if [[ "${keep}" != true ]]; then
    try remove >/dev/null
    [[ -z "$(docker volume ls -q --filter name=hostlight-try_)" ]] || fail "volumes left after remove"
    [[ ! -e "${HOSTLIGHT_TRY_DIR}/.env" ]] || fail "settings left after remove"
    pass "remove deletes the containers, volumes and settings"
fi
echo "ALL PASSED in $(( $(date +%s) - start )) s"
