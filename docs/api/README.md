# API reference

The versioned REST API with a generated OpenAPI document comes in M2. What
exists today (details in section 5 and 7 of
[`context/system-design.md`](../../context/system-design.md)):

| Endpoint | Auth | Purpose |
|---|---|---|
| `POST /v1/metrics` (ports 8080, 4318) | `Authorization: Bearer hlak_...` | OTLP/HTTP metrics, `application/x-protobuf` or `application/json`, optional `Content-Encoding: gzip`, optional `X-Hostlight-Batch-Id` for idempotent retries |
| `opentelemetry.proto.collector.metrics.v1.MetricsService/Export` (port 4317) | `authorization: Bearer hlak_...` metadata | OTLP/gRPC metrics |
| `POST /api/v1/agents/enroll` | enrollment token in the body | `{"token", "agent_version", "host": {...}}` returns `{"agent_id", "agent_key"}` |
| `POST /api/v1/agents/heartbeat` | agent key | host details and agent health |
| `GET /healthz`, `GET /readyz` | none | liveness, readiness |

Errors use RFC 9457 problem details. Ingestion answers 503 with `Retry-After`
when storage is unavailable; OTLP partial success reports refused data points.
