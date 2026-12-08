import { useIsFetching, useQuery, useQueryClient } from '@tanstack/react-query';
import { Link, Outlet, useMatchRoute, useNavigate, useRouter, useSearch, type ErrorComponentProps } from '@tanstack/react-router';
import { Activity, Bell, BellOff, ChevronRight, Clock, Database, Eye, FileClock, KeyRound, ListChecks, LogOut, RefreshCw, ScrollText, Send, Server, UserRound, Users } from 'lucide-react';
import { useCallback, useEffect, useState } from 'react';
import { DEFAULT_RANGE, DEFAULT_REFRESH, REFRESH_INTERVALS, TIME_RANGES, isRefreshInterval, type TimeRange } from '../lib/time';
import { forgetSession, isAdmin, sessionQuery } from '../lib/session';
import type { DashboardSearch } from '../router';
import { api } from '../api/client';
import { useHost } from '../api/hooks';
import { useActiveAlerts } from '../api/alertHooks';
import { ErrorCallout } from './States';
import { versionQuery } from './AddHost';

/** Version of the running server, so users can tell which release they run. */
function SidebarFooter() {
  const v = useQuery(versionQuery).data;
  return (
    <div className="sidebar-footer" data-testid="server-version">
      {v ? `Hostlight ${v.release ? `v${v.version}` : `${v.version}${v.commit ? ` (${v.commit.slice(0, 7)})` : ''}`}` : 'Hostlight'} · Apache-2.0
    </div>
  );
}

/** Shown to demo visitors: what they are looking at, and how to get their own. */
function DemoBanner() {
  return (
    <div className="callout demo-banner" role="note">
      <Eye size={16} aria-hidden />
      <div className="callout-body">
        <span className="callout-title">You are exploring a read-only demo.</span>{' '}
        <span className="callout-detail">
          The hosts, logs and alerts are live data from the demo’s own servers. To run Hostlight on your own servers,{' '}
          <a href="https://github.com/Somama12/hostlight#quick-start">install it in one command</a>.
        </span>
      </div>
    </div>
  );
}

export function Shell() {
  const session = useQuery(sessionQuery).data;
  const user = session?.user;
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
          <div className="nav-group-title nav-group-gap">Logs</div>
          <Link to="/logs" className="nav-item" activeProps={{ className: 'nav-item active' }} title="Logs">
            <ScrollText size={20} aria-hidden />
            <span>Log search</span>
          </Link>
          <div className="nav-group-title nav-group-gap">Alerting</div>
          <Link to="/alerts" className="nav-item" activeOptions={{ exact: true, includeSearch: false }} activeProps={{ className: 'nav-item active' }} title="Alerts">
            <Bell size={20} aria-hidden />
            <span>Alerts</span>
            <FiringCount />
          </Link>
          <Link to="/alerts/rules" className="nav-item" activeProps={{ className: 'nav-item active' }} title="Rules">
            <ListChecks size={20} aria-hidden />
            <span>Rules</span>
          </Link>
          <Link to="/alerts/silences" className="nav-item" activeProps={{ className: 'nav-item active' }} title="Silences">
            <BellOff size={20} aria-hidden />
            <span>Silences</span>
          </Link>
          {isAdmin(user) && (
            <Link to="/alerts/channels" className="nav-item" activeProps={{ className: 'nav-item active' }} title="Channels">
              <Send size={20} aria-hidden />
              <span>Channels</span>
            </Link>
          )}
          {isAdmin(user) && (
            <>
              <div className="nav-group-title nav-group-gap">Administration</div>
              <Link to="/users" className="nav-item" activeProps={{ className: 'nav-item active' }} title="Users">
                <Users size={20} aria-hidden />
                <span>Users</span>
              </Link>
              <Link to="/settings/api-keys" className="nav-item" activeProps={{ className: 'nav-item active' }} title="API keys">
                <KeyRound size={20} aria-hidden />
                <span>API keys</span>
              </Link>
              <Link to="/settings/audit" className="nav-item" activeProps={{ className: 'nav-item active' }} title="Audit log">
                <FileClock size={20} aria-hidden />
                <span>Audit log</span>
              </Link>
              <Link to="/settings/retention" className="nav-item" activeProps={{ className: 'nav-item active' }} title="Data retention">
                <Database size={20} aria-hidden />
                <span>Data retention</span>
              </Link>
            </>
          )}
        </nav>
        <SidebarFooter />
      </aside>
      <TopBar />
      <main className="main">
        {session?.demo && user?.role === 'viewer' && <DemoBanner />}
        <Outlet />
      </main>
    </div>
  );
}

function TopBar() {
  const matchRoute = useMatchRoute();
  const hostMatch = matchRoute({ to: '/hosts/$hostId' });
  const page = matchRoute({ to: '/logs' })
    ? 'Logs'
    : matchRoute({ to: '/users' })
    ? 'Users'
    : matchRoute({ to: '/settings/api-keys' })
    ? 'API keys'
    : matchRoute({ to: '/settings/audit' })
    ? 'Audit log'
    : matchRoute({ to: '/settings/retention' })
    ? 'Data retention'
    : matchRoute({ to: '/account' })
      ? 'Account'
      : matchRoute({ to: '/alerts/rules', fuzzy: true })
        ? 'Alert rules'
        : matchRoute({ to: '/alerts/silences' })
          ? 'Silences'
          : matchRoute({ to: '/alerts/channels' })
            ? 'Notification channels'
            : matchRoute({ to: '/alerts' })
              ? 'Alerts'
              : null;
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
          <span className="current">{page ?? 'Hosts'}</span>
        )}
      </nav>
      <div className="topbar-controls">
        {!page && (
          <>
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
          </>
        )}
        <UserMenu />
      </div>
    </header>
  );
}

/** Who is signed in, a link to their account, and sign-out. */
function UserMenu() {
  const user = useQuery(sessionQuery).data?.user;
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  const [busy, setBusy] = useState(false);
  if (!user) return null;
  const signOut = async () => {
    setBusy(true);
    try {
      await api.logout();
    } catch {
      // Even if the server cannot be reached, forget the session locally.
    }
    forgetSession(queryClient);
    await navigate({ to: '/login' });
  };
  return (
    <div className="user-menu" data-testid="user-menu">
      <Link to="/account" className="user-chip" title={`Signed in as ${user.user_name} (${user.role})`}>
        <UserRound size={14} aria-hidden />
        <span className="user-name">{user.display_name}</span>
        <span className="badge badge-muted">{user.role === 'admin' ? 'Admin' : 'Viewer'}</span>
      </Link>
      <button type="button" className="button icon-button" aria-label="Sign out" title="Sign out" onClick={signOut} disabled={busy}>
        <LogOut size={14} aria-hidden />
      </button>
    </div>
  );
}

/** The session could not be checked (e.g. PostgreSQL down): say so, offer a retry, never a sign-in form. */
/** How often the session check is retried while the server cannot answer it. */
export const AUTH_RETRY_MS = 10_000;

export function AuthCheckFailed({ error }: ErrorComponentProps) {
  const router = useRouter();
  const queryClient = useQueryClient();
  const retry = useCallback(() => {
    queryClient.removeQueries({ queryKey: sessionQuery.queryKey });
    void router.invalidate();
  }, [queryClient, router]);
  // A database outage is usually short: try again by itself, so the page recovers without a click.
  useEffect(() => {
    const id = window.setInterval(retry, AUTH_RETRY_MS);
    return () => window.clearInterval(id);
  }, [retry]);
  return (
    <div className="auth-page">
      <div className="auth-card">
        <ErrorCallout error={error} title="Could not check your session" onRetry={retry} />
        <p className="muted auth-retry-note">Trying again every {AUTH_RETRY_MS / 1000} seconds.</p>
      </div>
    </div>
  );
}

/** Shown while the session is being checked, so a slow server never leaves a blank page. */
export function SessionPending() {
  return (
    <div className="auth-page">
      <div className="auth-card" role="status" aria-live="polite">
        <p className="muted">Checking your session…</p>
      </div>
    </div>
  );
}

/** Number of firing alerts next to "Alerts" in the sidebar. */
function FiringCount() {
  const q = useActiveAlerts();
  const n = q.data?.firing ?? 0;
  if (!n) return null;
  return (
    <span className="nav-count" aria-label={`${n} firing`} data-testid="firing-count">
      {n}
    </span>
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
