# API reference

JSON in `snake_case`, timestamps in ISO-8601 UTC, errors as RFC 9457 problem
details (with a `trace_id` correlation id). Design: sections 4.3 and 5 of
[`context/system-design.md`](../../context/system-design.md). A generated
OpenAPI document is still to come.

> The query endpoints have no authentication yet. Keep them on a private
> network (see the security note in the README).

## Hosts and metrics (dashboard)

| Endpoint | Purpose |
|---|---|
| `GET /api/v1/hosts?limit=50&cursor=...` | Enrolled hosts ordered by name: inventory, `status` (`online`, `stale`, `offline`, `pending`, `revoked`), `last_seen_at`, and `summary` with the latest CPU, memory, swap, load, uptime and file system values. `limit` 1 to 200; pass `next_cursor` to get the next page. |
| `GET /api/v1/hosts/{id}` | One host with identity details (machine id, OS, kernel, CPU) and its latest values. |
| `GET /api/v1/hosts/{id}/metrics` | Metric names, units and types stored for the host. |
| `GET /api/v1/hosts/{id}/timeseries` | Chart data, see below. |

`summary` fields are `null` when there is no sample in the last 15 minutes ("no
data", which is different from 0). When ClickHouse cannot be reached, the host
endpoints still answer from the inventory with `metrics_available: false`, a
message in `warnings`, and `summary: null`.

### Time series

```text
GET /api/v1/hosts/{id}/timeseries?metric=system.network.io&group_by=network.io.direction&range=6h
```

| Parameter | |
|---|---|
| `metric` | Metric name, repeat for up to 5 metrics. |
| `range` | `15m`, `1h`, `6h`, `24h`, `7d` or any `<n>s/m/h/d` up to 15 days, ending now. |
| `from`, `to` | Instead of `range`: ISO-8601 timestamps with a time zone. `to` defaults to now. |
| `step` | Bucket width such as `30s` or `5m` (at least 5 s, at most 1500 points). Default: chosen for about 240 points, at least 30 s. |
| `group_by` | Up to 3 label names, comma-separated. One line per metric and label combination. |
| `agg` | Within a bucket for gauges: `avg` (default), `min`, `max`, `last`. |

Response: `timestamps` (Unix seconds, one per bucket start) and `series`, each
with `metric`, `unit`, `kind` and `values` aligned to `timestamps` (`null` where
there is no data). Kinds:

* `gauge`: the bucket aggregate; series in one group are averaged.
* `sum` (up-down counters such as bytes used): series in one group are summed.
* `rate` (monotonic counters): per-second rate, unit gets `/s`. Computed from the
  last sample of the previous bucket or, without one, from the samples inside
  the bucket. Counter resets count as growth from zero. Rates are never
  averaged across a gap.

Limits: 500 stored series per query (422 beyond), 50 lines in the response
(`truncated: true` beyond). Errors: 400 invalid parameters, 404 unknown host,
503 with `Retry-After` when ClickHouse or PostgreSQL is unavailable.

## Ingestion and agents

| Endpoint | Auth | Purpose |
|---|---|---|
| `POST /v1/metrics` (ports 8080, 4318) | `Authorization: Bearer hlak_...` | OTLP/HTTP metrics, `application/x-protobuf` or `application/json`, optional `Content-Encoding: gzip`, optional `X-Hostlight-Batch-Id` for idempotent retries |
| `opentelemetry.proto.collector.metrics.v1.MetricsService/Export` (port 4317) | `authorization: Bearer hlak_...` metadata | OTLP/gRPC metrics |
| `POST /api/v1/agents/enroll` | enrollment token in the body | `{"token", "agent_version", "host": {...}}` returns `{"agent_id", "agent_key"}` |
| `POST /api/v1/agents/heartbeat` | agent key | host details and agent health |
| `GET /healthz`, `GET /readyz` | none | liveness, readiness |

Ingestion answers 503 with `Retry-After` when storage is unavailable; OTLP
partial success reports refused data points. The server sets the
`hostlight.agent.id` attribute of every series to the authenticated agent,
whatever the sender put there.
