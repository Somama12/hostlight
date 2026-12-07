import type { QueryClient } from '@tanstack/react-query';
import { createRootRouteWithContext, createRoute, createRouter, Outlet, redirect, type RouterHistory } from '@tanstack/react-router';
import { setUnauthorizedHandler } from './api/client';
import { AuthCheckFailed, SessionPending, Shell, NotFound } from './components/Shell';
import { AccountPage } from './pages/AccountPage';
import { AlertRuleEditPage, AlertRulesPage } from './pages/AlertRulesPage';
import { AlertsPage } from './pages/AlertsPage';
import { ChannelsPage } from './pages/ChannelsPage';
import { SilencesPage } from './pages/SilencesPage';
import { LoginPage, SetupPage } from './pages/AuthPages';
import { HostDetailPage } from './pages/HostDetailPage';
import { HostsPage } from './pages/HostsPage';
import { LogsPage } from './pages/LogsPage';
import { isLogLevel, type LogSearch } from './lib/logs';
import { UsersPage } from './pages/UsersPage';
import { IngestKeysPage } from './pages/IngestKeysPage';
import { AuditPage } from './pages/AuditPage';
import { RetentionPage } from './pages/RetentionPage';
import { forgetSession, isAdmin, safeRedirect, sessionQuery } from './lib/session';
import { isRefreshInterval, isTimeRange, type RefreshInterval, type TimeRange } from './lib/time';

export interface DashboardSearch {
  range?: TimeRange;
  refresh?: RefreshInterval;
}

export interface RouterContext {
  queryClient: QueryClient;
}

/** Time range and refresh live in the URL so views can be shared (ui-design.md section 6). */
export function validateSearch(search: Record<string, unknown>): DashboardSearch {
  return {
    range: isTimeRange(search.range) ? search.range : undefined,
    refresh: isRefreshInterval(search.refresh) ? search.refresh : undefined,
  };
}

const rootRoute = createRootRouteWithContext<RouterContext>()({ component: Outlet, notFoundComponent: NotFound });

export const loginRoute = createRoute({
  getParentRoute: () => rootRoute,
  path: '/login',
  validateSearch: (search: Record<string, unknown>): { redirect?: string } => ({
    redirect: typeof search.redirect === 'string' ? search.redirect : undefined,
  }),
  beforeLoad: async ({ context, search }) => {
    const session = await context.queryClient.ensureQueryData(sessionQuery);
    if (session.setup_required) throw redirect({ to: '/setup' });
    if (session.user) throw redirect({ href: safeRedirect(search.redirect) });
  },
  component: LoginPage,
  errorComponent: AuthCheckFailed,
});

const setupRoute = createRoute({
  getParentRoute: () => rootRoute,
  path: '/setup',
  beforeLoad: async ({ context }) => {
    const session = await context.queryClient.ensureQueryData(sessionQuery);
    if (!session.setup_required) throw redirect({ to: session.user ? '/hosts' : '/login' });
  },
  component: SetupPage,
  errorComponent: AuthCheckFailed,
});

/** Everything behind sign-in. */
const appRoute = createRoute({
  getParentRoute: () => rootRoute,
  id: 'app',
  beforeLoad: async ({ context, location }) => {
    const session = await context.queryClient.ensureQueryData(sessionQuery);
    if (session.setup_required) throw redirect({ to: '/setup' });
    if (!session.user) throw redirect({ to: '/login', search: { redirect: location.href } });
    return { user: session.user };
  },
  component: Shell,
  errorComponent: AuthCheckFailed,
});

const indexRoute = createRoute({
  getParentRoute: () => appRoute,
  path: '/',
  beforeLoad: () => {
    throw redirect({ to: '/hosts' });
  },
});

export const hostsRoute = createRoute({
  getParentRoute: () => appRoute,
  path: '/hosts',
  validateSearch,
  component: HostsPage,
});

export const hostRoute = createRoute({
  getParentRoute: () => appRoute,
  path: '/hosts/$hostId',
  validateSearch,
  component: HostDetailPage,
});

export const logsRoute = createRoute({
  getParentRoute: () => appRoute,
  path: '/logs',
  validateSearch: (search: Record<string, unknown>): LogSearch => ({
    q: typeof search.q === 'string' && search.q ? search.q : undefined,
    range: isTimeRange(search.range) ? search.range : undefined,
    level: isLogLevel(search.level) ? search.level : undefined,
    host: typeof search.host === 'string' && search.host ? search.host : undefined,
    service: typeof search.service === 'string' && search.service ? search.service : undefined,
    source: typeof search.source === 'string' && search.source ? search.source : undefined,
    live: search.live === true || search.live === 'true' ? true : undefined,
  }),
  component: LogsPage,
});

export const usersRoute = createRoute({
  getParentRoute: () => appRoute,
  path: '/users',
  beforeLoad: ({ context }) => {
    if (!isAdmin(context.user)) throw redirect({ to: '/hosts' });
  },
  component: UsersPage,
});

export const ingestKeysRoute = createRoute({
  getParentRoute: () => appRoute,
  path: '/settings/api-keys',
  beforeLoad: ({ context }) => {
    if (!isAdmin(context.user)) throw redirect({ to: '/hosts' });
  },
  component: IngestKeysPage,
});

export const auditRoute = createRoute({
  getParentRoute: () => appRoute,
  path: '/settings/audit',
  beforeLoad: ({ context }) => {
    if (!isAdmin(context.user)) throw redirect({ to: '/hosts' });
  },
  component: AuditPage,
});

export const retentionRoute = createRoute({
  getParentRoute: () => appRoute,
  path: '/settings/retention',
  beforeLoad: ({ context }) => {
    if (!isAdmin(context.user)) throw redirect({ to: '/hosts' });
  },
  component: RetentionPage,
});

export const accountRoute = createRoute({
  getParentRoute: () => appRoute,
  path: '/account',
  component: AccountPage,
});

export const alertsRoute = createRoute({
  getParentRoute: () => appRoute,
  path: '/alerts',
  validateSearch: (search: Record<string, unknown>): { tab?: 'active' | 'history' } => ({
    tab: search.tab === 'history' ? 'history' : undefined,
  }),
  component: AlertsPage,
});

const rulesRoute = createRoute({
  getParentRoute: () => appRoute,
  path: '/alerts/rules',
  component: AlertRulesPage,
});

/** "new" or a rule id. */
export const ruleRoute = createRoute({
  getParentRoute: () => appRoute,
  path: '/alerts/rules/$ruleId',
  component: AlertRuleEditPage,
});

const silencesRoute = createRoute({
  getParentRoute: () => appRoute,
  path: '/alerts/silences',
  component: SilencesPage,
});

const channelsRoute = createRoute({
  getParentRoute: () => appRoute,
  path: '/alerts/channels',
  beforeLoad: ({ context }) => {
    if (!isAdmin(context.user)) throw redirect({ to: '/alerts' });
  },
  component: ChannelsPage,
});

const routeTree = rootRoute.addChildren([
  loginRoute,
  setupRoute,
  appRoute.addChildren([
    indexRoute,
    hostsRoute,
    hostRoute,
    logsRoute,
    alertsRoute,
    rulesRoute,
    ruleRoute,
    silencesRoute,
    channelsRoute,
    usersRoute,
    ingestKeysRoute,
    auditRoute,
    retentionRoute,
    accountRoute,
  ]),
]);

export function makeRouter(queryClient: QueryClient, history?: RouterHistory) {
  const router = createRouter({
    routeTree,
    history,
    context: { queryClient },
    defaultPreload: false,
    scrollRestoration: true,
    // Never a bare framework error or a blank page: explain and offer a retry (ui-design.md section 8).
    defaultErrorComponent: AuthCheckFailed,
    defaultPendingComponent: SessionPending,
    defaultPendingMs: 300,
  });
  // A 401 from any API call means the session ended (expired, signed out elsewhere,
  // user deleted): forget cached data and go to sign-in, then come back here.
  setUnauthorizedHandler(() => {
    forgetSession(queryClient);
    const here = router.state.location.href;
    if (!router.state.location.pathname.startsWith('/login')) {
      void router.navigate({ to: '/login', search: { redirect: here } });
    }
  });
  return router;
}

declare module '@tanstack/react-router' {
  interface Register {
    router: ReturnType<typeof makeRouter>;
  }
}
