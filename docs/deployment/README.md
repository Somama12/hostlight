# Deployment

| Guide | |
|---|---|
| [Install](install.md) | Server with Docker Compose, HTTPS, agent packages, logs, notifications, upgrades |
| [Configuration reference](configuration.md) | Every server and agent setting, ports |
| [Backup and restore](backup-restore.md) | `scripts/backup.sh`, `scripts/restore.sh`, what a backup contains |
| [OpenTelemetry](opentelemetry.md) | Sending metrics and logs from OpenTelemetry SDKs and Collectors with an API key |
| [Troubleshooting](../troubleshooting.md) | Symptoms, causes and fixes |

Health endpoints: `GET /healthz` (the process is up) and `GET /readyz`
(PostgreSQL and ClickHouse are reachable; 503 otherwise). The server container
has a Docker health check that uses `/healthz`.
