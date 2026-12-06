#!/usr/bin/env bash
# Restores a backup made by scripts/backup.sh into the Compose stack. It REPLACES
# the current PostgreSQL and ClickHouse data (the server is stopped meanwhile).
#
# On a new machine: copy the backup's env file to deploy/compose/.env first (it
# holds HOSTLIGHT_SECRET_KEY and the database passwords), start the stack with
# `docker compose ... up -d --wait`, then run this script.
#
# Usage: scripts/restore.sh BACKUP_DIR [--yes]
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
compose_dir="${root}/deploy/compose"
src="${1:?usage: restore.sh BACKUP_DIR [--yes]}"
src="$(cd "${src}" && pwd)"
# shellcheck disable=SC2086
dc() { docker compose -f "${compose_dir}/compose.yaml" ${COMPOSE_EXTRA:-} "$@"; }
for f in postgres.dump clickhouse manifest.json; do
    [[ -e "${src}/${f}" ]] || { echo "${src}/${f} is missing: not a Hostlight backup" >&2; exit 1; }
done
set -a
# shellcheck disable=SC1091
source "${compose_dir}/.env"
set +a
ch() { dc exec -T clickhouse clickhouse-client --user hostlight --password "${CLICKHOUSE_PASSWORD}" --database default --query "$1"; }

backup_key="$(grep -E '^HOSTLIGHT_SECRET_KEY=' "${src}/env" 2>/dev/null | cut -d= -f2- || true)"
if [[ -n "${backup_key}" && "${backup_key}" != "${HOSTLIGHT_SECRET_KEY:-}" ]]; then
    echo "WARNING: HOSTLIGHT_SECRET_KEY in deploy/compose/.env differs from the backup's." >&2
    echo "         Saved notification channels will not decrypt. Copy ${src}/env to deploy/compose/.env first." >&2
    [[ "${2:-}" == "--yes" ]] || { echo "Stopping. Re-run with --yes to restore anyway." >&2; exit 1; }
fi
if [[ "${2:-}" != "--yes" ]]; then
    read -r -p "Replace all Hostlight data with ${src}? Type 'restore' to continue: " answer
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
    if curl -fs -o /dev/null "http://127.0.0.1:8080/readyz"; then
        echo "==> Restored from ${src}"
        exit 0
    fi
    sleep 1
done
echo "the server did not become ready; see: docker compose logs server" >&2
exit 1
