#!/usr/bin/env bash
# Backs up a running Hostlight Compose stack into one directory:
#   postgres.dump   users, agents, alert rules, channels (pg_dump custom format)
#   clickhouse/     metrics and logs (ClickHouse BACKUP DATABASE)
#   env             deploy/compose/.env, including HOSTLIGHT_SECRET_KEY (mode 0600)
#   manifest.json   time, row counts, server image
# Without HOSTLIGHT_SECRET_KEY the saved notification channels cannot be decrypted
# after a restore, so the env file is part of the backup: store it as a secret.
#
# Usage: scripts/backup.sh [DEST_DIR]      (default ./backups/hostlight-<UTC time>)
#        COMPOSE_EXTRA="-f other.yaml"     extra compose files
# An installed server (scripts/install-server.sh) runs this as `hostlight backup`,
# which sets HOSTLIGHT_COMPOSE_FILE and HOSTLIGHT_ENV_FILE to the installed files.
# PostgreSQL and ClickHouse are dumped one after the other while the server keeps
# running, so data that arrives in between may be in one and not the other.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
compose_file="${HOSTLIGHT_COMPOSE_FILE:-${root}/deploy/compose/compose.yaml}"
env_file="${HOSTLIGHT_ENV_FILE:-${root}/deploy/compose/.env}"
name="hostlight-$(date -u +%Y%m%dT%H%M%SZ)"
dest="${1:-${PWD}/backups/${name}}"
# shellcheck disable=SC2086
dc() { docker compose --env-file "${env_file}" -f "${compose_file}" ${COMPOSE_EXTRA:-} "$@"; }
[[ -f "${env_file}" ]] || { echo "no ${env_file}: is this the install directory?" >&2; exit 1; }
set -a
# shellcheck disable=SC1090
source "${env_file}"
set +a
ch() { dc exec -T clickhouse clickhouse-client --user hostlight --password "${CLICKHOUSE_PASSWORD}" --database hostlight --query "$1"; }

[[ ! -e "${dest}" ]] || { echo "${dest} already exists" >&2; exit 1; }
mkdir -p "${dest}"
chmod 0700 "${dest}"

echo "==> PostgreSQL"
dc exec -T postgres pg_dump -U hostlight -d hostlight -Fc >"${dest}/postgres.dump"

echo "==> ClickHouse"
# A new volume is owned by root; ClickHouse runs as its own user.
dc exec -T -u 0 clickhouse chown clickhouse:clickhouse /backups
ch "BACKUP DATABASE hostlight TO File('/backups/${name}/')" >/dev/null
dc cp "clickhouse:/backups/${name}" "${dest}/clickhouse" >/dev/null
dc exec -T -u 0 clickhouse rm -rf "/backups/${name}"

install -m 0600 "${env_file}" "${dest}/env"
python3 - "${dest}/manifest.json" "$(ch "SELECT count() FROM metric_samples")" "$(ch "SELECT count() FROM logs")" \
    "$(dc exec -T postgres psql -U hostlight -d hostlight -Atc 'SELECT count(*) FROM agents')" \
    "$(dc images server --format json 2>/dev/null | head -c 2000 || true)" <<'PY'
import json, sys, datetime
path, samples, logs, agents, image = sys.argv[1:6]
manifest = {
    "format": 1,
    "created_at": datetime.datetime.now(datetime.timezone.utc).isoformat(),
    "metric_samples": int(samples),
    "logs": int(logs),
    "agents": int(agents),
    "server_image": image.strip(),
}
json.dump(manifest, open(path, "w"), indent=2)
PY
du -sh "${dest}" | awk '{print "==> Backup written: " $2 " (" $1 ")"}'
