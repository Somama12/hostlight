import { createRootRoute, createRoute, createRouter, redirect } from '@tanstack/react-router';
import { Shell, NotFound } from './components/Shell';
import { HostDetailPage } from './pages/HostDetailPage';
import { HostsPage } from './pages/HostsPage';
import { isRefreshInterval, isTimeRange, type RefreshInterval, type TimeRange } from './lib/time';

export interface DashboardSearch {
  range?: TimeRange;
  refresh?: RefreshInterval;
}

/** Time range and refresh live in the URL so views can be shared (theme.md section 6). */
export function validateSearch(search: Record<string, unknown>): DashboardSearch {
  return {
    range: isTimeRange(search.range) ? search.range : undefined,
    refresh: isRefreshInterval(search.refresh) ? search.refresh : undefined,
  };
}

const rootRoute = createRootRoute({ component: Shell, notFoundComponent: NotFound });

const indexRoute = createRoute({
  getParentRoute: () => rootRoute,
  path: '/',
  beforeLoad: () => {
    throw redirect({ to: '/hosts' });
  },
});

export const hostsRoute = createRoute({
  getParentRoute: () => rootRoute,
  path: '/hosts',
  validateSearch,
  component: HostsPage,
});

export const hostRoute = createRoute({
  getParentRoute: () => rootRoute,
  path: '/hosts/$hostId',
  validateSearch,
  component: HostDetailPage,
});

const routeTree = rootRoute.addChildren([indexRoute, hostsRoute, hostRoute]);

export function makeRouter() {
  return createRouter({ routeTree, defaultPreload: false, scrollRestoration: true });
}

declare module '@tanstack/react-router' {
  interface Register {
    router: ReturnType<typeof makeRouter>;
  }
}
