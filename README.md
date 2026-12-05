# Hostlight

> **Status: pre-alpha.** The Linux agent and host-metrics ingestion work end to
> end (agent -> OTLP -> server -> ClickHouse). There is no UI or query API yet.
> See [`context/progress-track.md`](context/progress-track.md).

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

## Try it

```bash
./scripts/e2e.sh 40     # Linux + Docker + Go: starts the stack, runs the agent on this machine, checks the stored data
```

Or step by step: [`docs/deployment/`](docs/deployment/README.md). Development
setup: [`docs/development/`](docs/development/README.md).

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
