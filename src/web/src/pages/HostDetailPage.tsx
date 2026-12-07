import { Link, useNavigate } from '@tanstack/react-router';
import { ScrollText, Server } from 'lucide-react';
import { ApiError, type TimeseriesQuery } from '../api/client';
import { useHost, useHosts } from '../api/hooks';
import type { Host } from '../api/types';
import { useActiveAlerts } from '../api/alertHooks';
import { AlertStateBadge, SeverityBadge } from '../components/AlertBadges';
import { ChartPanel } from '../components/ChartPanel';
import { extraLabels, formatAlertValue } from '../lib/alerts';
import { StatTile } from '../components/StatTile';
import { ErrorCallout, WarningCallout } from '../components/States';
import { StatusBadge } from '../components/StatusBadge';
import { formatAgo, formatBytes, formatDateTime, formatDuration, formatNumber, formatPercent } from '../lib/format';
import type { LineSpec } from '../lib/series';
import { DEFAULT_RANGE, DEFAULT_REFRESH, refreshMs } from '../lib/time';
import { hostRoute } from '../router';

const label = (key: string) => (s: { labels: Record<string, string> }) => s.labels[key] || 'unknown';
const capital = (k: string) => k.charAt(0).toUpperCase() + k.slice(1);

interface PanelDef {
  title: string;
  query: Omit<TimeseriesQuery, 'range'>;
  spec: LineSpec;
  unitLabel: string;
  unit?: string;
  yRange?: [number, number];
  emptyText?: (h: Host) => string | undefined;
  /** When set and true, the panel shows this text instead of a chart. */
  notApplicable?: (h: Host) => string | undefined;
}

/** The host dashboard. Every panel queries the API; nothing here is static data. */
const PANELS: PanelDef[] = [
  {
    title: 'CPU usage',
    query: { metrics: ['system.cpu.utilization'], groupBy: ['cpu.mode'] },
    spec: {
      key: label('cpu.mode'),
      label: capital,
      include: (s) => s.labels['cpu.mode'] !== 'idle',
      order: ['user', 'system', 'iowait', 'steal', 'nice', 'interrupt', 'softirq'],
    },
    unitLabel: '% of all CPUs, by mode',
  },
  {
    title: 'Load average',
    query: { metrics: ['system.cpu.load_average.1m', 'system.cpu.load_average.5m', 'system.cpu.load_average.15m'] },
    spec: { key: (s) => s.metric.split('.').pop() ?? s.metric, label: (k) => `${k} average`, order: ['1m', '5m', '15m'] },
    unitLabel: 'runnable threads',
  },
  {
    title: 'Memory usage',
    query: { metrics: ['system.memory.usage'], groupBy: ['system.memory.state'] },
    spec: {
      key: label('system.memory.state'),
      label: capital,
      include: (s) => s.labels['system.memory.state'] !== 'free',
      order: ['used', 'cached', 'buffers'],
    },
    unitLabel: 'bytes, by state',
  },
  {
    title: 'Swap usage',
    query: { metrics: ['system.paging.usage'], groupBy: ['system.paging.state'] },
    spec: { key: label('system.paging.state'), label: capital, include: (s) => s.labels['system.paging.state'] === 'used', order: ['used'] },
    unitLabel: 'bytes used',
    notApplicable: (h) => (h.summary?.swap_total_bytes === 0 ? 'This host has no swap configured.' : undefined),
  },
  {
    title: 'Disk throughput',
    query: { metrics: ['system.disk.io'], groupBy: ['disk.io.direction'] },
    spec: { key: label('disk.io.direction'), label: capital, order: ['read', 'write'] },
    unitLabel: 'bytes per second, all disks',
  },
  {
    title: 'Disk operations',
    query: { metrics: ['system.disk.operations'], groupBy: ['disk.io.direction'] },
    spec: { key: label('disk.io.direction'), label: capital, order: ['read', 'write'] },
    unitLabel: 'operations per second, all disks',
  },
  {
    title: 'Network traffic',
    query: { metrics: ['system.network.io'], groupBy: ['network.io.direction'] },
    spec: { key: label('network.io.direction'), label: capital, order: ['receive', 'transmit'] },
    unitLabel: 'bytes per second, all interfaces',
  },
  {
    title: 'Network packets',
    query: { metrics: ['system.network.packets'], groupBy: ['network.io.direction'] },
    spec: { key: label('network.io.direction'), label: capital, order: ['receive', 'transmit'] },
    unitLabel: 'packets per second, all interfaces',
  },
  {
    title: 'File system usage',
    query: { metrics: ['system.filesystem.utilization'], groupBy: ['system.filesystem.mountpoint'], agg: 'max' },
    spec: { key: label('system.filesystem.mountpoint') },
    unitLabel: '% of usable space, by mount point',
    yRange: [0, 1],
  },
];

export function HostDetailPage() {
  const { hostId } = hostRoute.useParams();
  const search = hostRoute.useSearch();
  const range = search.range ?? DEFAULT_RANGE;
  const refresh = refreshMs(search.refresh ?? DEFAULT_REFRESH);
  const q = useHost(hostId, refresh);

  if (q.isError && q.error instanceof ApiError && q.error.status === 404) {
    return (
      <div className="empty" data-testid="host-not-found">
        <Server size={28} aria-hidden />
        <h2>Host not found</h2>
        <p>
          No enrolled host has this id. <Link to="/hosts">Back to hosts</Link>
        </p>
      </div>
    );
  }
  const host = q.data?.host;
  const s = host?.summary;
  const loading = q.isPending;

  return (
    <>
      <div className="page-header">
        <div style={{ minWidth: 0 }}>
          <h1 className="page-title" data-testid="host-title">
            {host?.host_name ?? (loading ? 'Loading…' : 'Host')}
            {host && <StatusBadge status={host.status} />}
          </h1>
          {host && (
            <dl className="meta-row">
              <div>
                <dt>OS</dt>
                <dd>{host.os_description ?? '—'}</dd>
              </div>
              <div>
                <dt>Kernel</dt>
                <dd>{host.kernel_version ?? '—'}</dd>
              </div>
              <div>
                <dt>CPU</dt>
                <dd>
                  {host.logical_cpus} × {host.cpu_model ?? host.arch ?? '—'}
                </dd>
              </div>
              <div>
                <dt>Memory</dt>
                <dd>{formatBytes(host.memory_bytes)}</dd>
              </div>
              <div>
                <dt>Agent</dt>
                <dd>{host.agent_version ?? '—'}</dd>
              </div>
              <div>
                <dt>Last seen</dt>
                <dd title={formatDateTime(host.last_seen_at)}>{formatAgo(host.last_seen_at)}</dd>
              </div>
            </dl>
          )}
        </div>
        <div className="page-actions">
          <Link to="/logs" search={{ host: hostId }} className="button" data-testid="host-logs-link">
            <ScrollText size={14} aria-hidden /> Logs
          </Link>
          <HostPicker current={hostId} />
        </div>
      </div>

      {q.isError && <ErrorCallout error={q.error} onRetry={() => q.refetch()} title="Could not load this host" />}
      {q.data?.warnings.map((w) => (
        <WarningCallout key={w}>{w}</WarningCallout>
      ))}
      <HostAlerts hostId={hostId} />

      <div className="stats" data-testid="host-stats">
        <StatTile
          label="CPU"
          testId="stat-cpu"
          loading={loading}
          value={s?.cpu_utilization == null ? null : formatPercent(s.cpu_utilization)}
          fraction={s?.cpu_utilization}
          hint={s?.processes_running != null ? `${formatNumber(s.processes_running, 0)} running processes` : undefined}
        />
        <StatTile
          label="Memory"
          testId="stat-memory"
          loading={loading}
          value={s?.memory_utilization == null ? null : formatPercent(s.memory_utilization)}
          fraction={s?.memory_utilization}
          hint={s?.memory_used_bytes != null ? `${formatBytes(s.memory_used_bytes)} of ${formatBytes(s.memory_total_bytes)}` : undefined}
        />
        <StatTile
          label="Swap"
          testId="stat-swap"
          loading={loading}
          value={s?.swap_total_bytes === 0 ? 'None' : s?.swap_utilization == null ? null : formatPercent(s.swap_utilization)}
          fraction={s?.swap_total_bytes ? s.swap_utilization : undefined}
          hint={
            s?.swap_total_bytes === 0
              ? 'No swap configured'
              : s?.swap_used_bytes != null
                ? `${formatBytes(s.swap_used_bytes)} of ${formatBytes(s.swap_total_bytes)}`
                : undefined
          }
        />
        <StatTile
          label="Load (1m)"
          testId="stat-load"
          loading={loading}
          value={s?.load_1m == null ? null : formatNumber(s.load_1m)}
          hint={s?.load_5m != null ? `5m ${formatNumber(s.load_5m)} · 15m ${formatNumber(s.load_15m)}` : undefined}
        />
        <StatTile
          label="Uptime"
          testId="stat-uptime"
          loading={loading}
          value={s?.uptime_seconds == null ? null : formatDuration(s.uptime_seconds)}
          hint={bootedAt(s?.last_sample_at, s?.uptime_seconds)}
        />
        <StatTile
          label="Fullest disk"
          testId="stat-disk"
          loading={loading}
          value={s?.max_filesystem_utilization == null ? null : formatPercent(s.max_filesystem_utilization)}
          fraction={s?.max_filesystem_utilization}
          hint={fullest(host)}
        />
      </div>

      {host && (
        <div className="grid">
          {PANELS.map((p) => {
            const na = p.notApplicable?.(host);
            return na ? (
              <NotApplicablePanel key={p.title} title={p.title} text={na} />
            ) : (
            <ChartPanel
              key={p.title}
              title={p.title}
              hostId={hostId}
              query={{ ...p.query, range }}
              spec={p.spec}
              unit={p.unit}
              unitLabel={p.unitLabel}
              yRange={p.yRange}
              refetchInterval={refresh}
              emptyText={p.emptyText?.(host)}
            />
            );
          })}
          <FilesystemsPanel host={host} />
        </div>
      )}
    </>
  );
}

/** Boot time from the uptime sample and its timestamp (render stays pure). */
function bootedAt(sampleAt: string | null | undefined, uptime: number | null | undefined): string | undefined {
  if (!sampleAt || uptime == null) return undefined;
  return `booted ${new Date(Date.parse(sampleAt) - uptime * 1000).toLocaleString(undefined, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' })}`;
}

function fullest(host: Host | undefined): string | undefined {
  const fs = host?.summary?.filesystems ?? [];
  const top = [...fs].sort((a, b) => (b.utilization ?? 0) - (a.utilization ?? 0))[0];
  return top ? top.mountpoint : undefined;
}

function NotApplicablePanel({ title, text }: { title: string; text: string }) {
  const slug = title.toLowerCase().replace(/[^a-z0-9]+/g, '-');
  return (
    <section className="panel span-6" aria-label={title} data-testid={`panel-${slug}`}>
      <header className="panel-header">
        <h3 className="panel-title">{title}</h3>
      </header>
      <div className="panel-body">
        <div className="chart-state">
          <Server size={20} aria-hidden />
          <div>{text}</div>
        </div>
      </div>
    </section>
  );
}

function FilesystemsPanel({ host }: { host: Host }) {
  const fs = host.summary?.filesystems ?? [];
  return (
    <section className="panel span-12" aria-labelledby="panel-filesystems" data-testid="panel-filesystems">
      <header className="panel-header">
        <h3 className="panel-title" id="panel-filesystems">
          File systems
        </h3>
        <span className="panel-unit">latest sample</span>
      </header>
      {fs.length === 0 ? (
        <div className="chart-state" style={{ height: 96 }}>
          No file system data in the last 15 minutes
        </div>
      ) : (
        <div style={{ overflowX: 'auto' }}>
          <table className="data">
            <thead>
              <tr>
                <th>Mount point</th>
                <th className="hide-sm">Device</th>
                <th className="hide-sm">Type</th>
                <th className="right">Used</th>
                <th className="right">Free</th>
                <th className="right" title="Used plus free: the space ordinary users can fill. It can be smaller than the Size that df shows, which also counts space reserved for root.">
                  Usable size
                </th>
                <th className="right">Usage</th>
              </tr>
            </thead>
            <tbody>
              {fs.map((f) => {
                const level = f.utilization == null ? '' : f.utilization >= 0.9 ? 'error' : f.utilization >= 0.8 ? 'warn' : '';
                return (
                  <tr key={f.mountpoint}>
                    <td className="mono">{f.mountpoint}</td>
                    <td className="mono hide-sm">{f.device}</td>
                    <td className="hide-sm">{f.type}</td>
                    <td className="right">{formatBytes(f.used_bytes)}</td>
                    <td className="right">{formatBytes(f.available_bytes)}</td>
                    <td className="right">{formatBytes(f.used_bytes + f.available_bytes)}</td>
                    <td className="right">
                      <span className="cell-meter">
                        {formatPercent(f.utilization)}
                        <span className={`meter ${level}`} aria-hidden>
                          <span style={{ width: `${Math.min(100, (f.utilization ?? 0) * 100)}%` }} />
                        </span>
                      </span>
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </div>
      )}
    </section>
  );
}

function HostPicker({ current }: { current: string }) {
  const hosts = useHosts(0);
  const navigate = useNavigate();
  const search = hostRoute.useSearch();
  const list = hosts.data?.pages.flatMap((p) => p.hosts) ?? [];
  return (
    <label className="control" title="Switch host">
      <Server size={14} aria-hidden />
      <select
        aria-label="Select host"
        value={current}
        onChange={(e) => navigate({ to: '/hosts/$hostId', params: { hostId: e.target.value }, search })}
      >
        {!list.some((h) => h.id === current) && <option value={current}>Current host</option>}
        {list.map((h) => (
          <option key={h.id} value={h.id}>
            {h.host_name}
          </option>
        ))}
      </select>
    </label>
  );
}

/** Alerts firing (or pending) on this host, above the charts. */
function HostAlerts({ hostId }: { hostId: string }) {
  const alerts = (useActiveAlerts(hostId).data?.alerts ?? []).filter((a) => a.state !== 'no_data');
  if (alerts.length === 0) return null;
  return (
    <div className="callout callout-alert" role="status" data-testid="host-alerts">
      <div className="callout-body">
        <div className="callout-title">
          {alerts.length === 1 ? '1 alert' : `${alerts.length} alerts`} on this host · <Link to="/alerts">All alerts</Link>
        </div>
        <ul className="alert-list">
          {alerts.map((a) => (
            <li key={a.id}>
              <AlertStateBadge state={a.state} /> <SeverityBadge severity={a.severity} />{' '}
              <Link to="/alerts/rules/$ruleId" params={{ ruleId: a.rule_id }}>
                {a.rule_name}
              </Link>
              {extraLabels(a.labels) && <span className="muted"> · {extraLabels(a.labels)}</span>}{' '}
              <span className="num">
                {formatAlertValue(a.unit, a.value)} <span className="muted">({a.operator} {formatAlertValue(a.unit, a.threshold)})</span>
              </span>
            </li>
          ))}
        </ul>
      </div>
    </div>
  );
}
