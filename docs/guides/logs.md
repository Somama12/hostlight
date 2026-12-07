# Logs

The agent follows log files and the systemd journal, and sends each line as an
OpenTelemetry log record. The server stores them in ClickHouse with a full-text
index. On the **Logs** page you can search, filter by host, service, source and
level, see a volume chart, open a record's details, and live-tail new records.

![Logs explorer](../assets/screenshots/logs-search.png)

## Collect logs

Log collection is off until you configure it. In `/etc/hostlight/agent.yaml`:

```yaml
logs:
  files:
    - paths: ["/var/log/nginx/*.log"]
      service: nginx                 # default: the file name without .log
    - paths: ["/var/log/myapp/*.log"]
      exclude: ["*debug*"]
      start_at: end                  # end (default) or beginning, for files present at the first start
      multiline_start: '^\d{4}-\d{2}-\d{2}'   # lines that do not match join the previous record (stack traces)
      attributes:
        team: payments
  journald:
    enabled: true                    # needs journalctl and the systemd-journal group
    units: ["nginx.service"]         # empty: the whole journal
```

Restart the agent (`sudo systemctl restart hostlight-agent`). Or, without a
file: `HOSTLIGHT_LOG_FILES=/var/log/app/*.log,/var/log/nginx/*.log` and
`HOSTLIGHT_JOURNALD=true`.

The packaged systemd unit runs the agent as the `hostlight` user in the `adm`
and `systemd-journal` groups, which can read `/var/log` on Debian and Ubuntu and
the whole journal. For files only root can read, give the `hostlight` user
access (for example with an ACL: `sudo setfacl -m u:hostlight:r /var/log/app.log`).

### What the agent guarantees

- **Rotation**: files are tracked by device, inode and a fingerprint of their
  first kilobyte, so rename-and-create and copy-truncate rotation are both
  followed without losing or repeating lines.
- **No loss, no duplicates**: batches are written to a disk spool
  (`state_dir/logs`, up to 256 MiB) before they are sent, with the file
  positions. If the server or the network is down, or the agent restarts,
  sending resumes where it stopped. Retried batches carry the same id, and the
  server stores them once.
- **Severity** is read from the line: `level=warn`, `"level":"error"`, `[ERROR]`,
  or a level word near the start. journald priorities map directly.
- **JSON lines**: when a whole line is one JSON object, the server takes the
  message from `message`, `msg`, `@m`, `@mt` or `log`, the level from `level`,
  `severity`, `lvl`, `@l`, `log.level`, `levelname` or `loglevel` (names, or
  pino/bunyan numbers), and the other fields become attributes (nested objects
  flattened with dots, e.g. `http.status`).

Each record carries `service.name`, `host.name`, the file path (`log.file.path`)
or journald fields, and a source: the file path, `journald`, or `otlp` for
records from an OpenTelemetry SDK or Collector.

## Search

Type into the search box; the URL keeps the query, so you can share it.

| Syntax | Matches |
|---|---|
| `timeout` | Records whose message contains "timeout" anywhere, case-insensitive |
| `"connection refused"` | The exact phrase |
| `-healthz`, `-"GET /healthz"` | Excludes records containing the word or phrase |
| `host:web-01` | Records from that host (repeat for any of several: `host:web-01 host:web-02`) |
| `service:nginx`, `source:journald` | Records from that service or source |
| `level:warn` | Warn and more severe (`trace`, `debug`, `info`, `warn`, `error`, `fatal`) |
| `@customer:c-1001`, `-@customer:c-1001` | Records with (or without) that attribute value |

Combine them: `service:checkout level:error "payment declined" -@customer:test`.
Values with spaces go in quotes. Up to 10 terms and 20 values per search.

The host, service, source and level pickers above the results list the values
seen in the current time range, with counts. Click a record to see all its
attributes.

## Live tail

Select **Live tail** to see new records as they arrive (within about a second),
filtered by the same search. If your browser falls behind a very busy stream,
the page shows how many lines were skipped rather than slowing the server.
At most 32 live tails can be open per server.

![Live tail](../assets/screenshots/logs-live.png)

## Alerts on logs

A "Log search" alert rule counts the records that match a search over a window
and fires when the count crosses the threshold, for example more than 3
`service:checkout level:error payment` records in 5 minutes. See the
[alerting guide](alerting.md).

## Retention

Logs are kept for 7 days by default. Admins change this under
**Administration > Data retention** (1 to 365 days); it applies at once, and whole days
past the limit are dropped. That page also shows how much disk the logs use.

## Limits

- Bodies longer than 64 KiB are cut and marked `hostlight.truncated=true`.
- Records older than 7 days, or more than an hour in the future, are refused.
- JSON is parsed only when the whole line is one object (not JSON after a
  timestamp prefix).
- Live tail works with a single server instance (the only supported setup in
  v0.1).
