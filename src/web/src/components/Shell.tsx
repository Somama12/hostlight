import { useIsFetching, useQueryClient } from '@tanstack/react-query';
import { Link, Outlet, useMatchRoute, useNavigate, useSearch } from '@tanstack/react-router';
import { Activity, ChevronRight, Clock, RefreshCw, Server } from 'lucide-react';
import { DEFAULT_RANGE, DEFAULT_REFRESH, REFRESH_INTERVALS, TIME_RANGES, isRefreshInterval, type TimeRange } from '../lib/time';
import type { DashboardSearch } from '../router';
import { useHost } from '../api/hooks';

export function Shell() {
  return (
    <div className="shell">
      <aside className="sidebar" aria-label="Main navigation">
        <div className="brand">
          <Activity size={20} aria-hidden />
          <span>Hostlight</span>
        </div>
        <nav>
          <div className="nav-group-title">Infrastructure</div>
          <Link to="/hosts" className="nav-item" activeProps={{ className: 'nav-item active' }} title="Hosts">
            <Server size={20} aria-hidden />
            <span>Hosts</span>
          </Link>
        </nav>
        <div className="sidebar-footer">Self-hosted · Apache-2.0</div>
      </aside>
      <TopBar />
      <main className="main">
        <Outlet />
      </main>
    </div>
  );
}

function TopBar() {
  const matchRoute = useMatchRoute();
  const hostMatch = matchRoute({ to: '/hosts/$hostId' });
  const search = useSearch({ strict: false }) as DashboardSearch;
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const fetching = useIsFetching() > 0;
  const range = search.range ?? DEFAULT_RANGE;
  const refresh = search.refresh ?? DEFAULT_REFRESH;

  const setSearch = (patch: DashboardSearch) =>
    navigate({ to: '.', search: (prev: DashboardSearch) => ({ ...prev, ...patch }), replace: true });

  return (
    <header className="topbar">
      <nav className="breadcrumbs" aria-label="Breadcrumb">
        {hostMatch ? (
          <>
            <Link to="/hosts" search={{ refresh: search.refresh }}>
              Hosts
            </Link>
            <ChevronRight size={14} aria-hidden />
            <HostCrumb id={(hostMatch as { hostId: string }).hostId} />
          </>
        ) : (
          <span className="current">Hosts</span>
        )}
      </nav>
      <div className="topbar-controls">
        {hostMatch && (
          <div className="segmented" role="group" aria-label="Time range">
            {TIME_RANGES.map((r) => (
              <button
                key={r.value}
                type="button"
                aria-pressed={range === r.value}
                title={r.label}
                onClick={() => setSearch({ range: r.value as TimeRange })}
              >
                {r.short}
              </button>
            ))}
          </div>
        )}
        <label className="control" title="Automatic refresh">
          <Clock size={14} aria-hidden />
          <span className="sr-only">Automatic refresh</span>
          <select
            aria-label="Automatic refresh"
            value={refresh}
            onChange={(e) => isRefreshInterval(e.target.value) && setSearch({ refresh: e.target.value })}
          >
            {REFRESH_INTERVALS.map((r) => (
              <option key={r.value} value={r.value}>
                {r.value === 'off' ? 'Auto-refresh off' : `Every ${r.label}`}
              </option>
            ))}
          </select>
        </label>
        <button
          type="button"
          className="button icon-button"
          aria-label="Refresh now"
          title="Refresh now"
          onClick={() => queryClient.invalidateQueries()}
        >
          <RefreshCw size={14} aria-hidden className={fetching ? 'spin' : undefined} />
        </button>
      </div>
    </header>
  );
}

function HostCrumb({ id }: { id: string }) {
  const q = useHost(id, 0);
  return <span className="current">{q.data?.host.host_name ?? 'Host'}</span>;
}

export function NotFound() {
  return (
    <div className="empty">
      <h2>Page not found</h2>
      <p>
        <Link to="/hosts">Go to hosts</Link>
      </p>
    </div>
  );
}
