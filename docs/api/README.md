# API reference

JSON in `snake_case`, timestamps in ISO-8601 UTC, errors as RFC 9457 problem
details (with a `trace_id` correlation id). Design decisions behind the API are
in the [architecture decision records](../architecture/decisions.md). A
generated OpenAPI document is still to come.

## Authentication (ADR-016)

All `/api/v1/...` endpoints except sign-in, setup, session and agent enrollment need a session cookie
(`hostlight_session`, HTTP-only, `SameSite=Strict`), obtained from
`POST /api/v1/auth/login` or the first-run setup. Without a valid session they
answer **401**; with a role that is not allowed, **403**; when PostgreSQL cannot
be reached to check the session, **503** with `Retry-After` (never 401, so a
database outage does not look like a sign-out). Every state-changing request
(POST, PUT, DELETE) on these endpoints must send the header `X-Hostlight-Client`
with any value; requests without it get 403 (CSRF protection).

| Endpoint | Who | Purpose |
|---|---|---|
| `GET /api/v1/auth/session` | anyone | `{ "setup_required": bool, "user": { id, user_name, display_name, role } \| null }` |
| `POST /api/v1/auth/setup` | anyone, only while no user exists | `{ setup_code, user_name, display_name?, password }` creates the first admin and signs in. 401 wrong code, 409 already done, 400 invalid input. |
| `POST /api/v1/auth/login` | anyone | `{ user_name, password }` sets the session cookie. 401 wrong credentials or account locked (5 failures lock for 15 minutes). Rate limit: 20 per minute per client address (429). |
| `POST /api/v1/auth/logout` | anyone | Revokes the session server-side and clears the cookie. 204. |
| `POST /api/v1/auth/password` | signed in | `{ current_password, new_password }`; ends the user's other sessions. 204. |
| `GET /api/v1/users` | admin | All users (never password hashes). |
| `POST /api/v1/users` | admin | `{ user_name, display_name?, password, role: "admin" \| "viewer" }`. 201, 409 if the name exists. |
| `PUT /api/v1/users/{id}/role` | admin | Send `{ "role": "admin" }` or `{ "role": "viewer" }`. Returns 204. A change ends the target’s sessions. Repeating the current role has no effect. Returns 400 for invalid roles, 404 for an unknown user and 409 for a prohibited change. |
| `DELETE /api/v1/users/{id}` | admin | Deletes the user and ends their sessions. 409 for yourself or the last admin. |
| `GET /api/v1/ingest-keys` | admin | API keys for OpenTelemetry SDKs and Collectors: `{ keys: [{ id, name, key_prefix, created_by, created_at, last_used_at, revoked_at }] }`. Never the secret. |
| `POST /api/v1/ingest-keys` | admin | `{ name }` (1 to 128 characters). 201 with `{ key, secret }`; the `hlik_...` secret is returned only here (`Cache-Control: no-store`). 400 for a bad name or more than 100 active keys. |
| `GET /api/v1/audit-events?limit=100&cursor=...&action=...&actor=...` | admin | Audit log, newest first: `{ events: [{ id, at, actor, actor_user_id, ip_address, action, target_type, target_id, target_name, details }], next_cursor }`. `action` is a full action (`user.created`) or an area (`user`). Actions: `auth.setup`, `auth.sign_in`, `auth.sign_in_failed`, `auth.sign_in_locked`, `auth.sign_out`, `auth.password_changed`, `user.created`, `user.role_changed`, `user.deleted`, `user.password_reset`, `ingest_key.created`, `ingest_key.revoked`, `enrollment_token.created`, `agent.enrolled`, `agent.revoked`, `alert_rule.created/updated/deleted`, `channel.created/updated/deleted/tested`, `silence.created`, `silence.ended`. Actor `cli` for management commands, `agent` for enrollment. |
| `GET /api/v1/settings/retention` | admin | `{ logs_days, logs_days_source: "ui" \| "config", logs_days_updated_at, logs_days_updated_by, metrics_days, alert_history_days, audit_days, storage: [{ table, rows, bytes_on_disk }] }`. |
| `PUT /api/v1/settings/retention` | admin | `{ logs_days }` (1 to 365). Applies the ClickHouse TTL at once (whole days are dropped), saves it so it overrides `Logs:RetentionDays`, and records `setting.changed` in the audit log. Returns the new settings. |
| `DELETE /api/v1/ingest-keys/{id}` | admin | Revokes the key. 204, 404 if unknown. Usage: [OpenTelemetry guide](../deployment/opentelemetry.md). |

User names are case-insensitive (stored lower-case), 2 to 64 characters of
letters, digits and `. _ @ + -`. Passwords: 12 to 128 characters, not the user
name, no composition rules.

## Hosts and metrics (dashboard, role viewer or admin)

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

## Alerting (ADR-017)

Viewers can read everything below; changes need the admin role and the
`X-Hostlight-Client` header. PostgreSQL down answers 503 with `Retry-After`.

| Endpoint | Who | Purpose |
|---|---|---|
| `GET /api/v1/alerts/signals` | viewer | What a rule can watch: `host_offline`, `cpu_utilization`, `memory_utilization`, `swap_utilization`, `disk_utilization`, `load_per_cpu`, `metric`, `log_count`, with unit and defaults. |
| `GET /api/v1/alerts/active?host_id=` | viewer | Pending, firing and no-data alerts with value, threshold, host, labels, `silenced`; counts per state. |
| `GET /api/v1/alerts/history?rule_id=&host_id=&cursor=&limit=` | viewer | State changes, newest first (`next_cursor` for paging; 30-day retention). |
| `GET /api/v1/alerts/rules`, `GET /rules/{id}` | viewer | Rules with current counts, `last_evaluated_at` and `last_error`. |
| `POST /api/v1/alerts/rules`, `PUT /rules/{id}`, `DELETE /rules/{id}` | admin | Body: `name, description?, enabled?, severity (critical\|warning\|info), signal, metric? (signal "metric"), query? (signal "log_count": a Logs page search, counted over the window; one alert per rule, 0 when nothing matches; host_ids at most 20), filters? {label: value}, aggregation (avg\|max\|min\|last), window_seconds (60 to 86400), operator (above\|below), threshold, for_seconds (0 to 86400), host_ids? (empty = all), channel_ids?, repeat_interval_seconds? (300 to 604800; null or 0 = notify once)`. Percent thresholds are 0 to 100. 400 invalid, 409 duplicate name. |
| `GET /api/v1/alerts/channels` | viewer | Channels without secrets (`url_hint` shows scheme and host only), `encrypted_at_rest`, `email_configured`. |
| `POST /api/v1/alerts/channels`, `PUT /channels/{id}`, `DELETE /channels/{id}` | admin | `name, type (email\|slack\|teams\|webhook), send_all, enabled, addresses (email), url, secret (webhook signing key)`. On PUT, omitted `url` and `secret` keep the saved values; `secret: ""` removes it. |
| `POST /api/v1/alerts/channels/{id}/test` | admin | Sends a test message now: `{ ok, error }`. |
| `GET /api/v1/alerts/deliveries?status=pending\|sent\|failed` | admin | Outbox: attempts, last error. |
| `GET /api/v1/alerts/silences`, `POST /silences`, `DELETE /silences/{id}` | viewer / admin / admin | `{ rule_id?, host_id?, duration_minutes (5 to 43200), comment }`; DELETE ends a silence now. |

Webhook channels receive `POST` with `Content-Type: application/json`:

```json
{
  "version": 1, "status": "firing", "rule_id": "...", "rule_name": "High CPU usage",
  "severity": "warning", "summary": "CPU usage 95.2 % (above 90 %) on web-1",
  "host_id": "...", "host_name": "web-1", "labels": { "host_id": "...", "host_name": "web-1" },
  "value": 95.2, "threshold": 90, "operator": "above", "unit": "percent",
  "started_at": "2026-12-06T05:00:00Z", "url": "https://hostlight.example.com/hosts/...",
  "sent_at": "2026-12-06T05:10:00Z"
}
```

`status` is `firing`, `resolved` (with `resolved_at`) or `test`. A reminder for
an alert that is still firing (the rule's `repeat_interval_seconds`) is a
`firing` message with `"repeat": true`; its title starts with `[STILL FIRING]`.
No reminders are sent while a silence matches. With a signing
secret, `X-Hostlight-Signature: sha256=<hex HMAC-SHA256 of the raw body>`.
Delivery is at least once: a receiver may see a message twice after a crash.

## Logs (ADR-018, role viewer or admin)

| Endpoint | Purpose |
|---|---|
| `GET /api/v1/logs?q=&range=1h&limit=100&cursor=` | Matching records, newest first, with `next_cursor`. `range` or `from`/`to` (RFC 3339) as for time series; `limit` 1 to 1000. |
| `GET /api/v1/logs/histogram?q=&range=` | Record counts per time bucket (about 60 bars) and per level, for the volume chart. |
| `GET /api/v1/logs/facets?q=&range=` | Top hosts, services, sources and levels with counts for the filters. |
| `GET /api/v1/logs/tail?q=` | Live tail as Server-Sent Events (`event: logs`, JSON array of records; `event: dropped` with a count when the viewer falls behind). At most 32 viewers per server. |

Query language (`q`): words match anywhere in the body, case-insensitive;
`"a phrase"` matches the exact text; `-word` and `-"phrase"` exclude;
`host:`, `service:` and `source:` filter fields (repeat a filter, such as
`host:a host:b`, to match any of several values);
`level:` is a minimum severity (`trace`, `debug`, `info`, `warn`, `error`,
`fatal`; `level:warn` returns warn, error and fatal); `@name:value` matches a record or resource
attribute, `-@name:value` excludes it. Values with spaces go in quotes. Up to 10
terms and 20 values. The search endpoints answer 503 when ClickHouse is down.

## Ingestion and agents

| Endpoint | Auth | Purpose |
|---|---|---|
| `POST /v1/metrics` (ports 8080, 4318) | `Authorization: Bearer hlak_...` (agent key) or `hlik_...` (API key) | OTLP/HTTP metrics, `application/x-protobuf` or `application/json`, optional `Content-Encoding: gzip`, optional `X-Hostlight-Batch-Id` for idempotent retries |
| `opentelemetry.proto.collector.metrics.v1.MetricsService/Export` (port 4317) | `authorization: Bearer hlak_...` or `hlik_...` metadata | OTLP/gRPC metrics |
| `POST /v1/logs` (ports 8080, 4318) | `Authorization: Bearer hlak_...` or `hlik_...` | OTLP/HTTP logs, same encodings and `X-Hostlight-Batch-Id` (a retried batch is stored once) |
| `opentelemetry.proto.collector.logs.v1.LogsService/Export` (port 4317) | `authorization: Bearer hlak_...` or `hlik_...` metadata | OTLP/gRPC logs |
| `POST /api/v1/agents/enroll` | enrollment token in the body | `{"token", "agent_version", "host": {...}}` returns `{"agent_id", "agent_key"}` |
| `POST /api/v1/agents/heartbeat` | agent key | host details and agent health |
| `GET /healthz`, `GET /readyz` | none | liveness, readiness |

Ingestion answers 503 with `Retry-After` (gRPC: `UNAVAILABLE`) when ClickHouse
is unavailable, or when PostgreSQL is down and the key has not been seen since
the server started; keys that were in use before a PostgreSQL outage keep
working through it. Senders should retry 429, 502, 503 and 504 (the OTLP
rule); the Hostlight agent also retries 500 for up to 15 minutes. OTLP partial
success reports refused data points. Any endpoint answers 503 with
`Retry-After` rather than 500 when a database it needs is unreachable. The server sets the
`hostlight.agent.id` attribute of every series to the authenticated agent,
whatever the sender put there.
