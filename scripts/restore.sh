#!/usr/bin/env bash
# Restores a backup made by scripts/backup.sh into the Compose stack. It REPLACES
# the current PostgreSQL and ClickHouse data (the server is stopped meanwhile).
#
# On a new machine: copy the backup's env file to deploy/compose/.env first (it
# holds HOSTLIGHT_SECRET_KEY and the database passwords), start the stack with
# `docker compose ... up -d --wait`, then run this script.
#
# Usage: scripts/restore.sh BACKUP_DIR [--yes]
# An installed server (scripts/install-server.sh) runs this as `hostlight restore`,
# which sets HOSTLIGHT_COMPOSE_FILE and HOSTLIGHT_ENV_FILE to the installed files.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
compose_file="${HOSTLIGHT_COMPOSE_FILE:-${root}/deploy/compose/compose.yaml}"
env_file="${HOSTLIGHT_ENV_FILE:-${root}/deploy/compose/.env}"
src="${1:?usage: restore.sh BACKUP_DIR [--yes]}"
src="$(cd "${src}" && pwd)"
# shellcheck disable=SC2086
dc() { docker compose --env-file "${env_file}" -f "${compose_file}" ${COMPOSE_EXTRA:-} "$@"; }
for f in postgres.dump clickhouse manifest.json; do
    [[ -e "${src}/${f}" ]] || { echo "${src}/${f} is missing: not a Hostlight backup" >&2; exit 1; }
done
set -a
# shellcheck disable=SC1090
source "${env_file}"
set +a
ch() { dc exec -T clickhouse clickhouse-client --user hostlight --password "${CLICKHOUSE_PASSWORD}" --database default --query "$1"; }

backup_key="$(grep -E '^HOSTLIGHT_SECRET_KEY=' "${src}/env" 2>/dev/null | cut -d= -f2- || true)"
if [[ -n "${backup_key}" && "${backup_key}" != "${HOSTLIGHT_SECRET_KEY:-}" ]]; then
    echo "WARNING: HOSTLIGHT_SECRET_KEY in ${env_file} differs from the backup's." >&2
    echo "         Saved notification channels will not decrypt. Copy ${src}/env to ${env_file} first." >&2
    [[ "${2:-}" == "--yes" ]] || { echo "Stopping. Re-run with --yes to restore anyway." >&2; exit 1; }
fi
if [[ "${2:-}" != "--yes" ]]; then
    { : </dev/tty; } 2>/dev/null || { echo "no terminal to confirm on: re-run with --yes" >&2; exit 1; }
    read -r -p "Replace all Hostlight data with ${src}? Type 'restore' to continue: " answer </dev/tty
    [[ "${answer}" == restore ]] || { echo "Cancelled."; exit 1; }
fi

name="restore-$(date -u +%Y%m%dT%H%M%SZ)"
echo "==> Stopping the server"
dc stop server >/dev/null

echo "==> PostgreSQL"
dc exec -T postgres psql -U hostlight -d postgres -v ON_ERROR_STOP=1 -q \
    -c "DROP DATABASE IF EXISTS hostlight WITH (FORCE)" -c "CREATE DATABASE hostlight OWNER hostlight"
dc exec -T postgres pg_restore -U hostlight -d hostlight --no-owner --exit-on-error <"${src}/postgres.dump"

echo "==> ClickHouse"
dc cp "${src}/clickhouse" "clickhouse:/backups/${name}" >/dev/null
dc exec -T -u 0 clickhouse chown -R clickhouse:clickhouse "/backups/${name}"
ch "DROP DATABASE IF EXISTS hostlight SYNC"
ch "RESTORE DATABASE hostlight FROM File('/backups/${name}/')" >/dev/null
dc exec -T -u 0 clickhouse rm -rf "/backups/${name}"

echo "==> Starting the server"
dc start server >/dev/null
for _ in $(seq 1 120); do
    bind="${HOSTLIGHT_BIND:-127.0.0.1}"; [[ "${bind}" != 0.0.0.0 ]] || bind=127.0.0.1
    if curl -fs -o /dev/null "http://${bind}:8080/readyz"; then
        echo "==> Restored from ${src}"
        exit 0
    fi
    sleep 1
done
echo "the server did not become ready; see: docker compose logs server" >&2
exit 1
