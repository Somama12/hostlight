import { useQuery } from '@tanstack/react-query';
import { Link, useNavigate } from '@tanstack/react-router';
import { Plus, Search, ServerOff } from 'lucide-react';
import { useMemo, useState } from 'react';
import { useHosts } from '../api/hooks';
import type { Host, HostStatus } from '../api/types';
import { AddHostPanel } from '../components/AddHost';
import { ErrorCallout, Skeleton, WarningCallout } from '../components/States';
import { StatusBadge } from '../components/StatusBadge';
import { formatAgo, formatDuration, formatNumber, formatPercent } from '../lib/format';
import { isAdmin, sessionQuery } from '../lib/session';
import { DEFAULT_REFRESH, refreshMs } from '../lib/time';
import { hostsRoute } from '../router';

const STATUS_ORDER: HostStatus[] = ['offline', 'stale', 'pending', 'online', 'revoked'];

export function HostsPage() {
  const search = hostsRoute.useSearch();
  const refresh = refreshMs(search.refresh ?? DEFAULT_REFRESH);
  const q = useHosts(refresh);
  const [filter, setFilter] = useState('');
  const admin = isAdmin(useQuery(sessionQuery).data?.user);
  const [adding, setAdding] = useState(false);
  const hosts = useMemo(() => q.data?.pages.flatMap((p) => p.hosts) ?? [], [q.data]);
  const lastPage = q.data?.pages[q.data.pages.length - 1];
  const warnings = lastPage?.warnings ?? [];
  const counts = useMemo(() => {
    const c: Partial<Record<HostStatus, number>> = {};
    for (const h of hosts) c[h.status] = (c[h.status] ?? 0) + 1;
    return c;
  }, [hosts]);
  const visible = hosts.filter((h) => h.host_name.toLowerCase().includes(filter.trim().toLowerCase()));

  return (
    <>
      <div className="page-header">
        <div>
          <h1 className="page-title">Hosts</h1>
          <p className="page-subtitle">Every host running the Hostlight agent, with its latest metrics.</p>
        </div>
        {admin && !adding && (
          <button type="button" className="button button-primary" onClick={() => setAdding(true)}>
            <Plus size={14} aria-hidden /> Add host
          </button>
        )}
      </div>

      {adding && <AddHostPanel onClose={() => setAdding(false)} />}

      {q.isError && !q.data && <ErrorCallout error={q.error} onRetry={() => q.refetch()} title="Could not load hosts" />}
      {q.isError && q.data && <ErrorCallout error={q.error} title="Refresh failed; showing the last loaded data" />}
      {warnings.map((w) => (
        <WarningCallout key={w}>{w}</WarningCallout>
      ))}

      {q.isPending && <HostsSkeleton />}

      {q.isSuccess && hosts.length === 0 && !adding && <NoHosts admin={admin} onAdd={() => setAdding(true)} />}

      {hosts.length > 0 && (
        <>
          <div className="toolbar">
            <label className="control">
              <Search size={14} aria-hidden />
              <input
                type="search"
                placeholder="Filter by host name"
                aria-label="Filter by host name"
                value={filter}
                onChange={(e) => setFilter(e.target.value)}
              />
            </label>
            <div className="summary-pills" aria-label="Hosts by status">
              <span className="muted">{hosts.length} {hosts.length === 1 ? 'host' : 'hosts'}</span>
              {STATUS_ORDER.filter((s) => counts[s]).map((s) => (
                <span key={s} className="num">
                  <StatusBadge status={s} /> {counts[s]}
                </span>
              ))}
            </div>
          </div>
          <HostsTable hosts={visible} search={search} />
          {q.hasNextPage && (
            <div className="table-footer">
              <button className="button" onClick={() => q.fetchNextPage()} disabled={q.isFetchingNextPage}>
                {q.isFetchingNextPage ? 'Loading…' : 'Load more hosts'}
              </button>
            </div>
          )}
        </>
      )}
    </>
  );
}

function UsageCell({ value }: { value: number | null | undefined }) {
  if (value == null) return <span className="muted">No data</span>;
  const level = value >= 0.9 ? 'error' : value >= 0.8 ? 'warn' : '';
  return (
    <span className="cell-meter">
      {formatPercent(value)}
      <span className={`meter ${level}`} aria-hidden>
        <span style={{ width: `${Math.min(100, value * 100)}%` }} />
      </span>
    </span>
  );
}

function HostsTable({ hosts, search }: { hosts: Host[]; search: ReturnType<typeof hostsRoute.useSearch> }) {
  const navigate = useNavigate();
  if (hosts.length === 0) {
    return <div className="empty">No hosts match this filter.</div>;
  }
  return (
    <div className="table-wrap">
      <table className="data" data-testid="hosts-table">
        <thead>
          <tr>
            <th>Status</th>
            <th>Host</th>
            <th className="right">CPU</th>
            <th className="right">Memory</th>
            <th className="right hide-sm">Fullest disk</th>
            <th className="right hide-sm">Load 1m</th>
            <th className="right hide-sm">Uptime</th>
            <th className="right">Last seen</th>
          </tr>
        </thead>
        <tbody>
          {hosts.map((h) => (
            <tr
              key={h.id}
              className="clickable"
              onClick={(e) => {
                if ((e.target as HTMLElement).closest('a')) return;
                navigate({ to: '/hosts/$hostId', params: { hostId: h.id }, search: { refresh: search.refresh } });
              }}
            >
              <td>
                <StatusBadge status={h.status} />
              </td>
              <td>
                <div className="host-cell">
                  <Link to="/hosts/$hostId" params={{ hostId: h.id }} search={{ refresh: search.refresh }}>
                    {h.host_name}
                  </Link>
                  <span>
                    {[h.os_description, h.arch, h.logical_cpus ? `${h.logical_cpus} CPUs` : null].filter(Boolean).join(' · ')}
                  </span>
                </div>
              </td>
              <td className="right">
                <UsageCell value={h.summary?.cpu_utilization} />
              </td>
              <td className="right">
                <UsageCell value={h.summary?.memory_utilization} />
              </td>
              <td className="right hide-sm">
                <UsageCell value={h.summary?.max_filesystem_utilization} />
              </td>
              <td className="right hide-sm">{h.summary?.load_1m == null ? <span className="muted">No data</span> : formatNumber(h.summary.load_1m)}</td>
              <td className="right hide-sm">
                {h.summary?.uptime_seconds == null ? <span className="muted">No data</span> : formatDuration(h.summary.uptime_seconds)}
              </td>
              <td className="right" title={h.last_seen_at ?? 'never'}>
                {formatAgo(h.last_seen_at)}
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

function HostsSkeleton() {
  return (
    <div className="table-wrap" aria-busy="true" aria-label="Loading hosts">
      <div style={{ padding: 16, display: 'grid', gap: 12 }}>
        {[0, 1, 2, 3].map((i) => (
          <Skeleton key={i} height={24} />
        ))}
      </div>
    </div>
  );
}

function NoHosts({ admin, onAdd }: { admin: boolean; onAdd: () => void }) {
  return (
    <div className="empty" data-testid="no-hosts">
      <ServerOff size={28} aria-hidden />
      <h2>No hosts yet</h2>
      <p>Install the agent on a Linux host and it appears here within a minute.</p>
      {admin ? (
        <p>
          <button type="button" className="button button-primary" onClick={onAdd}>
            <Plus size={14} aria-hidden /> Add host
          </button>
        </p>
      ) : (
        <p>Ask an administrator to add a host: they get a one-line install command from this page.</p>
      )}
      <p>
        To collect logs, connect hosts over HTTPS or install without the script, see the{' '}
        <a href="https://github.com/Somama12/hostlight/blob/main/docs/deployment/install.md" target="_blank" rel="noreferrer">
          installation guide
        </a>
        .
      </p>
    </div>
  );
}
