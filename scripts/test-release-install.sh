#!/usr/bin/env bash
# shellcheck disable=SC2015  # 'check && check || fail' is intended: fail when any check fails
# End-to-end test of the release artifacts the way a user installs them, on a
# clean machine with systemd (the release workflow runs it on GitHub's Ubuntu
# VMs). Every step prints PASS or FAIL; the script stops at the first failure.
#
#   corrupted bundle and failed download are refused, nothing installed
#   fresh install with install-server.sh (optionally installing Docker first)
#   first admin from the setup code, dashboard served
#   invalid enrollment token refused, token never in the agent's journal
#   agent from install-agent.sh enrolls; first metrics and logs arrive
#   server outage: the agent keeps running and delivers once the server is back
#   Docker and service restarts keep everything (a stand-in for a reboot)
#   a second install is refused; backup; upgrade to a newer bundle keeps data;
#   rollback; downgrade refused; uninstall keeps data; reinstall reuses it;
#   uninstall --purge deletes it; a fresh install after that starts empty
#
# Usage: sudo -E scripts/test-release-install.sh DIST_DIR
#   DIST_DIR has hostlight-server_<v>.tar.gz, the agent packages and SHA256SUMS.
#   IMAGE_ARCHIVE=file   load the server image from `docker save` output (dry runs)
#   REMOVE_DOCKER=1      uninstall Docker first, so the installer has to install it
#   REPORT=file          append a Markdown summary (e.g. $GITHUB_STEP_SUMMARY)
#   GHCR_TOKEN=token     credentials for pulling a private image from ghcr.io (as GITHUB_ACTOR)
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
dist="$(cd "${1:?usage: test-release-install.sh DIST_DIR}" && pwd)"
version="$(cd "${dist}" && find . -maxdepth 1 -name 'hostlight-server_*.tar.gz' | sed -E 's|^\./hostlight-server_(.*)\.tar\.gz$|\1|' | head -n1)"
[[ -n "${version}" ]] || { echo "no hostlight-server_*.tar.gz in ${dist}"; exit 1; }
base="http://127.0.0.1:8080"
work="$(mktemp -d)"
jar="${work}/cookies"
report="${REPORT:-/dev/null}"
image_args=()
[[ -z "${IMAGE_ARCHIVE:-}" ]] || image_args=(--image-archive "${IMAGE_ARCHIVE}")
t0=$(date +%s)
if [[ -n "${GHCR_TOKEN:-}" ]]; then
    export DOCKER_CONFIG="${TMPDIR:-/tmp}/hostlight-test-docker"
    mkdir -p "${DOCKER_CONFIG}"; chmod 0700 "${DOCKER_CONFIG}"
    printf '{"auths":{"ghcr.io":{"auth":"%s"}}}\n' "$(printf '%s:%s' "${GITHUB_ACTOR:?}" "${GHCR_TOKEN}" | base64 -w0)" >"${DOCKER_CONFIG}/config.json"
fi
results=()

pass() { echo "PASS: $*"; results+=("| ✅ | $* |"); }
fail() {
    echo "FAIL: $*" >&2
    results+=("| ❌ | $* |")
    write_report
    { journalctl -u hostlight -n 40 --no-pager; journalctl -u hostlight-agent -n 20 --no-pager; hostlight logs --tail 60 server; } >&2 2>/dev/null || true
    exit 1
}
write_report() {
    {
        # shellcheck disable=SC1091
        echo "### Release install test: Hostlight ${version} on $(. /etc/os-release; echo "${PRETTY_NAME}") ($(uname -m))"
        echo
        echo "| | Check |"
        echo "|---|---|"
        printf '%s\n' "${results[@]}"
        echo
    } >>"${report}"
}
cleanup() {
    systemctl disable --now hostlight-agent >/dev/null 2>&1 || true
    [[ "${KEEP:-0}" == 1 ]] || hostlight uninstall --purge --yes >/dev/null 2>&1 || true
    rm -rf "${work}"
}
trap cleanup EXIT
api() { curl -fsS -b "${jar}" -c "${jar}" -H 'X-Hostlight-Client: test' -H 'Content-Type: application/json' "$@"; }
installer() { bash "${root}/scripts/install-server.sh" --version "${version}" "${image_args[@]}" "$@"; }
not_installed() { [[ ! -e /opt/hostlight && ! -e /usr/local/bin/hostlight && ! -e /etc/systemd/system/hostlight.service ]]; }
sign_in() { rm -f "${jar}"; api -d "{\"user_name\":\"admin\",\"password\":\"${password}\"}" "${base}/api/v1/auth/login" >/dev/null; }
host_json() { api "${base}/api/v1/hosts" | python3 -c "
import json, sys
hs = [h for h in json.load(sys.stdin)['hosts'] if h['host_name'] == sys.argv[1]]
print(json.dumps(hs[0]) if hs else '')" "$(hostname)"; }
host_online() { host_json | python3 -c "
import json, sys
t = sys.stdin.read().strip()
h = json.loads(t) if t else {}
sys.exit(0 if h.get('status') == 'online' and (h.get('summary') or {}).get('cpu_utilization') is not None else 1)"; }
wait_for() { # seconds description command...
    local n="$1" what="$2"; shift 2
    for _ in $(seq 1 "${n}"); do "$@" >/dev/null 2>&1 && return 0; sleep 1; done
    fail "${what} (waited ${n} s)"
}

echo "==> Hostlight ${version}, artifacts in ${dist}"
not_installed || { echo "Hostlight is already installed on this machine; use a clean one"; exit 1; }

# ---------------------------------------------------------------- refused artifacts
mkdir -p "${work}/bad"
cp "${dist}/SHA256SUMS" "${work}/bad/"
cp "${dist}/hostlight-server_${version}.tar.gz" "${work}/bad/"
printf 'x' | dd of="${work}/bad/hostlight-server_${version}.tar.gz" bs=1 seek=100 conv=notrunc status=none
if installer --artifact-dir "${work}/bad" >"${work}/bad.log" 2>&1; then fail "corrupted bundle was installed"; fi
grep -q "checksum mismatch" "${work}/bad.log" && not_installed || { cat "${work}/bad.log"; fail "corrupted bundle: no clear checksum error, or files left behind"; }
pass "Corrupted server bundle refused with a checksum error; nothing installed"

if installer --base-url "https://github.com/Somama12/hostlight/releases/download/v0.0.0-missing" >"${work}/dl.log" 2>&1; then fail "install from a missing release succeeded"; fi
grep -q "download failed" "${work}/dl.log" && not_installed || { cat "${work}/dl.log"; fail "failed download: no clear error, or files left behind"; }
pass "Failed download reported clearly; nothing installed"

# ---------------------------------------------------------------- fresh install
if [[ "${REMOVE_DOCKER:-0}" == 1 ]]; then
    echo "==> Removing Docker, so the installer has to install it"
    systemctl stop docker.socket docker containerd >/dev/null 2>&1 || true
    DEBIAN_FRONTEND=noninteractive apt-get purge -y -q 'docker-ce*' docker-buildx-plugin docker-compose-plugin containerd.io 'moby-*' >/dev/null 2>&1 || true
    rm -rf /var/lib/docker /var/lib/containerd /etc/docker
    ! command -v docker >/dev/null 2>&1 || fail "could not remove Docker for the test"
fi
start=$(date +%s)
installer --artifact-dir "${dist}" >"${work}/install.log" 2>&1 || { cat "${work}/install.log"; fail "fresh install failed"; }
cat "${work}/install.log"
install_s=$(( $(date +%s) - start ))
[[ "${REMOVE_DOCKER:-0}" != 1 ]] || { command -v docker >/dev/null && pass "Installer installed Docker $(docker version --format '{{.Server.Version}}') and the Compose plugin"; }
[[ "$(stat -c '%a %U' /etc/hostlight/server.env)" == "600 root" ]] || fail "server.env is not mode 0600 root"
for k in POSTGRES_PASSWORD CLICKHOUSE_PASSWORD HOSTLIGHT_SECRET_KEY; do
    v="$(grep "^${k}=" /etc/hostlight/server.env | cut -d= -f2-)"
    [[ ${#v} -ge 32 ]] || fail "${k} is missing or short"
    ! grep -qF "${v}" "${work}/install.log" || fail "${k} was printed by the installer"
done
systemctl is-enabled --quiet hostlight && systemctl is-enabled --quiet docker || fail "hostlight or docker is not enabled at boot"
hostlight status >/dev/null || fail "hostlight status reports a problem"
pass "Fresh install in ${install_s} s: random secrets in a 0600 file and never printed, services enabled at boot, status healthy"

# ---------------------------------------------------------------- first admin
code="$(grep -oE '[0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}' "${work}/install.log" | tail -n1)"
[[ -n "${code}" && "${code}" == "$(hostlight setup-code)" ]] || fail "the installer did not print the setup code"
password="release-test-$(head -c 12 /dev/urandom | base64 | tr -dc A-Za-z0-9)"
api -d "{\"setup_code\":\"${code}\",\"user_name\":\"admin\",\"password\":\"${password}\"}" "${base}/api/v1/auth/setup" >/dev/null || fail "admin setup failed"
sign_in || fail "admin sign-in failed"
grep -qi '<div id="root"' <<<"$(curl -fsS "${base}/")" || fail "the dashboard is not served at ${base}/"
reported="$(api "${base}/api/v1/version" | python3 -c 'import json,sys; print(json.load(sys.stdin)["version"])')"
[[ "${reported}" == "${version}" ]] || fail "server reports version ${reported}, expected ${version}"
pass "First admin created with the printed setup code; dashboard served; server reports version ${version}"

# ---------------------------------------------------------------- agent
token_for() { api -d '{"ttl_hours":1,"max_uses":1}' "${base}/api/v1/enrollment-tokens" | python3 -c 'import json,sys; print(json.load(sys.stdin)["token"])'; }
bad="hlet_$(head -c 24 /dev/urandom | base64 | tr -dc A-Za-z0-9)"
since="$(date '+%Y-%m-%d %H:%M:%S')"
if sh "${root}/scripts/install-agent.sh" --server "${base}" --insecure --package-dir "${dist}" --version "${version}" --token "${bad}" >"${work}/agent-bad.log" 2>&1; then
    fail "install-agent.sh accepted an invalid token"
fi
grep -q "rejected the enrollment token" "${work}/agent-bad.log" || { cat "${work}/agent-bad.log"; fail "invalid token: no clear error"; }
! systemctl is-active --quiet hostlight-agent || fail "the agent keeps running with an invalid token"
[[ ! -e /etc/hostlight/enrollment-token ]] || fail "the invalid token was left on disk"
! grep -qF "${bad}" <<<"$(journalctl --since "${since}" --no-pager 2>/dev/null)" || fail "the token appears in the system journal"
! grep -qF "${bad}" "${work}/agent-bad.log" || fail "install-agent.sh printed the token"
pass "Invalid enrollment token refused with a clear message; agent stopped; token not on disk, in the journal or in the output"

token="$(token_for)"
[[ "${token}" == hlet_* ]] || fail "could not create an enrollment token through the API"
since="$(date '+%Y-%m-%d %H:%M:%S')"
sh "${root}/scripts/install-agent.sh" --server "${base}" --insecure --package-dir "${dist}" --version "${version}" --token "${token}" >"${work}/agent.log" 2>&1 \
    || { cat "${work}/agent.log"; fail "agent install failed"; }
cat "${work}/agent.log"
[[ "$(ps -o user= -p "$(systemctl show -p MainPID --value hostlight-agent)")" == hostlight ]] || fail "the agent does not run as the hostlight user"
[[ ! -e /etc/hostlight/enrollment-token ]] || fail "the enrollment token was left on disk"
! grep -qF "${token}" <<<"$(journalctl --since "${since}" --no-pager 2>/dev/null)" || fail "the token appears in the system journal"
wait_for 120 "the host to appear online with metrics" host_online
first_metrics_s=$(( $(date +%s) - start ))
pass "Agent installed from its package, enrolled, runs as 'hostlight'; first metrics ${first_metrics_s} s after the server install started"

printf 'logs:\n  journald:\n    enabled: true\n' >>/etc/hostlight/agent.yaml
systemctl restart hostlight-agent
marker="release-test-$(date +%s)"
logs_found() { logger -t hostlight-release-test "${marker}"; api "${base}/api/v1/logs?q=${marker}&range=15m" | python3 -c 'import json,sys; sys.exit(0 if json.load(sys.stdin)["records"] else 1)'; }
wait_for 120 "a journald line to be searchable" logs_found
pass "Logs: a journald line from the host is searchable in Hostlight"

# ---------------------------------------------------------------- server outage
hostlight compose stop server >/dev/null 2>&1
sleep 45
systemctl is-active --quiet hostlight-agent || fail "the agent stopped during the server outage"
hostlight compose start server >/dev/null 2>&1
wait_for 120 "the server to come back" curl -fs "${base}/readyz"
sign_in || fail "sign-in after the outage failed"
back=$(date +%s)
fresh() { api "${base}/api/v1/hosts" | python3 -c "
import json, sys, datetime
hs = [h for h in json.load(sys.stdin)['hosts'] if h['host_name'] == sys.argv[1]]
t = hs[0].get('last_seen_at') if hs else None
ts = datetime.datetime.fromisoformat(t.replace('Z', '+00:00')).timestamp() if t else 0
sys.exit(0 if hs and hs[0]['status'] == 'online' and ts >= float(sys.argv[2]) else 1)" "$(hostname)" "${back}"; }
wait_for 120 "the host to report again after the outage" fresh
pass "Server outage (45 s): the agent kept running and reported again once the server was back"

# ---------------------------------------------------------------- restarts (stand-in for a reboot)
systemctl restart docker
wait_for 300 "the stack to come back after a Docker restart" curl -fs "${base}/readyz"
systemctl restart hostlight
wait_for 120 "the stack to come back after a service restart" curl -fs "${base}/readyz"
sign_in || fail "sign-in after restarts failed"
wait_for 120 "the host to be online after restarts" host_online
systemctl is-enabled --quiet hostlight && systemctl is-enabled --quiet docker && systemctl is-enabled --quiet hostlight-agent \
    || fail "a service is not enabled at boot"
pass "Docker and hostlight.service restarts: stack, account and host data come back; all three services enabled at boot (no real reboot)"

# ---------------------------------------------------------------- second install, backup
if installer --artifact-dir "${dist}" >"${work}/again.log" 2>&1; then fail "a second install ran over the existing one"; fi
grep -q "already installed" "${work}/again.log" || { cat "${work}/again.log"; fail "second install: no clear message"; }
hostlight status >/dev/null || fail "the refused second install broke the running one"
pass "Running the installer again is refused and leaves the installation untouched"

hostlight backup "${work}/backup" >/dev/null || fail "hostlight backup failed"
[[ -s "${work}/backup/postgres.dump" && -d "${work}/backup/clickhouse" && "$(stat -c %a "${work}/backup/env")" == 600 ]] || fail "backup is incomplete"
pass "hostlight backup writes PostgreSQL, ClickHouse and the 0600 settings file"

hostlight restore "${work}/backup" --yes >"${work}/restore.log" 2>&1 || { cat "${work}/restore.log"; fail "hostlight restore failed"; }
sign_in || fail "sign-in after restore failed"
[[ -n "$(host_json)" ]] || fail "the host is missing after restore"
wait_for 120 "the host to report again after restore" host_online
pass "hostlight restore brings back the backup; the account works and the agent keeps reporting"

# ---------------------------------------------------------------- upgrade, rollback
next="${version%%-*}"; next="${next%.*}.$(( ${next##*.} + 1 ))-upgradetest"
current_image="$(cat /opt/hostlight/current/IMAGE)"
docker tag "$(docker compose --project-name hostlight --env-file /etc/hostlight/server.env -f /opt/hostlight/current/compose.yaml images server -q | head -n1)" "hostlight-server:${next}"
mkdir -p "${work}/up"
(cd "${root}" && rm -rf "${work}/pkg" && mkdir -p "${work}/pkg" && cp -R scripts deploy LICENSE "${work}/pkg/" && cd "${work}/pkg" \
    && scripts/package-server.sh "${next}" "hostlight-server:${next}" >/dev/null && cp dist/* "${work}/up/")
samples_before="$(hostlight compose exec -T clickhouse clickhouse-client --user hostlight --password "$(grep '^CLICKHOUSE_PASSWORD=' /etc/hostlight/server.env | cut -d= -f2-)" --database hostlight --query 'SELECT count() FROM metric_samples')"
hostlight upgrade --version "${next}" --artifact-dir "${work}/up" --yes >"${work}/upgrade.log" 2>&1 || { cat "${work}/upgrade.log"; fail "upgrade failed"; }
cat "${work}/upgrade.log"
[[ "$(cat /opt/hostlight/current/VERSION)" == "${next}" ]] || fail "upgrade did not switch to ${next}"
compgen -G "/var/backups/hostlight/pre-upgrade-${version}-to-${next}-*" >/dev/null || fail "no pre-upgrade backup"
sign_in || fail "the admin password no longer works after the upgrade"
[[ -n "$(host_json)" ]] || fail "the host is gone after the upgrade"
samples_after="$(hostlight compose exec -T clickhouse clickhouse-client --user hostlight --password "$(grep '^CLICKHOUSE_PASSWORD=' /etc/hostlight/server.env | cut -d= -f2-)" --database hostlight --query 'SELECT count() FROM metric_samples')"
(( samples_after >= samples_before )) || fail "metric samples went from ${samples_before} to ${samples_after}"
pass "hostlight upgrade ${version} -> ${next} (same server image, new bundle): backup first, settings, account, host and ${samples_before}+ samples kept"

hostlight rollback --yes >/dev/null 2>&1 || fail "rollback failed"
[[ "$(cat /opt/hostlight/current/VERSION)" == "${version}" && "$(cat /opt/hostlight/current/IMAGE)" == "${current_image}" ]] || fail "rollback did not switch back"
sign_in && [[ -n "$(host_json)" ]] || fail "data missing after rollback"
pass "hostlight rollback returns to ${version} with data intact"

if hostlight upgrade --version 0.0.0-0 --yes >"${work}/down.log" 2>&1; then fail "a downgrade was accepted"; fi
grep -q "Downgrades are not supported" "${work}/down.log" || { cat "${work}/down.log"; fail "downgrade: no clear message"; }
pass "Downgrades are refused with an explanation"

# ---------------------------------------------------------------- uninstall, reinstall
hostlight uninstall --yes >"${work}/uninstall.log" 2>&1 || { cat "${work}/uninstall.log"; fail "uninstall failed"; }
not_installed || fail "uninstall left program files or the unit behind"
docker volume inspect hostlight_postgres-data hostlight_clickhouse-data >/dev/null 2>&1 && [[ -f /etc/hostlight/server.env ]] || fail "uninstall did not keep the data"
! curl -fs "${base}/readyz" >/dev/null 2>&1 || fail "the server still answers after uninstall"
pass "hostlight uninstall removes the service, containers and files, and keeps the data volumes and settings"

installer --artifact-dir "${dist}" >"${work}/reinstall.log" 2>&1 || { cat "${work}/reinstall.log"; fail "reinstall failed"; }
grep -q "reused" "${work}/reinstall.log" || fail "reinstall did not say it reuses the data"
sign_in || fail "the admin account is gone after reinstalling"
wait_for 120 "the host to be online after reinstalling" host_online
pass "Reinstalling after uninstall reuses settings and data: same admin, same host, agent reconnects"

hostlight uninstall --purge --yes >/dev/null 2>&1 || fail "uninstall --purge failed"
not_installed && [[ ! -e /etc/hostlight/server.env ]] || fail "purge left files behind"
! docker volume inspect hostlight_postgres-data >/dev/null 2>&1 || fail "purge left the data volumes"
pass "hostlight uninstall --purge deletes the data volumes and settings"

installer --artifact-dir "${dist}" >"${work}/fresh.log" 2>&1 || { cat "${work}/fresh.log"; fail "install after purge failed"; }
grep -qE '[0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}' "${work}/fresh.log" || fail "a fresh install after purge did not ask for a new admin"
pass "Installing after a purge starts empty with a new setup code"

echo
echo "All checks passed in $(( $(date +%s) - t0 )) s. Time from starting the server install to the first metrics: ${first_metrics_s} s."
results+=("| ⏱ | From starting install-server.sh to the first metrics on the dashboard: **${first_metrics_s} s** (server install ${install_s} s) |")
write_report
