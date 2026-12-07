#!/usr/bin/env bash
# Installs a PUBLISHED release exactly as the README tells external users to,
# with no GitHub credentials, and measures the time from the first command to
# the first metrics on the dashboard. Run it on a clean machine with systemd
# after the release is published and the repository and image are public
# (Actions > Public install check). It removes everything again at the end.
#
# Usage: sudo scripts/test-public-install.sh VERSION
#   ARTIFACT_DIR=dir   before publishing: take the release files from dir (downloaded
#                      from the draft) instead of the release URLs; everything else,
#                      including the scripts and the image, still comes from public URLs
#   REMOVE_DOCKER=1    uninstall Docker first, so the installer has to install it
set -euo pipefail

version="${1:?usage: test-public-install.sh VERSION}"
version="${version#v}"
raw="https://raw.githubusercontent.com/Somama12/hostlight/v${version}/scripts"
base="http://127.0.0.1:8080"
work="$(mktemp -d)"
jar="${work}/cookies"
trap 'systemctl disable --now hostlight-agent >/dev/null 2>&1 || true; hostlight uninstall --purge --yes >/dev/null 2>&1 || true; rm -rf "${work}"' EXIT
api() { curl -fsS -b "${jar}" -c "${jar}" -H 'X-Hostlight-Client: test' -H 'Content-Type: application/json' "$@"; }
# No credentials of any kind: a clean Docker config and no GitHub token.
export DOCKER_CONFIG="${work}/docker"; mkdir -p "${DOCKER_CONFIG}"
unset GH_TOKEN GITHUB_TOKEN

server_args=(); agent_args=()
if [[ -n "${ARTIFACT_DIR:-}" ]]; then
    (cd "${ARTIFACT_DIR}" && sha256sum -c SHA256SUMS)
    server_args=(--artifact-dir "${ARTIFACT_DIR}"); agent_args=(--package-dir "${ARTIFACT_DIR}")
fi
if [[ "${REMOVE_DOCKER:-0}" == 1 ]]; then
    echo "==> Removing Docker, so the installer has to install it"
    systemctl stop docker.socket docker containerd >/dev/null 2>&1 || true
    DEBIAN_FRONTEND=noninteractive apt-get purge -y -q 'docker-ce*' docker-buildx-plugin docker-compose-plugin containerd.io 'moby-*' >/dev/null 2>&1 || true
    rm -rf /var/lib/docker /var/lib/containerd /etc/docker
    ! command -v docker >/dev/null 2>&1 || { echo "FAIL: could not remove Docker"; exit 1; }
fi
source_note="the published release"; [[ -z "${ARTIFACT_DIR:-}" ]] || source_note="the draft release, downloaded beforehand"
docker_note="Docker was already installed on this runner"
[[ "${REMOVE_DOCKER:-0}" != 1 ]] || docker_note="the installer installed Docker"

t0=$(date +%s)
echo "==> curl -fsSL ${raw}/install-server.sh | sudo bash -s -- ${server_args[*]}"
curl -fsSL "${raw}/install-server.sh" | bash -s -- "${server_args[@]}" | tee "${work}/install.log"
t_install=$(( $(date +%s) - t0 ))

code="$(grep -oE '[0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}' "${work}/install.log" | tail -n1)"
password="public-test-$(head -c 12 /dev/urandom | base64 | tr -dc A-Za-z0-9)"
api -d "{\"setup_code\":\"${code}\",\"user_name\":\"admin\",\"password\":\"${password}\"}" "${base}/api/v1/auth/setup" >/dev/null
api -d "{\"user_name\":\"admin\",\"password\":\"${password}\"}" "${base}/api/v1/auth/login" >/dev/null
reported="$(api "${base}/api/v1/version" | python3 -c 'import json,sys; print(json.load(sys.stdin)["version"])')"
[[ "${reported}" == "${version}" ]] || { echo "FAIL: server reports ${reported}"; exit 1; }
token="$(api -d '{"ttl_hours":1,"max_uses":1}' "${base}/api/v1/enrollment-tokens" | python3 -c 'import json,sys; print(json.load(sys.stdin)["token"])')"

echo "==> curl -fsSL ${raw}/install-agent.sh | sudo sh -s -- --server ${base} --token hlet_... --insecure"
curl -fsSL "${raw}/install-agent.sh" | sh -s -- --server "${base}" --token "${token}" --insecure "${agent_args[@]}"
for _ in $(seq 1 120); do
    if api "${base}/api/v1/hosts" | python3 -c "
import json, sys
hs = [h for h in json.load(sys.stdin)['hosts'] if h['host_name'] == sys.argv[1]]
sys.exit(0 if hs and hs[0]['status'] == 'online' and (hs[0].get('summary') or {}).get('cpu_utilization') is not None else 1)" "$(hostname)"; then
        t_metrics=$(( $(date +%s) - t0 ))
        echo "PASS: public install of ${version}: server installed in ${t_install} s, first metrics after ${t_metrics} s (${docker_note})"
        # shellcheck disable=SC1091
        [[ -z "${REPORT:-}" ]] || printf '### Public install of %s on %s\n\nServer installed in **%s s**; first metrics on the dashboard **%s s** after the first command (%s; release files from %s).\n' \
            "${version}" "$(. /etc/os-release; echo "${PRETTY_NAME}")" "${t_install}" "${t_metrics}" "${docker_note}" "${source_note}" >>"${REPORT}"
        exit 0
    fi
    sleep 1
done
echo "FAIL: no metrics within 120 s of the agent install"
exit 1
