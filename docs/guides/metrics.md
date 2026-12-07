# Host metrics

The agent reads `/proc` and `/sys` directly every 15 seconds (`interval`) and
sends OpenTelemetry metrics that follow the
[semantic conventions for system metrics](https://opentelemetry.io/docs/specs/semconv/system/system-metrics/).
Run `hostlight-agent collect` on a host to see exactly what it measures, without
sending anything.

![Host page](../assets/screenshots/host-detail.png)

## What the dashboard shows

**Hosts** lists every enrolled host with:

| Column | Meaning |
|---|---|
| Status | **Online**: metrics in the last 2 minutes. **Stale**: no metrics for 2 to 5 minutes, or a heartbeat without metrics. **Offline**: nothing for more than 5 minutes (the same threshold as the default "Host not reporting" alert). **Pending**: enrolled, nothing received yet. **Revoked**: the agent's key was revoked. |
| CPU, Memory, Fullest disk, Load 1m, Uptime | Latest values; "No data" when there is no sample in the last 15 minutes (not the same as 0) |
| Last seen | Time of the newest metric or heartbeat |

**Host page**: stat tiles for the latest values, then charts for the selected
time range (15m, 1h, 6h, 24h, 7d) with automatic refresh (default 30 s). Both
are kept in the URL, so a link opens the same view. Hover a chart for exact
values; the crosshair is shared across charts. A gap in a line means no data
was received for that time.

| Chart | Metric | Notes |
|---|---|---|
| CPU usage | `system.cpu.utilization` by `cpu.mode` | Share of all CPUs; user, system, iowait, steal and so on, stacked |
| Load average | `system.cpu.load_average.1m/5m/15m` | Same numbers as `uptime` |
| Memory usage | `system.memory.usage` by state | See "Memory" below |
| Swap usage | `system.paging.usage` | Hidden when the host has no swap |
| Disk throughput, Disk operations | `system.disk.io`, `system.disk.operations` | Per-second rates, read and write |
| Network traffic, Network packets | `system.network.io`, `system.network.packets` | Per-second rates, received and sent; `lo` and `veth*` excluded by default |
| File system usage | `system.filesystem.utilization` | Per mount point, plus a table with used, free and usable size |

### Memory

"Used" follows the OpenTelemetry host metrics receiver:
`used = MemTotal - MemFree - Buffers - Cached - SReclaimable`. Page cache,
buffers and reclaimable kernel memory are shown separately because Linux gives
them back when programs need memory. `free -b` counts `SReclaimable` as used,
so its "used" is a little higher (typically a few hundred MB). The agent also
sends `system.memory.linux.available` (`MemAvailable`, the "available" column
of `free`).

### File systems

Utilization is `used / (used + available)`, the same percentage `df` shows.
The table's **Usable size** is used plus available: the space ordinary users
can fill. It can be smaller than `df`'s Size, which also counts blocks reserved
for root. Pseudo file systems (proc, sysfs, tmpfs, overlay and similar) are
skipped.

## All metrics

| Metric | Unit | Type | Attributes |
|---|---|---|---|
| `system.cpu.time` | s | counter | `cpu.mode` |
| `system.cpu.utilization` | 1 | gauge | `cpu.mode` |
| `system.cpu.logical.count` | {cpu} | gauge | |
| `system.cpu.load_average.1m`, `.5m`, `.15m` | {thread} | gauge | |
| `system.memory.usage` | By | up-down counter | `system.memory.state` (used, free, buffers, cached) |
| `system.memory.utilization` | 1 | gauge | `system.memory.state` |
| `system.memory.limit` | By | up-down counter | |
| `system.memory.linux.available` | By | up-down counter | |
| `system.paging.usage`, `system.paging.utilization` | By, 1 | | `system.paging.state` |
| `system.disk.io` | By | counter | `system.device`, `disk.io.direction` |
| `system.disk.operations` | {operation} | counter | `system.device`, `disk.io.direction` |
| `system.disk.io_time`, `system.disk.operation_time` | s | counter | `system.device` |
| `system.disk.pending_operations` | {operation} | up-down counter | `system.device` |
| `system.filesystem.usage` | By | up-down counter | `system.device`, `system.filesystem.mountpoint`, `.type`, `.mode`, `.state` |
| `system.filesystem.utilization` | 1 | gauge | same |
| `system.filesystem.inodes.usage` | {inode} | up-down counter | same |
| `system.network.io`, `.packets`, `.errors`, `.dropped` | By, {packet}, {error}, {packet} | counter | `network.interface.name`, `network.io.direction` |
| `system.process.count` | {process} | up-down counter | `process.state` |
| `system.uptime` | s | gauge | |

Every series carries `host.name`, `host.id` (from `/etc/machine-id`),
`hostlight.agent.id` and the `labels` from the agent configuration.

## Retention and limits

Raw samples are kept for 15 days. Queries are limited to 500 series and 15
seconds; charts pick a bucket size for about 240 points per line. The query API
is documented in the [API reference](../api/README.md#hosts-and-metrics-dashboard-role-viewer-or-admin).

Metrics from OpenTelemetry SDKs and Collectors (with an API key) are stored and
can be used in "Any metric" alert rules, but v0.1 charts only hosts that run the
agent.
