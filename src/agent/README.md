# hostlight-agent

Go agent that collects Linux host metrics and logs (files and journald) and
sends them to a Hostlight server as OTLP/HTTP protobuf (gzip). Design decisions:
ADR-002, ADR-013, ADR-015 and ADR-018 in
[`docs/architecture/decisions.md`](../../docs/architecture/decisions.md).

## Build and test

```sh
cd src/agent
go test ./...
CGO_ENABLED=0 go build -trimpath -ldflags "-s -w -X main.version=dev" -o hostlight-agent ./cmd/hostlight-agent
```

## Try it without a server

```sh
./hostlight-agent collect          # table of everything the agent sees
./hostlight-agent collect -json    # same, as JSON
```

## Run against a server

```sh
HOSTLIGHT_SERVER_URL=https://hostlight.example.com \
HOSTLIGHT_ENROLLMENT_TOKEN=hlet_... \
HOSTLIGHT_STATE_DIR=/var/lib/hostlight \
./hostlight-agent run
```

On first start the agent exchanges the enrollment token for an agent key and
stores it in `<state_dir>/credentials.json` (mode 0600). Plain `http://` URLs
are refused unless `HOSTLIGHT_INSECURE=true` (local development only).

`deploy/packaging/agent/hostlight-agent.service` is a hardened systemd unit that runs the
agent as the unprivileged `hostlight` user; `deploy/packaging/agent/agent.example.yaml` is
an annotated configuration file.

## Logs

Off by default. List files or enable journald in the configuration (see
`agent.example.yaml`), or set `HOSTLIGHT_LOG_FILES=/var/log/syslog,/var/log/nginx/*.log`
and `HOSTLIGHT_JOURNALD=true`.

* **Files** are polled every second (globs re-matched each time). Rotation by
  rename is followed: the old file is read to its end, then the new one from its
  start. Copy-and-truncate is detected by size and by a fingerprint of the first
  1 KiB, which also tells a reused inode from the old file. Files present at the
  very first start begin at their end (`start_at: end`); files that appear later
  are read from the start. Lines over 64 KiB are cut (`hostlight.truncated=true`);
  `multiline_start` joins stack traces into one record. Severity is detected from
  `level=`, `"level":`, `[ERROR]` or upper-case level words; a leading ISO 8601 or
  syslog timestamp becomes the record time.
* **journald** is read with `journalctl --output=json --follow` (no cgo), so the
  agent needs `journalctl` and the `systemd-journal` group. `PRIORITY` maps to
  severity, `SYSLOG_IDENTIFIER` (or the unit) to `service.name`.
* **Delivery.** Records are batched (up to 2,000 records or 1 s) into a disk
  spool under `<state_dir>/logs/spool`. Each spool file also holds the read
  positions it covers, and the positions are saved to `checkpoints.json` right
  after, so a restart (or crash) resumes exactly after the last spooled record.
  Batches leave the spool only when the server accepted them; retried batches
  keep their id, which the server uses as the ClickHouse deduplication token.
  When the spool is full (`spool_max_bytes`, default 256 MiB) reading pauses and
  the data waits in the files and the journal.

## Metrics

Host metrics use OpenTelemetry semantic-convention names: `system.cpu.time`,
`system.cpu.utilization`, `system.cpu.load_average.{1m,5m,15m}`,
`system.cpu.logical.count`, `system.process.count`, `system.memory.usage`,
`system.memory.utilization`, `system.memory.limit`,
`system.memory.linux.available`, `system.paging.usage`,
`system.paging.utilization`, `system.uptime`, `system.filesystem.usage`,
`system.filesystem.utilization`, `system.filesystem.inodes.usage`,
`system.disk.io`, `system.disk.operations`, `system.disk.operation_time`,
`system.disk.io_time`, `system.disk.pending_operations`, `system.network.io`,
`system.network.packets`, `system.network.errors`, `system.network.dropped`.

Agent health: `hostlight.agent.memory.rss`, `hostlight.agent.cpu.time`,
`hostlight.agent.buffer.batches`, `hostlight.agent.buffer.size`,
`hostlight.agent.dropped_points`, `hostlight.agent.rejected_points`,
`hostlight.agent.export.points`, `hostlight.agent.export.failures`,
`hostlight.agent.collect.errors`, `hostlight.agent.collect.duration`,
`hostlight.agent.uptime`, and with logs on `hostlight.agent.logs.{read,exported,rejected,dropped}`
and `hostlight.agent.logs.spool.{batches,size}`.

Resource attributes carry only stable identity (`host.name`, `host.id` from
`/etc/machine-id`, `host.arch`, `os.type`, `service.name`,
`hostlight.agent.id` and configured labels). OS release, kernel, CPU model and
memory size are sent in heartbeats and kept in the server's agent inventory, so
an OS upgrade does not split every time series.
