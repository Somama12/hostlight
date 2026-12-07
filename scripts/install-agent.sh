#!/bin/sh
# Installs the Hostlight agent on a Linux host, enrolls it and starts it under systemd.
#
# The dashboard (Hosts > Add host) shows the exact command for your server, e.g.:
#   curl -fsSL https://raw.githubusercontent.com/Somama12/hostlight/v0.1.0/scripts/install-agent.sh | \
#     sudo sh -s -- --server https://hostlight.example.com --token hlet_...
#
# Options:
#   --server URL        Hostlight server URL (required)
#   --token TOKEN       enrollment token (required on first install; or HOSTLIGHT_ENROLLMENT_TOKEN)
#   --version V         agent version (default: the version this script was released with)
#   --package-dir DIR   install from local packages (scripts/package-agent.sh output)
#   --base-url URL      download location (default: the GitHub release of --version)
#   --insecure          allow an http:// server URL (local testing only)
#   --no-start          install and configure, but do not start the service
#   --skip-server-check do not check that the server answers before installing
#
# Picks the .deb (Debian, Ubuntu), .rpm (RHEL, Fedora, Rocky, Alma, SUSE) or the
# tarball (other distributions), verifies it against SHA256SUMS, writes
# /etc/hostlight/agent.yaml and the token file, then enables the service and
# waits until the agent has enrolled. The token is never printed or logged; the
# token file is deleted once the agent has its own key.
set -eu

VERSION="0.1.0"
server=""
token="${HOSTLIGHT_ENROLLMENT_TOKEN:-}"
pkg_dir=""
base_url=""
insecure=false
start=true
check_server=true

die() { echo "install-agent: $*" >&2; exit 1; }
say() { echo "==> $*"; }

while [ $# -gt 0 ]; do
    case "$1" in
        --server) server="${2:-}"; shift 2 ;;
        --token) token="${2:-}"; shift 2 ;;
        --version) VERSION="${2#v}"; shift 2 ;;
        --package-dir) pkg_dir="${2:-}"; shift 2 ;;
        --base-url) base_url="${2:-}"; shift 2 ;;
        --insecure) insecure=true; shift ;;
        --no-start) start=false; shift ;;
        --skip-server-check) check_server=false; shift ;;
        -h|--help) sed -n '/^set -eu/q; 2,$p' "$0"; exit 0 ;;
        *) die "unknown option $1 (see --help)" ;;
    esac
done

[ "$(id -u)" -eq 0 ] || die "run as root (sudo sh install-agent.sh ...)"
[ "$(uname -s)" = Linux ] || die "the agent supports Linux only"
[ -n "${server}" ] || die "--server is required"
case "${server}" in
    https://*) ;;
    http://*) [ "${insecure}" = true ] || die "refusing plain http:// without --insecure (use TLS in production)" ;;
    *) die "--server must start with https://" ;;
esac
server="${server%/}"
if [ -z "${token}" ] && [ ! -s /var/lib/hostlight/credentials.json ]; then
    die "--token is required (in the dashboard: Hosts > Add host)"
fi
case "${token}" in
    ""|hlet_*) ;;
    *) die "--token does not look like an enrollment token (they start with hlet_); copy it again from Hosts > Add host" ;;
esac
command -v systemctl >/dev/null 2>&1 || [ "${start}" = false ] || echo "warning: systemctl not found; the agent will be installed but not started" >&2

if ! command -v curl >/dev/null 2>&1; then
    [ -n "${pkg_dir}" ] || die "curl is required to download the agent (or use --package-dir)"
    [ "${check_server}" = false ] || echo "warning: curl not found; skipping the server check" >&2
    check_server=false
fi
if [ "${check_server}" = true ]; then
    say "Checking that ${server} answers"
    # Same TLS verification as the agent: a certificate problem shows up here, before anything is installed.
    if ! curl -fsS -o /dev/null --retry 3 --retry-delay 2 --retry-connrefused --connect-timeout 10 --max-time 30 "${server}/healthz" 2>"${TMPDIR:-/tmp}/hostlight-check.$$"; then
        reason="$(tail -n1 "${TMPDIR:-/tmp}/hostlight-check.$$" 2>/dev/null)"
        rm -f "${TMPDIR:-/tmp}/hostlight-check.$$"
        die "cannot reach the Hostlight server at ${server}/healthz (${reason:-no answer}). Nothing was installed.
  Check the URL, DNS, firewalls and the server's TLS certificate, or use --skip-server-check to install anyway."
    fi
    rm -f "${TMPDIR:-/tmp}/hostlight-check.$$"
fi

case "$(uname -m)" in
    x86_64|amd64) arch=amd64; rpmarch=x86_64 ;;
    aarch64|arm64) arch=arm64; rpmarch=aarch64 ;;
    *) die "unsupported CPU architecture $(uname -m)" ;;
esac

if command -v dpkg >/dev/null 2>&1 && command -v apt-get >/dev/null 2>&1; then
    kind=deb; file="hostlight-agent_${VERSION}_${arch}.deb"
elif command -v rpm >/dev/null 2>&1 && { command -v dnf >/dev/null 2>&1 || command -v yum >/dev/null 2>&1 || command -v zypper >/dev/null 2>&1; }; then
    kind=rpm; file="hostlight-agent-$(echo "${VERSION}" | tr - _)-1.${rpmarch}.rpm"
else
    kind=tar; file="hostlight-agent_${VERSION}_linux_${arch}.tar.gz"
fi

tmp="$(mktemp -d)"
trap 'rm -rf "${tmp}"' EXIT
if [ -n "${pkg_dir}" ]; then
    pkg_dir="$(cd "${pkg_dir}" 2>/dev/null && pwd)" || die "--package-dir: no such directory"
    cp "${pkg_dir}/${file}" "${pkg_dir}/SHA256SUMS" "${tmp}/" || die "${file} or SHA256SUMS not found in ${pkg_dir}"
else
    [ -n "${base_url}" ] || base_url="https://github.com/Somama12/hostlight/releases/download/v${VERSION}"
    command -v curl >/dev/null 2>&1 || die "curl is required to download the agent"
    say "Downloading ${file}"
    curl -fsSL --proto '=https' --retry 3 --retry-delay 2 --connect-timeout 15 -o "${tmp}/${file}" "${base_url}/${file}" \
        || die "download failed: ${base_url}/${file} (check the version and that this host can reach github.com)"
    curl -fsSL --proto '=https' --retry 3 --retry-delay 2 --connect-timeout 15 -o "${tmp}/SHA256SUMS" "${base_url}/SHA256SUMS" \
        || die "download failed: ${base_url}/SHA256SUMS"
fi
say "Verifying checksum"
(cd "${tmp}" && grep " ${file}\$" SHA256SUMS | sha256sum -c - >/dev/null 2>&1) \
    || die "checksum mismatch for ${file}: the download is corrupt or was tampered with. Nothing was installed."
say "Checksum verified (SHA-256)"

say "Installing ${file}"
case "${kind}" in
    deb) DEBIAN_FRONTEND=noninteractive dpkg -i "${tmp}/${file}" >/dev/null ;;
    rpm) rpm -U --replacepkgs "${tmp}/${file}" ;;
    tar)
        tar -xzf "${tmp}/${file}" -C "${tmp}"
        d="${tmp}/hostlight-agent_${VERSION}_linux_${arch}"
        install -m 0755 "${d}/hostlight-agent" /usr/bin/hostlight-agent
        install -D -m 0644 "${d}/hostlight-agent.service" /etc/systemd/system/hostlight-agent.service
        [ -f /etc/hostlight/agent.yaml ] || install -D -m 0640 "${d}/agent.yaml" /etc/hostlight/agent.yaml
        getent group hostlight >/dev/null || groupadd --system hostlight
        getent passwd hostlight >/dev/null || useradd --system --gid hostlight --home-dir /var/lib/hostlight \
            --no-create-home --shell /sbin/nologin hostlight
        mkdir -p /var/lib/hostlight && chown hostlight:hostlight /var/lib/hostlight && chmod 0700 /var/lib/hostlight
        chown root:hostlight /etc/hostlight /etc/hostlight/agent.yaml && chmod 0750 /etc/hostlight
        ;;
esac
# The unit adds the adm and systemd-journal groups for log collection; create
# them where the distribution has none, so systemd can start the service.
for g in adm systemd-journal; do getent group "${g}" >/dev/null || groupadd --system "${g}"; done

say "Configuring /etc/hostlight/agent.yaml"
cfg=/etc/hostlight/agent.yaml
if grep -q '^server_url:' "${cfg}"; then
    sed -i "s|^server_url:.*|server_url: ${server}|" "${cfg}"
else
    printf 'server_url: %s\n' "${server}" >>"${cfg}"
fi
if [ "${insecure}" = true ]; then
    if grep -q '^insecure:' "${cfg}"; then sed -i 's|^insecure:.*|insecure: true|' "${cfg}"; else echo 'insecure: true' >>"${cfg}"; fi
fi
if [ -n "${token}" ]; then
    umask 027
    printf '%s\n' "${token}" >/etc/hostlight/enrollment-token
    chown root:hostlight /etc/hostlight/enrollment-token
    chmod 0640 /etc/hostlight/enrollment-token
fi

if [ "${start}" = false ] || [ ! -d /run/systemd/system ]; then
    [ -d /run/systemd/system ] || echo "systemd is not running: start the agent yourself (hostlight-agent run -config ${cfg})"
    if [ -n "${token}" ]; then
        echo "The enrollment token is in /etc/hostlight/enrollment-token. Delete it once the host appears in Hostlight:"
        echo "  sudo rm /etc/hostlight/enrollment-token"
    fi
    say "Installed $(/usr/bin/hostlight-agent version 2>/dev/null || echo hostlight-agent)"
    exit 0
fi

say "Starting hostlight-agent"
systemctl daemon-reload
systemctl enable hostlight-agent >/dev/null 2>&1
since="$(date '+%Y-%m-%d %H:%M:%S')"
systemctl restart hostlight-agent
if [ -s /var/lib/hostlight/credentials.json ] && [ -z "${token}" ]; then
    say "Running with its existing enrollment. The host keeps its identity in Hostlight."
    exit 0
fi
i=0
while [ ! -s /var/lib/hostlight/credentials.json ]; do
    i=$((i + 1))
    # The server answered 401: the token is wrong, expired, used up or revoked. Retrying cannot fix that.
    if journalctl -u hostlight-agent --since "${since}" -o cat --no-pager 2>/dev/null | grep -qi 'unauthorized'; then
        systemctl disable --now hostlight-agent >/dev/null 2>&1 || true
        rm -f /etc/hostlight/enrollment-token
        die "the server rejected the enrollment token: it is mistyped, expired, used up or revoked.
  Create a new one (dashboard: Hosts > Add host) and run the command again. The agent is installed but stopped."
    fi
    if [ "${i}" -gt 60 ]; then
        journalctl -u hostlight-agent --since "${since}" -n 15 -o cat --no-pager >&2 || true
        die "the agent has not enrolled after 60 s (see its log above). It keeps retrying in the background:
  follow it with: journalctl -u hostlight-agent -f"
    fi
    sleep 1
done
# The token is single-purpose; the agent now authenticates with its own key.
rm -f /etc/hostlight/enrollment-token
say "Enrolled and running ($(/usr/bin/hostlight-agent version 2>/dev/null | cut -d' ' -f2 || echo agent)). The host appears in Hostlight within a minute."
