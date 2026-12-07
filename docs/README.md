# Hostlight documentation

## Use Hostlight

| Guide | |
|---|---|
| [Install](deployment/install.md) | Server with Docker Compose, HTTPS, agent packages, first sign-in |
| [Host metrics](guides/metrics.md) | What the agent measures, what the dashboard shows, metric reference |
| [Logs](guides/logs.md) | Collecting files and journald, search language, live tail, retention |
| [Alerting](guides/alerting.md) | Default rules, writing rules, email, Slack, Teams and webhook channels, silences |
| [Users, roles and API access](guides/users-and-access.md) | Accounts, roles, sessions, agent and API keys, audit log, REST API from scripts |
| [Troubleshooting](troubleshooting.md) | Symptoms, causes and fixes |

## Operate it

| Reference | |
|---|---|
| [Configuration](deployment/configuration.md) | Every server and agent setting, ports |
| [Backup and restore](deployment/backup-restore.md) | Scripts, what a backup contains, restoring on a new machine |
| [OpenTelemetry](deployment/opentelemetry.md) | Sending metrics and logs from SDKs and Collectors |
| [Server command line](reference/cli.md) | `enrollment-token`, `agents`, `ingest-keys`, `users` |
| [API reference](api/README.md) | REST API, OTLP endpoints, webhook payload |
| [Security review](security/review-v0.1.md) | What was checked, what was fixed, open risks |
| [Known limitations](release/v0.1-known-limitations.md) | What v0.1 does not do |

## Build it

| | |
|---|---|
| [Architecture](architecture/README.md) | Components, data flow, decisions |
| [Development](development/README.md) | Building, testing, running locally |
| [Release](release/checklist.md) | Release checklist and v0.1 status |

The `context/` folder holds the engineering source of truth (design, decisions,
progress); these guides are written for people installing and using Hostlight.
