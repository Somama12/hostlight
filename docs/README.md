# Hostlight documentation

## Use Hostlight

| Guide | |
|---|---|
| [Try Hostlight](try-hostlight.md) | On your computer or in GitHub Codespaces, with sample data, before installing |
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
| [Threat model](security/threat-model.md) | Trust boundaries, threats and how they are mitigated |
| [Security review](security/review-v0.1.md) | What was checked, what was fixed, open risks |
| [Known limitations](release/v0.1-known-limitations.md) | What v0.1 does not do |

## Build it

| | |
|---|---|
| [Architecture](architecture/README.md) | Components and data flow |
| [Architecture decisions](architecture/decisions.md) | Why Hostlight is built the way it is (ADR-001 to ADR-018) |
| [Development](development/README.md) | Building, testing, running locally |
| [UI design system](development/ui-design.md) | Tokens and rules for the web UI |
| [Benchmarks](../bench/README.md) | The performance benchmark suite |
| [Release](release/checklist.md) | Release checklist |
