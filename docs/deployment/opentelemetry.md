# Sending data from OpenTelemetry SDKs and Collectors

Hosts running the Hostlight agent need nothing from this page. Use an **API key**
(ingest key) when an application instrumented with an OpenTelemetry SDK, or an
OpenTelemetry Collector, should send metrics or logs to Hostlight.

## Create a key

In the web UI, an admin opens **Administration > API keys** and selects
**Create key**. Give each application or Collector its own key so it can be
revoked on its own. The key (`hlik_...`) is shown once; Hostlight stores only
its SHA-256 hash.

From the command line on the server:

```bash
docker compose -f deploy/compose/compose.yaml exec server /app/hostlight-server ingest-keys create checkout-service
docker compose -f deploy/compose/compose.yaml exec server /app/hostlight-server ingest-keys list
docker compose -f deploy/compose/compose.yaml exec server /app/hostlight-server ingest-keys revoke <id>
```

A key can only send metrics and logs (OTLP `/v1/metrics`, `/v1/logs` and the
gRPC services). It cannot read data, sign in or act as an agent. Revoking a key
refuses it at once on the server that revoked it (within 60 seconds on other
server instances, which cache key lookups). "Last used" is updated at most
once a minute per server.

## OpenTelemetry SDK

Any SDK that supports the standard exporter variables:

```bash
OTEL_EXPORTER_OTLP_ENDPOINT=https://hostlight.example.com
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_HEADERS="Authorization=Bearer hlik_..."
OTEL_SERVICE_NAME=checkout
```

The endpoint is the server's base URL (port 8080, or 4318 for OTLP/HTTP only);
the SDK appends `/v1/metrics` and `/v1/logs`. For gRPC, use port 4317 and
`OTEL_EXPORTER_OTLP_PROTOCOL=grpc`.

## OpenTelemetry Collector

```yaml
exporters:
  otlp_http/hostlight:          # Collector releases before the rename call this exporter otlphttp
    endpoint: https://hostlight.example.com
    headers:
      Authorization: "Bearer ${env:HOSTLIGHT_INGEST_KEY}"

service:
  pipelines:
    metrics:
      receivers: [otlp]
      exporters: [otlp_http/hostlight]
    logs:
      receivers: [otlp]
      exporters: [otlp_http/hostlight]
```

## What you get in v0.1

- **Logs** sent with a key appear in **Logs** search, facets and live tail,
  under their `service.name` and `host.name`.
- **Metrics** are stored with their resource attributes, and the same limits
  and retention as agent metrics apply. The v0.1 dashboard charts only hosts
  that run the agent, so SDK metrics are not charted yet.
- A sender cannot claim to be an agent: a `hostlight.agent.id` attribute sent
  with an ingest key is dropped.
- Traces are not accepted yet (distributed tracing is planned).
