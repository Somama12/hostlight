#!/usr/bin/env bash
# Runs install-agent.sh inside clean containers of several distributions against
# a local stack: package (deb, rpm or tarball) installs, the config and token are
# written with the right owners and modes, the agent enrolls when started as the
# hostlight user, keeps working after the token file is deleted, and an upgrade
# keeps the configuration. Containers have no systemd: test-install.sh covers that.
# Usage: scripts/test-install-distros.sh DIST_DIR   (DISTROS="ubuntu:24.04 debian:12 ...")
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
dist="$(cd "${1:?usage: test-install-distros.sh DIST_DIR}" && pwd)"
distros="${DISTROS:-ubuntu:24.04 ubuntu:22.04 debian:12 rockylinux:9 archlinux:latest}"
compose_dir="${root}/deploy/compose"
# shellcheck disable=SC2086
dc() { docker compose -f "${compose_dir}/compose.yaml" ${COMPOSE_EXTRA:-} "$@"; }
version="$(cd "${dist}" && ls hostlight-agent_*_amd64.deb | sed -E 's/hostlight-agent_(.*)_amd64.deb/\1/')"
inner="$(mktemp)"
cleanup() {
    rm -f "${inner}"
    if [[ "${KEEP:-0}" != "1" ]]; then dc down --volumes >/dev/null 2>&1 || true; fi
}
trap cleanup EXIT

cat >"${inner}" <<'INNER'
set -eu
[ -s /etc/machine-id ] || cat /proc/sys/kernel/random/uuid | tr -d - >/etc/machine-id
sh /src/install-agent.sh --server http://127.0.0.1:8080 --token "${TOKEN}" --package-dir /dist --version "${VERSION}" --insecure --no-start >/dev/null
grep -q '^server_url: http://127.0.0.1:8080' /etc/hostlight/agent.yaml
[ "$(stat -c '%U:%G %a' /etc/hostlight)" = "root:hostlight 750" ]
[ "$(stat -c '%U:%G %a' /etc/hostlight/agent.yaml)" = "root:hostlight 640" ]
[ "$(stat -c '%U:%G %a' /etc/hostlight/enrollment-token)" = "root:hostlight 640" ]
[ "$(stat -c '%U:%G %a' /var/lib/hostlight)" = "hostlight:hostlight 700" ]
run() { setpriv --reuid=hostlight --regid=hostlight --init-groups timeout "$1" hostlight-agent run -config /etc/hostlight/agent.yaml >/tmp/agent.log 2>&1 || true; }
run 8
[ -s /var/lib/hostlight/credentials.json ] || { cat /tmp/agent.log; echo "did not enroll"; exit 1; }
rm -f /etc/hostlight/enrollment-token
run 5
if grep -qi '"level":"ERROR"\|level=ERROR' /tmp/agent.log; then cat /tmp/agent.log; echo "errors after restart"; exit 1; fi
sh /src/install-agent.sh --server http://127.0.0.1:8080 --package-dir /dist --version "${VERSION}" --insecure --no-start >/dev/null
grep -q '^server_url: http://127.0.0.1:8080' /etc/hostlight/agent.yaml
echo "PASS $(. /etc/os-release; echo "${PRETTY_NAME}"): $(hostlight-agent version)"
INNER

[[ -f "${compose_dir}/.env" ]] || "${root}/scripts/dev-env.sh"
dc up -d --build --wait >"${TMPDIR:-/tmp}/hostlight-up.$$.log" 2>&1 || { tail -n 50 "${TMPDIR:-/tmp}/hostlight-up.$$.log"; echo "docker compose up failed"; exit 1; }
count=$(wc -w <<<"${distros}")
token="$(dc exec -T server /app/hostlight-server enrollment-token create --ttl 1h --max-uses "${count}" 2>/dev/null | tail -n1)"
[[ "${token}" == hlet_* ]] || { echo "could not create an enrollment token"; exit 1; }
failed=0
for image in ${distros}; do
    echo "==> ${image}"
    docker run --rm --network host -e TOKEN="${token}" -e VERSION="${version}" \
        -v "${dist}:/dist:ro" -v "${root}/scripts:/src:ro" -v "${inner}:/t.sh:ro" "${image}" sh /t.sh || failed=1
done
exit "${failed}"
