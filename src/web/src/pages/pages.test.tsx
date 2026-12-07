import { screen, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { Host, HostListResponse } from '../api/types';
import { jsonResponse, renderAt } from '../test/render';
import { detailValue } from './AuditPage';

// uPlot draws on canvas, which jsdom lacks; the chart wrapper is covered by the Playwright tests.
vi.mock('../components/TimeSeriesChart', () => ({
  TimeSeriesChart: ({ label, lines }: { label: string; lines: { label: string }[] }) => (
    <div role="img" aria-label={label}>
      {lines.map((l) => l.label).join(',')}
    </div>
  ),
}));

afterEach(() => vi.restoreAllMocks());

const host = (over: Partial<Host> = {}): Host => ({
  id: '01a244b1-499f-7f80-99b7-26665b6a7ceb',
  host_name: 'web-1',
  status: 'online',
  last_seen_at: new Date().toISOString(),
  last_heartbeat_at: null,
  enrolled_at: '2026-12-05T00:00:00Z',
  revoked_at: null,
  machine_id: 'm',
  os_name: 'Ubuntu',
  os_version: '24.04',
  os_description: 'Ubuntu 24.04.5 LTS',
  kernel_version: '6.8.0',
  arch: 'amd64',
  cpu_model: 'Xeon',
  logical_cpus: 4,
  memory_bytes: 8 * 1024 ** 3,
  agent_version: '0.1.0',
  summary: {
    cpu_utilization: 0.129,
    memory_utilization: 0.5,
    memory_used_bytes: 4 * 1024 ** 3,
    memory_total_bytes: 8 * 1024 ** 3,
    memory_available_bytes: 4 * 1024 ** 3,
    swap_used_bytes: 0,
    swap_total_bytes: 0,
    swap_utilization: null,
    load_1m: 0.42,
    load_5m: 0.3,
    load_15m: 0.2,
    uptime_seconds: 7200,
    logical_cpus: 4,
    processes_running: 2,
    max_filesystem_utilization: 0.93,
    filesystems: [{ mountpoint: '/', device: '/dev/sda1', type: 'ext4', used_bytes: 93, available_bytes: 7, utilization: 0.93 }],
    last_sample_at: new Date().toISOString(),
  },
  ...over,
});

const list = (hosts: Host[], extra: Partial<HostListResponse> = {}): HostListResponse => ({
  hosts,
  next_cursor: null,
  metrics_available: true,
  warnings: [],
  ...extra,
});

const signedIn = () => jsonResponse({ setup_required: false, user: { id: 'u1', user_name: 'ada', display_name: 'Ada', role: 'admin' } });

function mockApi(routes: Record<string, () => Response>) {
  routes = { '/api/v1/auth/session': signedIn, ...routes };
  return vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
    const url = String(input);
    const key = Object.keys(routes).find((k) => url.startsWith(k));
    if (!key) return jsonResponse({ title: 'not mocked: ' + url }, 500);
    return routes[key]!();
  });
}

describe('Hosts page', () => {
  it('lists hosts with status and latest values', async () => {
    mockApi({ '/api/v1/hosts?': () => jsonResponse(list([host(), host({ id: 'b', host_name: 'db-1', status: 'offline', summary: null })])) });
    renderAt('/hosts');
    const table = await screen.findByTestId('hosts-table');
    const rows = within(table).getAllByRole('row');
    expect(rows).toHaveLength(3);
    expect(within(rows[1]!).getByText('web-1')).toBeInTheDocument();
    expect(within(rows[1]!).getByText('Online')).toBeInTheDocument();
    expect(within(rows[1]!).getByText('12.9%')).toBeInTheDocument();
    expect(within(rows[1]!).getByText('93%')).toBeInTheDocument();
    expect(within(rows[2]!).getByText('Offline')).toBeInTheDocument();
    expect(within(rows[2]!).getAllByText('No data').length).toBeGreaterThan(0);
  });

  it('lets an admin create a one-line install command for a new host', async () => {
    const fetch = mockApi({
      '/api/v1/hosts?': () => jsonResponse(list([])),
      '/api/v1/version': () => jsonResponse({ version: '0.1.0', commit: 'abc1234', release: true }),
      '/api/v1/enrollment-tokens': () =>
        jsonResponse({ id: 't1', token: 'hlet_testtoken', expires_at: '2030-01-01T00:00:00Z', max_uses: 1 }, 201),
    });
    renderAt('/hosts');
    const empty = await screen.findByTestId('no-hosts');
    within(empty).getByRole('button', { name: /add host/i }).click();
    (await screen.findByRole('button', { name: /create install command/i })).click();
    const cmd = await screen.findByTestId('agent-install-command');
    expect(cmd).toHaveTextContent('raw.githubusercontent.com/Somama12/hostlight/v0.1.0/scripts/install-agent.sh');
    expect(cmd).toHaveTextContent(`--server ${window.location.origin} --token hlet_testtoken`);
    const post = fetch.mock.calls.find(([u]) => String(u).startsWith('/api/v1/enrollment-tokens'));
    expect(JSON.parse(String((post![1] as RequestInit).body))).toEqual({ ttl_hours: 24, max_uses: 1 });
    expect(await screen.findByTestId('server-version')).toHaveTextContent('Hostlight v0.1.0');
  });

  it('tells viewers to ask an admin to add a host', async () => {
    mockApi({
      '/api/v1/auth/session': () => jsonResponse({ setup_required: false, user: { id: 'u2', user_name: 'bo', display_name: 'Bo', role: 'viewer' } }),
      '/api/v1/hosts?': () => jsonResponse(list([])),
      '/api/v1/version': () => jsonResponse({ version: '0.0.0-dev', commit: null, release: false }),
    });
    renderAt('/hosts');
    const empty = await screen.findByTestId('no-hosts');
    expect(empty).toHaveTextContent('Ask an administrator');
    expect(within(empty).queryByRole('button', { name: /add host/i })).toBeNull();
    expect(await screen.findByTestId('server-version')).toHaveTextContent('Hostlight 0.0.0-dev');
  });

  it('shows the inventory with a warning when metrics are unavailable', async () => {
    mockApi({
      '/api/v1/hosts?': () =>
        jsonResponse(list([host({ summary: null })], { metrics_available: false, warnings: ['Metrics are temporarily unavailable'] })),
    });
    renderAt('/hosts');
    expect(await screen.findByText('Metrics are temporarily unavailable')).toBeInTheDocument();
    expect(screen.getByText('web-1')).toBeInTheDocument();
  });

  it('shows an error with the correlation id and a retry button', { timeout: 15000 }, async () => {
    mockApi({
      '/api/v1/hosts?': () =>
        jsonResponse({ title: 'Service unavailable', detail: 'The host inventory (PostgreSQL) is unavailable.', trace_id: 'abc-123' }, 503),
    });
    renderAt('/hosts');
    // 503 is retried twice with backoff before the error shows.
    expect(await screen.findByText('Could not load hosts', undefined, { timeout: 8000 })).toBeInTheDocument();
    expect(screen.getByText('The host inventory (PostgreSQL) is unavailable.')).toBeInTheDocument();
    expect(screen.getByText(/abc-123/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /retry/i })).toBeInTheDocument();
  });
});

describe('Host detail page', () => {
  const series = (metric: string, labelKey: string, labelValues: string[], values: (number | null)[]) =>
    labelValues.map((v) => ({ metric, unit: '1', kind: 'gauge', labels: { [labelKey]: v }, values }));

  it('shows stats, charts from the API, and file systems', async () => {
    const h = host();
    const fetchMock = mockApi({
      [`/api/v1/hosts/${h.id}/timeseries`]: () =>
        jsonResponse({
          host_id: h.id,
          from: '',
          to: '',
          step_seconds: 30,
          timestamps: [1, 2],
          truncated: false,
          series: series('system.cpu.utilization', 'cpu.mode', ['user', 'idle', 'system'], [0.1, 0.2]),
        }),
      [`/api/v1/hosts/${h.id}`]: () => jsonResponse({ host: h, metrics_available: true, warnings: [] }),
      '/api/v1/hosts?': () => jsonResponse(list([h])),
    });
    renderAt(`/hosts/${h.id}?range=6h`);
    await screen.findByText('Ubuntu 24.04.5 LTS');
    expect(screen.getByTestId('host-title')).toHaveTextContent('web-1');
    expect(screen.getByTestId('stat-cpu')).toHaveTextContent('12.9%');
    expect(screen.getByTestId('stat-swap')).toHaveTextContent('No swap configured');
    expect(screen.getByTestId('stat-uptime')).toHaveTextContent('2h 0m');
    expect(screen.getByTestId('panel-swap-usage')).toHaveTextContent('This host has no swap configured.');
    const cpu = await screen.findByRole('img', { name: /CPU usage/ });
    expect(cpu).toHaveTextContent('User,System'); // idle excluded, fixed order
    expect(screen.getByTestId('panel-filesystems')).toHaveTextContent('/dev/sda1');
    const urls = fetchMock.mock.calls.map((c) => String(c[0]));
    expect(urls.some((u) => u.includes('/timeseries?range=6h&metric=system.cpu.utilization&group_by=cpu.mode'))).toBe(true);
    expect(screen.getByRole('button', { name: '6h' })).toHaveAttribute('aria-pressed', 'true');
  });

  it('shows not found for an unknown host', async () => {
    mockApi({
      '/api/v1/hosts/nope': () => jsonResponse({ title: 'Host not found', status: 404 }, 404),
      '/api/v1/hosts?': () => jsonResponse(list([])),
    });
    renderAt('/hosts/nope');
    expect(await screen.findByTestId('host-not-found')).toBeInTheDocument();
  });

  it('shows an error inside a panel when its query fails, and no data when empty', { timeout: 15000 }, async () => {
    const h = host();
    mockApi({
      [`/api/v1/hosts/${h.id}/timeseries?range=1h&metric=system.network.io`]: () =>
        jsonResponse({ title: 'Service unavailable', detail: 'The metrics store (ClickHouse) is unavailable.' }, 503),
      [`/api/v1/hosts/${h.id}/timeseries`]: () =>
        jsonResponse({ host_id: h.id, from: '', to: '', step_seconds: 30, timestamps: [1], truncated: false, series: [] }),
      [`/api/v1/hosts/${h.id}`]: () => jsonResponse({ host: h, metrics_available: true, warnings: [] }),
      '/api/v1/hosts?': () => jsonResponse(list([h])),
    });
    renderAt(`/hosts/${h.id}`);
    const net = await screen.findByTestId('panel-network-traffic');
    expect(await within(net).findByText('The metrics store (ClickHouse) is unavailable.', undefined, { timeout: 8000 })).toBeInTheDocument();
    expect(await within(screen.getByTestId('panel-cpu-usage')).findByText('No data in this time range')).toBeInTheDocument();
  });
});

describe('audit details', () => {
  it('shows timestamps as local date and time, other values as they are', () => {
    expect(detailValue('2026-12-07T02:30:40.3598967+00:00')).not.toContain('T02:30');
    expect(detailValue('2026-12-07T02:30:40.3598967+00:00')).toMatch(/2026/);
    expect(detailValue(10)).toBe('10');
    expect(detailValue('webhook')).toBe('webhook');
  });
});
