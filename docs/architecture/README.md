# Architecture

Hostlight is a modular monolith: one ASP.NET Core server process does
ingestion, queries, alerting and serves the web UI; a Go agent runs on every
monitored host. Telemetry lives in ClickHouse; users, agents, alert rules and
state live in PostgreSQL.

```mermaid
flowchart LR
    subgraph Hosts["Linux hosts"]
        A["hostlight-agent<br/>/proc, /sys, log files, journald"]
    end
    O["OpenTelemetry SDKs<br/>and Collectors"]
    U["Browser"]
    subgraph Server["Docker Compose on one machine"]
        P["TLS reverse proxy<br/>(yours)"]
        S["hostlight-server<br/>OTLP ingestion · REST API · alerting · web UI"]
        CH[("ClickHouse<br/>metrics and logs")]
        PG[("PostgreSQL<br/>users, agents, rules,<br/>alert state, audit log")]
    end
    N["Email · Slack · Teams · webhooks"]
    A -- "OTLP/HTTP + agent key" --> P
    O -- "OTLP + API key" --> P
    U -- "HTTPS" --> P
    P --> S
    S --> CH
    S --> PG
    S -- "notifications" --> N
```

| Component | Built with | Responsibilities |
|---|---|---|
| Agent | Go, one static binary | Reads host metrics from `/proc` and `/sys` every 15 s, follows log files and the journal, buffers in memory (metrics) and on disk (logs), sends OTLP/HTTP protobuf with retries and batch ids |
| Server | ASP.NET Core (.NET 10) | OTLP/HTTP and gRPC ingestion with limits and deduplication; REST API; sign-in and roles; alert evaluation every 30 s and an outbox for notifications; serves the React UI |
| Web UI | React, TypeScript, Vite, uPlot | Hosts, host charts, logs and live tail, alerts, administration |
| ClickHouse | 26.8 | Metric series and samples (15 days), logs with a text index (7 days by default) |
| PostgreSQL | 18 | Control plane: users and sessions, agents and keys, alert rules, state, history, channels, outbox, audit log |

Why it is built this way: the
[architecture decision records](decisions.md). Security design: the
[threat model](../security/threat-model.md). Web UI rules: the
[UI design system](../development/ui-design.md).
