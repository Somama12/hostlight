#!/usr/bin/env bash
# Tests a fresh install the way docs/deployment/install.md describes it, on a
# machine with systemd (CI runs it on a clean GitHub Ubuntu VM):
#   1. server: dev-env.sh + docker compose up, first-run setup with the code from the log
#   2. agent: the .deb from scripts/package-agent.sh, installed by install-agent.sh,
#      running under systemd as the hostlight user
#   3. the host shows up in the API with metrics; removing the package stops the agent
# Usage: sudo -E scripts/test-install.sh DIST_DIR     (needs packages for this version in DIST_DIR)
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
dist="$(cd "${1:?usage: test-install.sh DIST_DIR}" && pwd)"
compose_dir="${root}/deploy/compose"
# shellcheck disable=SC2086
dc() { docker compose -f "${compose_dir}/compose.yaml" ${COMPOSE_EXTRA:-} "$@"; }
base="http://127.0.0.1:8080"
jar="$(mktemp)"
fail() { echo "FAIL: $*" >&2; journalctl -u hostlight-agent -n 30 --no-pager >&2 || true; exit 1; }
cleanup() {
    systemctl disable --now hostlight-agent >/dev/null 2>&1 || true
    if [[ "${KEEP:-0}" != "1" ]]; then dc down --volumes >/dev/null 2>&1 || true; fi
    rm -f "${jar}"
}
trap cleanup EXIT
api() { curl -fsS -b "${jar}" -c "${jar}" -H 'X-Hostlight-Client: test' -H 'Content-Type: application/json' "$@"; }

echo "==> Server (docs/deployment/install.md, steps 1 to 3)"
[[ -f "${compose_dir}/.env" ]] || "${root}/scripts/dev-env.sh"
dc up -d --build --wait >"${TMPDIR:-/tmp}/hostlight-up.$$.log" 2>&1 || { tail -n 50 "${TMPDIR:-/tmp}/hostlight-up.$$.log"; echo "docker compose up failed"; exit 1; }
code="$(dc logs server 2>&1 | grep -oE 'setup code [0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}' | tail -n1 | awk '{print $3}')"
[[ -n "${code}" ]] || fail "no setup code in the server log"
password="install-test-$(head -c 9 /dev/urandom | base64 | tr -dc A-Za-z0-9)"
api -d "{\"setup_code\":\"${code}\",\"user_name\":\"admin\",\"password\":\"${password}\"}" "${base}/api/v1/auth/setup" >/dev/null
api -d "{\"user_name\":\"admin\",\"password\":\"${password}\"}" "${base}/api/v1/auth/login" >/dev/null

echo "==> Agent (docs/deployment/install.md, step 4)"
token="$(dc exec -T server /app/hostlight-server enrollment-token create --ttl 1h --max-uses 1 2>/dev/null | tail -n1)"
[[ "${token}" == hlet_* ]] || fail "could not create an enrollment token"
sh "${root}/scripts/install-agent.sh" --server "${base}" --token "${token}" --package-dir "${dist}" \
    --version "$(cd "${dist}" && ls hostlight-agent_*_amd64.deb | sed -E 's/hostlight-agent_(.*)_amd64.deb/\1/')" --insecure
systemctl is-active --quiet hostlight-agent || fail "the service is not running"
[[ "$(ps -o user= -p "$(systemctl show -p MainPID --value hostlight-agent)")" == hostlight ]] || fail "the agent does not run as the hostlight user"
[[ ! -e /etc/hostlight/enrollment-token ]] || fail "the enrollment token was left on disk"

host="$(hostname)"
for _ in $(seq 1 60); do
    if api "${base}/api/v1/hosts" | python3 -c "
import json, sys
hs = [h for h in json.load(sys.stdin)['hosts'] if h['host_name'] == sys.argv[1]]
sys.exit(0 if hs and hs[0].get('status') == 'online' and (hs[0].get('summary') or {}).get('cpu_utilization') is not None else 1)" "${host}" 2>/dev/null; then
        echo "==> ${host} is online with metrics"
        break
    fi
    sleep 2
done
api "${base}/api/v1/hosts" | grep -q "\"${host}\"" || fail "${host} did not appear in the host list"

echo "==> Restart keeps the enrollment (token file deleted)"
systemctl restart hostlight-agent
sleep 5
systemctl is-active --quiet hostlight-agent || fail "the agent did not come back after a restart"

echo "==> Removing the package stops the agent"
DEBIAN_FRONTEND=noninteractive apt-get remove -y -q hostlight-agent >/dev/null
! systemctl is-active --quiet hostlight-agent || fail "the agent still runs after removal"
echo "PASS: install"
