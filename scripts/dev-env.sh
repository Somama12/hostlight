#!/usr/bin/env bash
# Creates deploy/compose/.env with random development passwords.
# Never overwrites an existing file. The file is git-ignored.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
env_file="${repo_root}/deploy/compose/.env"

if [[ -e "${env_file}" ]]; then
  echo "${env_file} already exists; leaving it unchanged." >&2
  exit 0
fi

gen() { openssl rand -hex 24; }

umask 077
cat > "${env_file}" <<ENV
# Local development credentials, generated $(date -u +%Y-%m-%dT%H:%M:%SZ).
CLICKHOUSE_PASSWORD=$(gen)
POSTGRES_PASSWORD=$(gen)
# Encrypts notification channel settings (webhook URLs) at rest. Keep it with your backups:
# without it, saved channels must be entered again.
HOSTLIGHT_SECRET_KEY=$(gen)
ENV

echo "Created ${env_file}"
