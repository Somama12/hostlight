# Hostlight

> **Status: pre-alpha, foundation stage.** There is no runnable product yet.
> This repository currently contains the product plan, architecture and project
> configuration. See [`context/progress-track.md`](context/progress-track.md).

Self-hosted, open-source observability for small teams: metrics, logs and alerts
in minutes, built on OpenTelemetry.

## Why

* **Simple to run.** One application server plus ClickHouse and PostgreSQL, installed
  with Docker Compose. Target: the full stack on a 2 vCPU / 4 GB VM.
* **Standards-based.** Everything is ingested over OpenTelemetry (OTLP). Use our
  agent, any OpenTelemetry SDK, or an OpenTelemetry Collector.
* **Nothing held back.** No enterprise edition. SSO, roles and audit logs are planned
  for the open-source core.

## Planned for the first release

* Linux host agent with one-command enrollment
* Automatic host dashboards: CPU, memory, disk, network
* Centralized log search
* Threshold alerts with email, Slack, Microsoft Teams and webhook notifications

Tracing and APM follow. See the roadmap in
[`context/progress-track.md`](context/progress-track.md).

## Development

Only the development databases exist so far:

```bash
./scripts/dev-env.sh
docker compose -f deploy/compose/compose.dev.yaml up -d --wait
```

See [`docs/development/`](docs/development/README.md).

## Documentation

| | |
|---|---|
| Product overview | [`context/project-overview.md`](context/project-overview.md) |
| Architecture and decisions | [`context/system-design.md`](context/system-design.md) |
| Design system | [`context/theme.md`](context/theme.md) |
| Docs index | [`docs/`](docs/README.md) |

## Contributing

Contributions are welcome once the foundation is in place. Read
[CONTRIBUTING.md](CONTRIBUTING.md) and the [Code of Conduct](CODE_OF_CONDUCT.md).
Report security issues privately as described in [SECURITY.md](SECURITY.md).

## License

[Apache License 2.0](LICENSE).
