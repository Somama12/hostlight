#!/usr/bin/env bash
# Try Hostlight on your own computer in one command (macOS, Linux; Windows: use
# try-local.ps1 or run this in WSL). Needs Docker Desktop, or Docker Engine on Linux.
#
#   curl -fsSL https://raw.githubusercontent.com/Somama12/hostlight/main/scripts/try-local.sh | bash
#
# It starts Hostlight, ClickHouse and PostgreSQL in Docker, plus the real Linux
# agent watching the Docker virtual machine and a generator of sample logs, then
# opens the dashboard and prints the first-run setup code (releases after 0.1.0
# fill it in on the page). Everything stays on
# 127.0.0.1 and lives in ~/.hostlight-try. Not for production: use
# scripts/install-server.sh on a Linux server for that.
#
# Commands (run the same way, with the command at the end: ... | bash -s -- stop):
#   start      start or resume (default)
#   stop       stop the containers, keep the data
#   remove     delete the containers and all their data
#   status     show the containers
#   setup-code print the first-run setup code
#
# Environment:
#   HOSTLIGHT_VERSION   release to run (default below)
#   HOSTLIGHT_PORT      dashboard port on 127.0.0.1 (default: 8080, or the next free one)
#   HOSTLIGHT_TRY_DIR   where the settings live (default ~/.hostlight-try)
#   HOSTLIGHT_REF       git ref to download the Compose file from (default main)
#   NO_BROWSER=1        do not open a browser
#   HOSTLIGHT_SERVER_IMAGE, HOSTLIGHT_DOWNLOAD_URL   use a mirror (or a local build)
set -euo pipefail

VERSION="${HOSTLIGHT_VERSION:-0.1.0}"
REPO="Somama12/hostlight"
REF="${HOSTLIGHT_REF:-main}"
DIR="${HOSTLIGHT_TRY_DIR:-${HOME}/.hostlight-try}"
CMD="${1:-start}"

if [[ -t 1 ]]; then B=$'\033[1m'; G=$'\033[32m'; Y=$'\033[33m'; R=$'\033[31m'; N=$'\033[0m'; else B=""; G=""; Y=""; R=""; N=""; fi
info() { echo "${B}==>${N} $*"; }
ok() { echo " ${G}✓${N} $*"; }
warn() { echo " ${Y}!${N} $*" >&2; }
die() { echo "${R}error:${N} $*" >&2; exit 1; }

os="$(uname -s)"

dc() { docker compose --project-directory "${DIR}" -f "${DIR}/compose.yaml" "$@"; }

check_docker() {
    if ! command -v docker >/dev/null 2>&1; then
        case "${os}" in
            Darwin) die "Docker is not installed. Install Docker Desktop (free for personal use and small companies):
    https://www.docker.com/products/docker-desktop/
  or with Homebrew:  brew install --cask docker
Then start Docker Desktop once and run this command again." ;;
            *) die "Docker is not installed. Install Docker Engine (https://docs.docker.com/engine/install/) or Docker Desktop, then run this again." ;;
        esac
    fi
    if ! docker info >/dev/null 2>&1; then
        if [[ "${os}" == Darwin ]] && open -Ra Docker 2>/dev/null; then
            info "Starting Docker Desktop (this can take a minute the first time)"
            open -ga Docker
            for _ in $(seq 1 90); do docker info >/dev/null 2>&1 && break; sleep 2; done
        fi
        docker info >/dev/null 2>&1 || die "Docker is installed but not running. Start Docker Desktop (or: sudo systemctl start docker) and run this again.
  If Docker runs but only for root, add yourself to the docker group or run with sudo."
    fi
    local v
    v="$(docker compose version --short 2>/dev/null || true)"
    [[ -n "${v}" ]] || die "Docker Compose v2 is missing. Update Docker Desktop, or install the docker-compose-plugin package."
    local major minor
    major="${v#v}"; major="${major%%.*}"
    minor="${v#v}"; minor="${minor#*.}"; minor="${minor%%.*}"
    if (( major < 2 || (major == 2 && minor < 23) )); then
        die "Docker Compose ${v} is too old: 2.23 or later is needed. Update Docker Desktop or the docker-compose-plugin package."
    fi
    ok "Docker $(docker version --format '{{.Server.Version}}' 2>/dev/null) with Compose ${v#v}"
}

# Random characters from an alphabet, without depending on openssl.
rand() { LC_ALL=C tr -dc "$2" </dev/urandom | head -c "$1"; }

port_busy() { (exec 3<>"/dev/tcp/127.0.0.1/$1") 2>/dev/null; }

get_compose() {
    mkdir -p "${DIR}"
    local here
    here="$(cd "$(dirname "${BASH_SOURCE[0]:-$0}")" 2>/dev/null && pwd || true)"
    if [[ -n "${here}" && -f "${here}/../deploy/try/compose.yaml" ]]; then
        cp "${here}/../deploy/try/compose.yaml" "${DIR}/compose.yaml"   # running from a clone
    else
        curl -fsSL --proto '=https' --retry 3 -o "${DIR}/compose.yaml.new" \
            "https://raw.githubusercontent.com/${REPO}/${REF}/deploy/try/compose.yaml" \
            || die "could not download the Compose file from GitHub. Check your internet connection."
        mv "${DIR}/compose.yaml.new" "${DIR}/compose.yaml"
    fi
}

env_get() { [[ -f "${DIR}/.env" ]] && sed -n "s/^$1=//p" "${DIR}/.env" | tail -n1 || true; }
env_set() {
    local tmp="${DIR}/.env.tmp"
    { [[ -f "${DIR}/.env" ]] && grep -v "^$1=" "${DIR}/.env" || true; echo "$1=$2"; } >"${tmp}"
    mv "${tmp}" "${DIR}/.env"
    chmod 600 "${DIR}/.env"
}

make_env() {
    if [[ ! -f "${DIR}/.env" ]]; then
        # New passwords would not match a database left by an earlier try-out.
        if [[ -n "$(docker volume ls -q --filter name=hostlight-try_postgres-data)" ]]; then
            die "data from an earlier try-out is still in Docker, but its settings (${DIR}/.env) are gone,
  so its database passwords are lost. Delete that data with:
    docker compose -p hostlight-try down --volumes
  then run this command again."
        fi
        local c='0123456789ABCDEFGHJKMNPQRSTVWXYZ'
        env_set POSTGRES_PASSWORD "$(rand 32 'A-Za-z0-9')"
        env_set CLICKHOUSE_PASSWORD "$(rand 32 'A-Za-z0-9')"
        env_set HOSTLIGHT_SECRET_KEY "$(rand 48 'a-f0-9')"
        env_set HOSTLIGHT_SETUP_CODE "$(rand 4 "${c}")-$(rand 4 "${c}")-$(rand 4 "${c}")"
    fi
    env_set HOSTLIGHT_VERSION "${VERSION}"
    # Mirrors and tests: another server image, or another place to download the agent from.
    [[ -n "${HOSTLIGHT_SERVER_IMAGE:-}" ]] && env_set HOSTLIGHT_SERVER_IMAGE "${HOSTLIGHT_SERVER_IMAGE}"
    [[ -n "${HOSTLIGHT_DOWNLOAD_URL:-}" ]] && env_set HOSTLIGHT_DOWNLOAD_URL "${HOSTLIGHT_DOWNLOAD_URL}"
    local port="${HOSTLIGHT_PORT:-}"
    if [[ -z "${port}" ]]; then
        port="$(env_get HOSTLIGHT_PORT)"
        # Keep the port of an earlier run when our own server is the one using it.
        if [[ -z "${port}" ]] || { port_busy "${port}" && [[ -z "$(dc ps -q server 2>/dev/null)" ]]; }; then
            port=8080
            while port_busy "${port}" && (( port < 8100 )); do port=$((port + 1)); done
            port_busy "${port}" && die "ports 8080 to 8100 are all in use. Pick one with HOSTLIGHT_PORT=9000."
        fi
    fi
    env_set HOSTLIGHT_PORT "${port}"
    # ClickHouse asks for 262144 open files; some Docker setups (rootless, nested) allow fewer.
    local nofile
    nofile="$(docker run --rm alpine:3.22 sh -c 'ulimit -Hn' 2>/dev/null || true)"
    if [[ "${nofile}" =~ ^[0-9]+$ ]] && (( nofile < 262144 )); then
        env_set HOSTLIGHT_CLICKHOUSE_NOFILE "${nofile}"
    fi
}

open_browser() {
    [[ "${NO_BROWSER:-0}" == 1 ]] && return 0
    case "${os}" in
        Darwin) open "$1" ;;
        *)
            if grep -qi microsoft /proc/version 2>/dev/null; then
                cmd.exe /c start "" "$1" >/dev/null 2>&1 || true
            elif command -v xdg-open >/dev/null 2>&1; then
                xdg-open "$1" >/dev/null 2>&1 || true
            fi ;;
    esac
}

copy() {
    if command -v pbcopy >/dev/null 2>&1; then printf '%s' "$1" | pbcopy
    elif command -v clip.exe >/dev/null 2>&1; then printf '%s' "$1" | clip.exe
    elif command -v wl-copy >/dev/null 2>&1; then printf '%s' "$1" | wl-copy
    elif command -v xclip >/dev/null 2>&1; then printf '%s' "$1" | xclip -selection clipboard
    else return 1
    fi
}

setup_required() {
    curl -fsS --max-time 5 -H 'X-Hostlight-Client: try-local' "http://127.0.0.1:$1/api/v1/auth/session" 2>/dev/null \
        | grep -q '"setup_required":true'
}

cmd_start() {
    echo "${B}Hostlight ${VERSION}: try it locally${N}"
    check_docker
    get_compose
    make_env
    local port code url
    port="$(env_get HOSTLIGHT_PORT)"
    code="$(env_get HOSTLIGHT_SETUP_CODE)"

    info "Starting Hostlight, ClickHouse and PostgreSQL (the first run downloads about 1 GB of images)"
    if ! dc up -d --wait --wait-timeout 300 server demo-logs; then
        echo "--- last lines of the server log ---" >&2
        dc logs --no-log-prefix --tail 40 server >&2 || true
        die "the stack did not become healthy. More: docker compose --project-directory ${DIR} logs server clickhouse postgres"
    fi
    ok "dashboard ready on http://127.0.0.1:${port}"

    if [[ -z "$(dc ps -a -q agent 2>/dev/null)" ]]; then
        info "Connecting the demo agent"
        local token
        token="$(dc exec -T server /app/hostlight-server enrollment-token create --description "try-local demo agent" 2>/dev/null | grep -oE 'hlet_[A-Za-z0-9_-]+' | head -n1 || true)"
        [[ -n "${token}" ]] || die "could not create an enrollment token. Look at: docker compose --project-directory ${DIR} logs server"
        env_set HOSTLIGHT_ENROLLMENT_TOKEN "${token}"
    fi
    dc up -d agent >/dev/null 2>&1 || dc up -d agent
    ok "demo agent started: host \"docker-host\" appears within a minute"

    url="http://127.0.0.1:${port}"
    echo
    echo "${G}${B}Hostlight is running.${N}"
    echo
    if setup_required "${port}"; then
        echo "  Open ${B}${url}${N} and create your administrator account with this setup code:"
        echo
        echo "      ${B}${code}${N}"
        copy "${code}" && echo "      (copied to the clipboard)"
        echo
        open_browser "${url}/setup#code=${code}"
    else
        echo "  Open ${B}${url}${N} and sign in."
        open_browser "${url}"
    fi
    echo "  What you get: live charts for the machine Docker runs on, sample logs from three services"
    echo "  (checkout, nginx, worker) with search and live tail, and the default alert rules."
    echo
    echo "  Stop:    curl -fsSL https://raw.githubusercontent.com/${REPO}/${REF}/scripts/try-local.sh | bash -s -- stop"
    echo "  Remove:  curl -fsSL https://raw.githubusercontent.com/${REPO}/${REF}/scripts/try-local.sh | bash -s -- remove"
    echo "  Or with Docker directly: cd ${DIR} && docker compose stop"
    echo
    echo "  Ready for real servers? https://github.com/${REPO}#quick-start"
}

need_dir() { [[ -f "${DIR}/compose.yaml" ]] || die "nothing to do: Hostlight was not started from ${DIR}"; }

case "${CMD}" in
    start) cmd_start ;;
    stop) need_dir; dc stop; ok "stopped; data kept. Start again with the same command." ;;
    remove|down|uninstall) need_dir; dc down --volumes --remove-orphans; rm -f "${DIR}/compose.yaml" "${DIR}/.env"; rmdir "${DIR}" 2>/dev/null || true; ok "removed Hostlight and its data" ;;
    status) need_dir; dc ps ;;
    setup-code) need_dir; env_get HOSTLIGHT_SETUP_CODE ;;
    -h|--help|help) sed -n '2,25p' "$0" 2>/dev/null | sed 's/^# \{0,1\}//' || true ;;
    *) die "unknown command ${CMD}: use start, stop, remove, status or setup-code" ;;
esac
