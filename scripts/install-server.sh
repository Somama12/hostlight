#!/usr/bin/env bash
# Installs the Hostlight server (web UI, API and OTLP ingestion, with ClickHouse and
# PostgreSQL) on one Linux machine, as a Docker Compose stack run by systemd.
#
#   curl -fsSL https://raw.githubusercontent.com/Somama12/hostlight/v0.1.0/scripts/install-server.sh | sudo bash
#
# What it does:
#   1. Checks the machine: Linux with systemd, amd64 or arm64, memory, disk, free ports.
#   2. Installs Docker Engine and the Compose plugin if they are missing (Docker's own
#      packages; --no-install-docker to refuse and install them yourself).
#   3. Downloads hostlight-server_<version>.tar.gz from the GitHub release and checks it
#      against the release's SHA256SUMS before using it.
#   4. Unpacks it to /opt/hostlight, writes /etc/hostlight/server.env with random
#      database passwords and encryption key (mode 0600, never printed), installs the
#      `hostlight` command and the hostlight.service unit, and starts the stack.
#   5. Prints the dashboard address and the one-time setup code for the first admin.
#
# It never overwrites an existing installation: use `sudo hostlight upgrade` to
# upgrade. After `hostlight uninstall` (which keeps data), running it again reuses
# the kept configuration and data.
#
# Options:
#   --version V           Version to install (default: the version this script belongs to)
#   --bind ADDR           Address the ports listen on (default 127.0.0.1; 0.0.0.0 for all,
#                         only behind a firewall or for a trial on a trusted network)
#   --no-install-docker   Stop instead of installing Docker when it is missing
#   --artifact-dir DIR    Install from a local bundle and SHA256SUMS instead of downloading
#   --base-url URL        Download from URL instead of the GitHub release (mirrors, tests)
#   --image-archive FILE  Load the server image from a `docker save` archive instead of
#                         pulling it (machines without access to ghcr.io; tests)
#   -h, --help            Show this help
set -euo pipefail

VERSION="0.1.0"
REPO="Somama12/hostlight"
HL_HOME="/opt/hostlight"
HL_ENV="/etc/hostlight/server.env"
HL_BIN="/usr/local/bin/hostlight"
HL_UNIT="/etc/systemd/system/hostlight.service"
MIN_DOCKER=24

bind_addr="127.0.0.1"
install_docker=true
artifact_dir=""
base_url=""
image_archive=""

if [[ -t 1 ]]; then B=$'\e[1m'; R=$'\e[31m'; G=$'\e[32m'; Y=$'\e[33m'; N=$'\e[0m'; else B=; R=; G=; Y=; N=; fi
step=0
say() { step=$((step + 1)); echo; echo "${B}[${step}] $*${N}"; }
info() { echo "    $*"; }
ok() { echo "    ${G}✓${N} $*"; }
warn() { echo "    ${Y}warning:${N} $*" >&2; }
die() { echo >&2; echo "${R}error:${N} $*" >&2; exit 1; }

while [[ $# -gt 0 ]]; do
    case "$1" in
        --version) VERSION="${2:?--version needs a value}"; VERSION="${VERSION#v}"; shift 2 ;;
        --bind) bind_addr="${2:?--bind needs an address}"; shift 2 ;;
        --no-install-docker) install_docker=false; shift ;;
        --artifact-dir) artifact_dir="${2:?--artifact-dir needs a directory}"; shift 2 ;;
        --base-url) base_url="${2:?--base-url needs a URL}"; shift 2 ;;
        --image-archive) image_archive="${2:?--image-archive needs a file}"; shift 2 ;;
        -h|--help) sed -n '2,/^set -euo/p' "${BASH_SOURCE[0]:-$0}" 2>/dev/null | sed '$d; s/^# \{0,1\}//' || echo "See https://github.com/${REPO}/blob/main/docs/deployment/install.md"; exit 0 ;;
        *) die "unknown option $1 (see --help)" ;;
    esac
done
[[ "${VERSION}" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]] || die "--version: ${VERSION} is not a version like 0.1.0"
[[ "${bind_addr}" =~ ^[0-9A-Fa-f.:]+$ ]] || die "--bind: ${bind_addr} is not an IP address"

echo "${B}Hostlight ${VERSION} server installer${N}"

# ---------------------------------------------------------------- 1. checks
say "Checking this machine"
[[ "$(id -u)" -eq 0 ]] || die "run as root: curl -fsSL <installer URL> | sudo bash"
[[ "$(uname -s)" == Linux ]] || die "Hostlight's server runs on Linux only."
case "$(uname -m)" in
    x86_64|amd64) arch=amd64 ;;
    aarch64|arm64) arch=arm64 ;;
    *) die "unsupported CPU architecture $(uname -m): Hostlight supports amd64 (x86_64) and arm64 (aarch64)." ;;
esac
[[ -r /etc/os-release ]] || die "/etc/os-release is missing: cannot tell which Linux distribution this is."
# Read os-release in a subshell: it defines VERSION, which must not replace ours.
# shellcheck disable=SC1091
os_field() { (. /etc/os-release && eval "printf '%s' \"\${$1:-}\""); }
os_id="$(os_field ID)"; os_id="${os_id:-unknown}"; os_ver="$(os_field VERSION_ID)"
PRETTY_NAME="$(os_field PRETTY_NAME)"
info "system: ${PRETTY_NAME:-${os_id} ${os_ver}}, ${arch}"
[[ -d /run/systemd/system ]] || die "systemd is not running (init: $(ps -p 1 -o comm= 2>/dev/null || echo unknown)). The installer needs systemd to start Hostlight at boot; containers and WSL without systemd are not supported."
case "${os_id}:${os_ver}" in
    ubuntu:22.04|ubuntu:24.04) ok "${os_id} ${os_ver} is tested" ;;
    ubuntu:*|debian:12|debian:13|rocky:9*|almalinux:9*|rhel:9*|fedora:*)
        warn "${PRETTY_NAME:-${os_id} ${os_ver}} is expected to work but is not tested; tested: Ubuntu 22.04 and 24.04." ;;
    *) warn "${PRETTY_NAME:-${os_id} ${os_ver}} is untested. The installer continues; if Docker is missing, install it yourself first." ;;
esac
[[ "${arch}" == amd64 ]] || warn "arm64 servers are built but not yet tested on arm64 hardware."

mem_mb=$(awk '/^MemTotal:/ {print int($2/1024)}' /proc/meminfo)
if (( mem_mb < 1800 )); then
    die "${mem_mb} MB of memory: Hostlight needs at least 2 GB (4 GB recommended)."
elif (( mem_mb < 3500 )); then
    warn "${mem_mb} MB of memory: 4 GB is recommended; with less, ClickHouse may run out under load."
else
    ok "memory: ${mem_mb} MB"
fi
data_dir=/var/lib/docker; [[ -d "${data_dir}" ]] || data_dir=/var/lib
free_gb=$(df -Pk "${data_dir}" | awk 'NR==2 {print int($4/1048576)}')
if (( free_gb < 5 )); then
    die "${free_gb} GB free on $(df -P "${data_dir}" | awk 'NR==2 {print $6}'): Hostlight needs at least 5 GB (20 GB recommended)."
elif (( free_gb < 20 )); then
    warn "${free_gb} GB free: 20 GB is recommended for metric and log retention."
else
    ok "disk: ${free_gb} GB free"
fi
for tool in curl tar gzip sha256sum; do
    command -v "${tool}" >/dev/null 2>&1 || die "${tool} is required (install it with your package manager)."
done

# Existing installation, or data left by one.
reinstall=false
if [[ -e "${HL_HOME}/current" ]]; then
    die "Hostlight $(cat "${HL_HOME}/current/VERSION" 2>/dev/null || echo '') is already installed in ${HL_HOME}. Nothing was changed.
  Upgrade:   sudo hostlight upgrade
  Status:    sudo hostlight status
  Remove:    sudo hostlight uninstall   (keeps data unless --purge)"
fi
if [[ -f "${HL_ENV}" ]]; then
    reinstall=true
    ok "found ${HL_ENV} from an earlier installation: its settings and data will be reused"
elif command -v docker >/dev/null 2>&1 && docker volume inspect hostlight_postgres-data >/dev/null 2>&1; then
    die "Docker volumes from an earlier Hostlight installation exist (hostlight_postgres-data), but ${HL_ENV} with their passwords does not.
  To reuse the data, put the server.env (or the 'env' file of a backup) back at ${HL_ENV} and run the installer again.
  To start fresh, delete the old data first: docker volume rm hostlight_postgres-data hostlight_clickhouse-data hostlight_clickhouse-backups"
fi

# Ports: the stack publishes 8080 (web, API, OTLP/HTTP), 4317 (OTLP/gRPC) and 4318 (OTLP/HTTP).
if command -v ss >/dev/null 2>&1; then
    for port in 8080 4317 4318; do
        if [[ -n "$(ss -Hltn "sport = :${port}" 2>/dev/null)" ]]; then
            die "port ${port} is already in use ($(ss -Hltnp "sport = :${port}" 2>/dev/null | grep -oE 'users:\(\("[^"]+' | head -n1 | cut -d'"' -f2 || echo 'another program')). Hostlight needs ports 8080, 4317 and 4318."
        fi
    done
    ok "ports 8080, 4317 and 4318 are free"
fi

# ---------------------------------------------------------------- 2. Docker
say "Checking Docker"
docker_install() {
    [[ "${install_docker}" == true ]] || die "Docker Engine ${MIN_DOCKER}+ with the Compose plugin is required. Install it (https://docs.docker.com/engine/install/) and run this again, or leave out --no-install-docker."
    case "${os_id}" in
        ubuntu|debian|raspbian|fedora|centos|rhel)
            info "installing Docker Engine and the Compose plugin with Docker's install script (get.docker.com)"
            local s; s="$(mktemp)"
            curl -fsSL --proto '=https' --retry 3 -o "${s}" https://get.docker.com || die "could not download Docker's install script from get.docker.com"
            # Docker's script reads DRY_RUN, VERSION, CHANNEL and more from the environment
            # (DRY_RUN only prints the commands), so run it without them.
            env -u DRY_RUN -u VERSION -u CHANNEL -u DOWNLOAD_URL -u REPO_FILE -u REPO_ONLY -u NO_AUTOSTART -u SBX \
                sh "${s}" >/tmp/hostlight-docker-install.log 2>&1 || { tail -n 20 /tmp/hostlight-docker-install.log >&2; die "Docker installation failed (full log: /tmp/hostlight-docker-install.log)"; }
            rm -f "${s}" ;;
        rocky|almalinux)
            info "installing Docker Engine and the Compose plugin from Docker's CentOS repository"
            { dnf -y -q install dnf-plugins-core && dnf config-manager --add-repo https://download.docker.com/linux/centos/docker-ce.repo \
                && dnf -y -q install docker-ce docker-ce-cli containerd.io docker-compose-plugin; } >/tmp/hostlight-docker-install.log 2>&1 \
                || { tail -n 20 /tmp/hostlight-docker-install.log >&2; die "Docker installation failed (full log: /tmp/hostlight-docker-install.log)"; } ;;
        *) die "Docker is not installed and this installer cannot install it on ${PRETTY_NAME:-${os_id}}. Install Docker Engine ${MIN_DOCKER}+ with the Compose plugin (https://docs.docker.com/engine/install/), then run this again." ;;
    esac
}
if ! command -v docker >/dev/null 2>&1; then
    docker_install
fi
docker_running() { docker info >/dev/null 2>&1; }
if ! docker_running; then
    # A fresh package install can leave the service starting, or failed from an
    # earlier attempt: clear that, start it with its socket, and give it a minute.
    systemctl daemon-reload >/dev/null 2>&1 || true
    systemctl reset-failed containerd docker.socket docker >/dev/null 2>&1 || true
    systemctl enable --now containerd >/dev/null 2>&1 || true
    systemctl enable --now docker.socket docker >/dev/null 2>&1 || true
    for _ in $(seq 1 30); do docker_running && break; sleep 2; done
fi
systemctl is-enabled --quiet docker 2>/dev/null || systemctl enable docker >/dev/null 2>&1 || true
if ! docker_running; then
    {
        echo "--- systemctl status docker"; systemctl status docker --no-pager -l 2>&1
        echo "--- Docker unit files"; systemctl list-unit-files 'docker*' 'containerd*' --no-pager 2>&1
        echo "--- Docker packages"; { dpkg -l 2>/dev/null || rpm -qa 2>/dev/null; } | grep -E 'docker|containerd'
        echo "--- journal"; journalctl -u docker -u containerd -n 30 --no-pager 2>&1
        [[ ! -f /tmp/hostlight-docker-install.log ]] || { echo "--- Docker install log (last 40 lines)"; tail -n 40 /tmp/hostlight-docker-install.log; }
    } >&2 || true
    die "Docker is installed but not running (details above): check 'systemctl status docker' and 'journalctl -u docker'."
fi
docker_ver="$(docker version --format '{{.Server.Version}}' 2>/dev/null || echo 0)"
(( ${docker_ver%%.*} >= MIN_DOCKER )) || die "Docker ${docker_ver} is too old: Hostlight needs Docker Engine ${MIN_DOCKER} or newer."
if ! docker compose version >/dev/null 2>&1; then
    info "the Docker Compose plugin is missing; installing it"
    if command -v apt-get >/dev/null 2>&1; then apt-get install -y -q docker-compose-plugin >/dev/null 2>&1 || true
    elif command -v dnf >/dev/null 2>&1; then dnf -y -q install docker-compose-plugin >/dev/null 2>&1 || true; fi
    docker compose version >/dev/null 2>&1 || die "the Docker Compose plugin is required: https://docs.docker.com/compose/install/linux/"
fi
ok "Docker ${docker_ver}, $(docker compose version --short 2>/dev/null | sed 's/^/Compose /')"
if systemctl is-enabled docker >/dev/null 2>&1; then ok "Docker starts at boot"; else warn "Docker is not enabled at boot: run 'systemctl enable docker'"; fi

# ---------------------------------------------------------------- 3. download and verify
say "Downloading Hostlight ${VERSION}"
file="hostlight-server_${VERSION}.tar.gz"
tmp="$(mktemp -d)"
trap 'rm -rf "${tmp}"' EXIT
if [[ -n "${artifact_dir}" ]]; then
    cp "${artifact_dir}/${file}" "${artifact_dir}/SHA256SUMS" "${tmp}/" 2>/dev/null || die "${file} or SHA256SUMS not found in ${artifact_dir}"
    info "from ${artifact_dir}"
else
    url="${base_url:-https://github.com/${REPO}/releases/download/v${VERSION}}"
    info "from ${url}"
    curl -fSL --proto '=https' --retry 3 --retry-delay 2 --connect-timeout 15 --progress-bar -o "${tmp}/${file}" "${url}/${file}" \
        || die "download failed: ${url}/${file}
  Check the version (releases: https://github.com/${REPO}/releases) and that this machine can reach github.com."
    curl -fsSL --proto '=https' --retry 3 --retry-delay 2 --connect-timeout 15 -o "${tmp}/SHA256SUMS" "${url}/SHA256SUMS" \
        || die "download failed: ${url}/SHA256SUMS"
fi
(cd "${tmp}" && grep -E "  \\*?${file}\$" SHA256SUMS | sha256sum -c --status -) \
    || die "checksum mismatch for ${file}: the download is corrupt or was tampered with. Nothing was installed."
ok "SHA-256 checksum verified against SHA256SUMS"

# ---------------------------------------------------------------- 4. install
say "Installing to ${HL_HOME}"
target="${HL_HOME}/releases/${VERSION}"
mkdir -p "${HL_HOME}/releases"
rm -rf "${target}"
mkdir -p "${target}"
tar -xzf "${tmp}/${file}" -C "${target}" --strip-components=1 --no-same-owner
[[ "$(cat "${target}/VERSION" 2>/dev/null)" == "${VERSION}" ]] || { rm -rf "${HL_HOME}"; die "the downloaded bundle is not version ${VERSION}"; }
ln -sfn "releases/${VERSION}" "${HL_HOME}/current"
ln -sfn "${HL_HOME}/current/bin/hostlight" "${HL_BIN}"
ok "files in ${target}, command ${HL_BIN}"

if [[ "${reinstall}" == false ]]; then
    gen() { head -c 32 /dev/urandom | od -An -tx1 | tr -d ' \n'; }
    install -d -m 0755 /etc/hostlight
    umask 077
    cat >"${HL_ENV}" <<ENV
# Hostlight server settings, created by install-server.sh on $(date -u +%Y-%m-%dT%H:%M:%SZ).
# Keep this file secret and back it up (sudo hostlight backup includes it):
# HOSTLIGHT_SECRET_KEY decrypts saved notification channels, and the passwords
# open the databases in the Docker volumes. Apply changes: sudo systemctl restart hostlight
# All settings: https://github.com/${REPO}/blob/main/docs/deployment/configuration.md
POSTGRES_PASSWORD=$(gen)
CLICKHOUSE_PASSWORD=$(gen)
HOSTLIGHT_SECRET_KEY=$(gen)
# Address the ports listen on. 127.0.0.1: only this machine (put a TLS reverse proxy in front).
HOSTLIGHT_BIND=${bind_addr}
# Behind an HTTPS reverse proxy, set:
# HOSTLIGHT_PUBLIC_URL=https://hostlight.example.com
# HOSTLIGHT_SECURE_COOKIE=true
# HOSTLIGHT_TRUSTED_PROXIES=172.16.0.0/12
ENV
    umask 022
    chmod 0600 "${HL_ENV}"
    ok "generated ${HL_ENV} with random passwords and encryption key (mode 0600)"
else
    chmod 0600 "${HL_ENV}"
    if [[ "${bind_addr}" != 127.0.0.1 ]]; then
        if grep -q '^HOSTLIGHT_BIND=' "${HL_ENV}"; then sed -i "s|^HOSTLIGHT_BIND=.*|HOSTLIGHT_BIND=${bind_addr}|" "${HL_ENV}"; else echo "HOSTLIGHT_BIND=${bind_addr}" >>"${HL_ENV}"; fi
    fi
    ok "kept ${HL_ENV}"
fi
install -m 0644 "${target}/systemd/hostlight.service" "${HL_UNIT}"
systemctl daemon-reload
systemctl enable hostlight >/dev/null 2>&1
ok "hostlight.service enabled: starts at boot"

# ---------------------------------------------------------------- 5. start
if [[ -n "${image_archive}" ]]; then
    [[ -r "${image_archive}" ]] || die "--image-archive: cannot read ${image_archive}"
    info "loading the server image from ${image_archive}"
    docker load -q -i "${image_archive}" >/dev/null || die "could not load ${image_archive}"
fi
# Undo a fresh installation that failed before anything ran, so the installer can simply be run again.
undo_partial() {
    systemctl disable hostlight >/dev/null 2>&1 || true
    rm -f "${HL_UNIT}" "${HL_BIN}"
    systemctl daemon-reload >/dev/null 2>&1 || true
    rm -rf "${HL_HOME}"
    if [[ "${reinstall}" == false ]]; then rm -f "${HL_ENV}"; rmdir /etc/hostlight 2>/dev/null || true; fi
}

say "Downloading the container images"
for img in $("${HL_BIN}" compose config --images); do
    if docker image inspect "${img}" >/dev/null 2>&1; then ok "${img} (already present)"; continue; fi
    info "${img}"
    if ! docker pull -q "${img}" >/dev/null; then
        undo_partial
        die "could not download ${img}. Nothing was left installed. Check that this machine can reach the registry, then run the installer again."
    fi
    ok "${img}"
done

say "Starting Hostlight"
if ! systemctl start hostlight; then
    journalctl -u hostlight -n 30 --no-pager >&2 || true
    die "the stack did not start. Details: sudo hostlight status; sudo hostlight logs server. Remove the partial install: sudo hostlight uninstall"
fi
bind_url="${bind_addr}"; [[ "${bind_url}" == 0.0.0.0 ]] && bind_url=127.0.0.1
for _ in $(seq 1 120); do
    curl -fs -o /dev/null --max-time 3 "http://${bind_url}:8080/readyz" && break
    sleep 1
done
curl -fs -o /dev/null --max-time 3 "http://${bind_url}:8080/readyz" \
    || die "Hostlight started but is not ready after 2 minutes. Check: sudo hostlight status; sudo hostlight logs server"
ok "server, ClickHouse and PostgreSQL are healthy"

code=""
for _ in $(seq 1 15); do
    code="$("${HL_BIN}" setup-code 2>/dev/null || true)"
    [[ -n "${code}" ]] && break
    sleep 1
done

host_ip="$(hostname -I 2>/dev/null | awk '{print $1}')"
echo
echo "${G}${B}Hostlight ${VERSION} is running.${N}"
echo
if [[ "${bind_addr}" == 127.0.0.1 ]]; then
    echo "  Dashboard:   http://127.0.0.1:8080   (this machine only)"
    echo "               From your computer: ssh -L 8080:127.0.0.1:8080 <you>@${host_ip:-<this-server>}"
    echo "               then open http://127.0.0.1:8080"
else
    echo "  Dashboard:   http://${host_ip:-${bind_url}}:8080"
fi
echo
if [[ -n "${code}" ]]; then
    echo "  Create the administrator account in the dashboard with this one-time setup code:"
    echo
    echo "      ${B}${code}${N}"
    echo
    echo "  It stops working once the administrator exists (show it again: sudo hostlight setup-code)."
    echo "  Do this before you make the server reachable from other machines."
elif [[ "${reinstall}" == true ]]; then
    echo "  Your earlier data and accounts were kept: sign in as before."
fi
echo
echo "  Next steps:"
echo "    1. Put HTTPS in front of port 8080 so agents on other hosts can connect:"
echo "       https://github.com/${REPO}/blob/v${VERSION}/docs/deployment/install.md#3-put-https-in-front-of-the-server"
echo "    2. Add hosts: Hosts > Add host in the dashboard gives a one-line install command."
echo
echo "  Manage:  sudo hostlight status | logs | backup | upgrade | uninstall   (hostlight help)"
