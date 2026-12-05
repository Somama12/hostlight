# hostlight-agent

Go agent that collects Linux host metrics and sends them to a Hostlight server
as OTLP/HTTP protobuf (gzip). See `context/system-design.md` sections 3.2, 4.2
and 7 for the design.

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
`hostlight.agent.uptime`.

Resource attributes carry only stable identity (`host.name`, `host.id` from
`/etc/machine-id`, `host.arch`, `os.type`, `service.name`,
`hostlight.agent.id` and configured labels). OS release, kernel, CPU model and
memory size are sent in heartbeats and kept in the server's agent inventory, so
an OS upgrade does not split every time series.
