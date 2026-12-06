# Project Overview

> WHAT we are building and WHY. For HOW, see `system-design.md`. For status,
> see `progress-track.md`.

Last updated: 2026-12-06 · Stage: M2.1 (user accounts and sign-in, merged)

## Product name

**Hostlight**, approved by the maintainer on 2026-12-05. Repository: `hostlight`.

Naming history and due diligence (2026-12-05):

* `open-observe` (original proposal) was rejected: it collides with
  [OpenObserve](https://github.com/openobserve/openobserve), a direct competitor
  with about 23k GitHub stars.
* `Heliograph` was approved, then dropped after the check found
  [heliograph.io](https://heliograph.io/), an early-access DevOps product (remote
  command execution with an open-source agent) in an adjacent market.
* `Hostlight` checks found no observability or DevOps product with that name.
  Unrelated or inactive uses exist: a UK non-trading company (Hostlight Limited),
  a GoDaddy-reseller web host storefront (hostlight.net, last updated around 2020),
  a Steam game, a vacation-rental TV app (gethostlight.com), and a 0-star hobby
  Windows network monitor on GitHub (DavFount/Hostlight). The risk of confusion is
  judged low.
* **Not done:** a search of official trademark registers (USPTO, EUIPO, UKIPO).
  These cannot be queried from the environment used for this work. The maintainer
  should run a free USPTO/EUIPO search before investing in a logo or domain.

The name says what the product does first: it puts a light on your hosts.

## Description

Self-hosted, open-source observability for small teams: metrics, logs and alerts
in minutes, built on OpenTelemetry. (Approved repository description.)

Install it with one command, connect your servers in minutes, and see host
health, logs and alerts in one place.

## Vision and mission

* **Vision:** Every team, regardless of budget, can see what its systems are doing
  and fix problems before users notice.
* **Mission:** Ship the simplest serious observability platform: small enough to run
  on a single small VM, standard enough (OpenTelemetry) that users are never locked
  in, and complete enough that small teams don't need a paid SaaS.

## Problem

* Commercial SaaS (Datadog) is powerful but priced per host, per GB and per
  feature. At list price, Infrastructure Pro is $15/host/month, APM from
  $31/host/month on top, logs $0.10/GB ingested plus $1.70 per million events
  indexed. Costs grow unpredictably with usage.
* The Grafana stack (Grafana, Prometheus/Mimir, Loki, Tempo, Alloy) is excellent
  but means operating four or more systems with separate query languages.
* Newer all-in-one open-source tools (SigNoz, OpenObserve) put SSO, advanced RBAC
  and audit logs behind enterprise licenses, and their setup still assumes
  observability expertise.
* Small teams usually want something narrower first: "Are my servers healthy? What
  just broke? Tell me when it breaks again."

## Target audience

Independent developers, small engineering teams and startups (1 to 50 engineers,
5 to 500 hosts), DevOps and backend engineers, and organizations that must keep
telemetry on their own infrastructure.

## Main use cases

1. Watch CPU, memory, disk and network for a fleet of Linux servers across environments.
2. Get alerted (email, Slack, Teams, webhook) when a host or service degrades, and
   when it recovers.
3. Search application and system logs around an incident.
4. Trace slow or failing requests through services instrumented with OpenTelemetry.
5. Build custom dashboards for a team or service.

## Core features (MVP)

Status as of M3 (logs): the agent with token enrollment, metrics ingestion
and storage, the query API, the host dashboards, user accounts, alerting and
log collection with search and live tail are built and tested end to end.

* Linux host agent with one-command enrollment (agent and enrollment built; a
  one-command install script comes with packaging in M5).
* Host inventory and per-host dashboards that appear automatically (built in M2).
* Metrics ingestion over OTLP, storage, querying and charts with time ranges
  (built in M1 and M2).
* Centralized logs with search and filters (built in M3: files and journald,
  full-text search, host/service/source/level filters, live tail).
* Threshold and absence alerts with notifications, recovery messages and history
  (built in M4: default host alert pack, email, Slack, Teams and webhook
  channels, silences; see ADR-017).
* Local user accounts with admin and viewer roles (built in M2.1; editor later).
* Docker Compose installation.

## Planned features (after MVP)

Distributed tracing and APM views, service map, custom dashboards editor, OIDC SSO
and finer RBAC (in the open-source core), Windows and macOS agents, Prometheus
remote-write, log-based alerts, anomaly detection, Helm chart, backup tooling.

## Non-goals (for now)

Recreating all of Datadog; Kubernetes-first operation; SaaS multi-tenancy;
continuous profiling; real-user monitoring and session replay; synthetic
monitoring; security analytics/SIEM; a proprietary query language; an
"enterprise edition" that withholds core features.

## Competitor analysis

Data checked 2026-12-05 (GitHub stars via the GitHub search API).

| Product | Model / license | Strengths | Weaknesses for our audience |
|---|---|---|---|
| **Datadog** | Proprietary SaaS | Broadest feature set, 1,000+ integrations, polished UX | Expensive and unpredictable usage pricing, data leaves your infrastructure |
| **Grafana + Prometheus/Mimir + Loki + Tempo** | AGPL-3.0 (Grafana, Loki), Apache-2.0 (Prometheus). Grafana ~78k stars | Industry standard, huge ecosystem, excellent dashboards | Many systems to run and tune, several query languages, steep learning curve |
| **SigNoz** | Open core (MIT community + proprietary enterprise directory). ~33k stars | OTel-native, metrics/logs/traces in one UI, ClickHouse backend | Heavier stack, ClickHouse learning curve, SSO/advanced features in paid tiers, alerting reported as weaker |
| **OpenObserve** | AGPL-3.0 + enterprise edition. ~23k stars, Rust | Very storage-efficient (Parquet on object storage), single binary | SSO, advanced RBAC, audit trails, and more are enterprise features; smaller community and fewer prebuilt dashboards |
| **Netdata** | GPL-3.0 agent. ~82k stars | Superb zero-config per-host metrics | Per-node focus, no tracing or central log search in the open-source agent |
| **Others** | Uptrace (AGPL), Coroot (Apache-2.0, eBPF), HyperDX/ClickStack (ClickHouse-backed) | Each strong in a niche | Crowded market: we must differentiate sharply or not at all |

Sources: [Datadog pricing breakdown](https://dev.to/khushi_dubey/datadog-pricing-in-2026-166l),
[OpenObserve enterprise features](https://openobserve.ai/docs/enterprise-setup/enterprise-features.md),
[practitioner comparison](https://tianpan.co/forum/t/signoz-openobserve-grafana-which-datadog-alternative-actually-works/224),
[Netdata vs SigNoz vs OpenObserve](https://dev.to/morinaga/netdata-vs-signoz-vs-openobserve-self-hosted-observability-for-indie-projects-1mob).

**Honest assessment:** the open-source observability market is crowded and
well-funded. We will not win on breadth. We can win a specific audience on
specific qualities.

## Product differentiators (to be proven, not claimed)

1. **Five-minute install, small footprint.** Full stack on a 2 vCPU / 4 GB VM.
   Host dashboards and sensible default alerts appear automatically when an agent
   enrolls. Measured and published, not just stated.
2. **Nothing held back.** SSO (OIDC), RBAC and audit logs in the Apache-2.0 core.
   This directly answers the most common complaint about SigNoz and OpenObserve.
3. **Host-first, then apps.** Start where small teams start (servers), then add
   logs and traces on the same OpenTelemetry data model.
4. **First-class .NET experience.** A Hostlight-tuned setup guide and dashboards
   for ASP.NET Core, EF Core and Azure-hosted apps, an area under-served by
   existing open-source tools and aligned with the maintainer's expertise.
5. **Alerting that small teams trust.** Opinionated defaults, recovery
   notifications, deduplication and clear history from the first release.

## Technology stack (approved 2026-12-05, see `system-design.md` ADRs)

| Area | Choice |
|---|---|
| Server | C# / ASP.NET Core on .NET 10 LTS, modular monolith |
| Agent | Go, single static binary, reads `/proc` directly (ADR-013, proposed), OTLP/HTTP protobuf |
| Ingestion protocol | OpenTelemetry Protocol (OTLP) only |
| Telemetry storage | ClickHouse |
| Metadata storage | PostgreSQL (EF Core) |
| Frontend | React + TypeScript + Vite SPA, TanStack Query/Router, Radix UI, uPlot |
| Deployment | Docker Compose (server), native packages + systemd (agent) |
| Testing | xUnit + Testcontainers (.NET), Go `testing`, Vitest, Playwright, k6 |
| CI | GitHub Actions |
| License | Apache-2.0 (approved) |

## Repository structure

```text
hostlight/
├── context/            # the four mandatory knowledge-base files
├── docs/               # architecture, development, deployment, api
├── global.json, Directory.Build.props, Directory.Packages.props   # shared .NET build settings
├── src/
│   ├── server/         # .NET solution (modules listed in system-design.md)      [exists]
│   ├── agent/          # Go module                                              [exists]
│   └── web/            # React SPA; Vitest tests in src/, Playwright tests in e2e/ [exists]
├── tests/
│   ├── server/         # .NET unit and integration test projects                [exists]
│   └── load/           # k6 and OTLP load generators                            (open M1 item)
├── deploy/
│   ├── compose/        # compose.yaml (full stack), compose.dev.yaml (databases) [exists]
│   ├── docker/         # Dockerfiles                                            [exists]
│   └── packaging/      # agent systemd unit and example config [exists]; .deb/.rpm, install script (M5)
├── scripts/            # dev-env.sh, e2e.sh                                     [exists]
└── .github/            # workflows, issue and PR templates
```

Changes from the original proposal: `src/backend|frontend|collector` are named
`server|web|agent` to match what they are. Go and frontend unit tests live next
to their code (language convention), and the Playwright tests live in
`src/web/e2e/` so they share the web app's dependencies; `tests/` holds .NET
test projects and (later) load tests. `infrastructure/` is named `deploy/` because it holds
user-facing deployment artifacts, not our own infrastructure. Folders are created
only when they get real content.

## Product commitments (set by the maintainer, 2026-12-05)

1. ASP.NET Core is the primary backend; Go is used only for the lightweight agent.
2. Modular architecture without unnecessary microservices.
3. The 2 vCPU / 4 GB single-VM deployment is the priority target; every component
   is sized and tested against it.
4. All core features are available in the free, self-hosted edition. There is no
   enterprise edition that holds features back.

## Development principles

Correctness over speed, standards over invention, measure before optimizing,
small reviewed increments, tests and docs are part of "done", no mocks where real
behavior is expected, no secrets in the repository, and these context files stay
true to the code.

## Current development stage

**M2.1, user accounts and sign-in: merged (PR #11).**
On top of M1 (Go agent, enrollment, OTLP ingestion into ClickHouse, inventory in
PostgreSQL) and M2 (Query module and React dashboard with host overview and
per-host charts), the dashboard and its API now require sign-in. A fresh install
asks for a one-time setup code from the server log to create the administrator;
admins add more people as admins or read-only viewers. Sessions are stored in
PostgreSQL and end on sign-out. Verified on a clean Compose stack with the real
agent, in a browser, including ClickHouse and PostgreSQL outages. ADR-013 to
ADR-016 (accounts and sessions) are accepted.
See `progress-track.md` for details and open items.
