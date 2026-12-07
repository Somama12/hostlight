# Alerting

Alert rules run inside the server every 30 seconds. When a rule's condition
holds for its "for" duration, the alert **fires** and Hostlight notifies the
rule's channels; when the condition clears, the alert **resolves** and they are
notified again. Everything is on the **Alerts** pages: active alerts, history,
rules, silences and channels.

![Alerts](../assets/screenshots/alerts-active.png)

## Rules you get on day one

| Rule | Condition | Severity |
|---|---|---|
| Host not reporting | No metrics or heartbeat from the agent for 5 minutes | critical |
| High CPU usage | CPU busy above 90 % on average over 5 minutes, for 10 minutes | warning |
| High memory usage | Memory in use above 90 %, for 10 minutes | warning |
| Disk almost full | A file system more than 90 % full, for 5 minutes (one alert per mount point) | warning |
| Disk full | A file system more than 97 % full | critical |

They apply to every host and notify every channel marked "send all alerts".
Change or turn them off on the **Rules** page (admins).

## Write a rule

**Alerts > Rules > New rule** (admins). The form shows the rule as a sentence
while you type, for example "CPU usage above 85 % (average over 5 min) for 10 min".

| Field | Meaning |
|---|---|
| Signal | What to watch (below) |
| Aggregation and window | How samples are combined: average, max, min or last value over 1 minute to 24 hours |
| Operator and threshold | Above or below; percent signals take 0 to 100 |
| For | How long the condition must hold before the alert fires (0 = at once); until then the alert is **pending** |
| Hosts | Empty = all hosts |
| Channels | Who is notified, in addition to channels that receive all alerts |
| Notify while firing | Optional reminders while the alert keeps firing (every 30 minutes to every day in the form; 5 minutes to 7 days through the API), titled `[STILL FIRING]` |

| Signal | Value |
|---|---|
| Host not reporting | Seconds since the agent last sent metrics or a heartbeat |
| CPU usage | Share of CPU time not idle, all CPUs |
| Memory usage | Memory in use as a share of total ([definition](metrics.md#memory)) |
| Swap usage | Swap in use as a share of total; hosts without swap are skipped |
| Disk usage | Per file system, as `df` reports it; one alert per mount point |
| Load per CPU | 5-minute load average divided by the number of CPUs |
| Any metric | Any gauge metric, one alert per series; narrow it with label filters |
| Log search | Number of log records matching a [Logs search](logs.md#search) over the window, e.g. `service:api level:error`; one alert per rule |

A rule whose host stops sending data goes to **no data** instead of resolving,
so an outage does not look like recovery. A rule that has not run yet shows
"Not checked yet"; one that fails (for example while ClickHouse is down) shows
"Check failed" with the reason, and keeps its previous state.

## Channels

**Alerts > Channels** (admins). Use **Test** to send a test message right away.

| Type | Setup |
|---|---|
| Email | Set `SMTP_HOST` and `SMTP_FROM` (and credentials if needed) in `deploy/compose/.env` ([configuration](../deployment/configuration.md#email-smtp)), then add the recipients. |
| Slack | Create an [incoming webhook](https://api.slack.com/messaging/webhooks) for a channel and paste its URL. Messages use Block Kit, with an emoji per state and a link back to Hostlight. |
| Microsoft Teams | In the Teams channel, add the Workflows template "Post to a channel when a webhook request is received" and paste its URL. Hostlight sends an Adaptive Card. (Office 365 connectors are retired by Microsoft and not supported.) |
| Webhook | Any HTTP or HTTPS endpoint (use HTTPS outside a private network); optional signing secret. Payload below. |

Channel URLs and secrets are encrypted at rest with `HOSTLIGHT_SECRET_KEY` and
never shown again after saving (only `scheme://host/…`). Slack, Teams and
webhook URLs must point to public internet addresses; to post to a service on
your own network, list it in `HOSTLIGHT_ALLOWED_PRIVATE_TARGETS`. Redirects are
not followed.

### Webhook payload

`POST` with `Content-Type: application/json`:

```json
{
  "version": 1, "status": "firing", "rule_id": "...", "rule_name": "High CPU usage",
  "severity": "warning", "summary": "CPU usage 95.2 % (above 90 %) on web-01",
  "host_id": "...", "host_name": "web-01", "labels": { "host_id": "...", "host_name": "web-01" },
  "value": 95.2, "threshold": 90, "operator": "above", "unit": "percent",
  "started_at": "2026-12-06T05:00:00Z", "url": "https://hostlight.example.com/hosts/...",
  "sent_at": "2026-12-06T05:10:00Z"
}
```

`status` is `firing`, `resolved` (with `resolved_at`) or `test`; reminders are
`firing` with `"repeat": true`. With a signing secret, the request has
`X-Hostlight-Signature: sha256=<hex HMAC-SHA256 of the raw body>`. Verify it
before trusting the body, for example in Python:

```python
import hmac, hashlib
def valid(secret: bytes, body: bytes, header: str) -> bool:
    expected = "sha256=" + hmac.new(secret, body, hashlib.sha256).hexdigest()
    return hmac.compare_digest(expected, header)
```

### Delivery

- Notifications go through an outbox in PostgreSQL, so a restart does not lose
  them. Delivery is **at least once**: after a crash a receiver may see a
  message twice.
- Each channel receives its notifications **in order**: if a firing message
  fails, the matching resolved message waits behind it, so a receiver never ends
  up showing a resolved alert as firing.
- Failures are retried with backoff (30 seconds, doubling, at most 1 hour) and
  given up after 10 attempts (about 4 hours). Failed deliveries and their errors
  are listed for admins (`GET /api/v1/alerts/deliveries?status=failed`).
- Channels are sent to in parallel, so one slow endpoint does not delay others.

## Silences

On **Alerts**, **Silence** an alert for a rule, a host, or both, from 5 minutes
to 30 days (admins). While a silence matches, firing messages and reminders are
not sent and the alert is marked silenced. **If the firing message had already
been sent before the silence, the resolved message is still sent**, so no
receiver is left believing the problem continues. End a silence early from
**Alerts > Silences**.

## History

**Alerts > History** lists every state change (pending, firing, resolved, no
data) with values, for 30 days.
