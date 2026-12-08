import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { ActiveAlert, AlertRule, SignalInfo } from '../api/types';
import { describeCondition, extraLabels, formatAlertValue } from '../lib/alerts';
import { jsonResponse, renderAt } from '../test/render';

vi.mock('../components/TimeSeriesChart', () => ({ TimeSeriesChart: () => null }));
afterEach(() => vi.restoreAllMocks());

const admin = { id: 'u1', user_name: 'ada', display_name: 'Ada Admin', role: 'admin' as const };
const viewer = { id: 'u2', user_name: 'vic', display_name: 'Vic Viewer', role: 'viewer' as const };

const SIGNALS: SignalInfo[] = [
  { id: 'host_offline', label: 'Host not reporting', unit: 'seconds', uses_window: false, description: '', default_operator: 'above', default_threshold: 300, filter_keys: [] },
  { id: 'cpu_utilization', label: 'CPU usage', unit: 'percent', uses_window: true, description: 'CPU', default_operator: 'above', default_threshold: 90, filter_keys: [] },
  { id: 'disk_utilization', label: 'Disk usage', unit: 'percent', uses_window: true, description: '', default_operator: 'above', default_threshold: 90,
    filter_keys: ['system.filesystem.mountpoint'] },
  { id: 'log_count', label: 'Log search', unit: 'value', uses_window: true, description: 'Log records', default_operator: 'above', default_threshold: 0,
    filter_keys: [] },
];

const firing: ActiveAlert = {
  id: 'i1', rule_id: 'r1', rule_name: 'Disk almost full', severity: 'warning', signal: 'disk_utilization', unit: 'percent', state: 'firing', value: 93.24,
  operator: 'above', threshold: 90, host_id: 'h1', host_name: 'web-1', labels: { host_id: 'h1', host_name: 'web-1', mountpoint: '/var' },
  active_since: new Date(Date.now() - 600_000).toISOString(), fired_at: new Date(Date.now() - 300_000).toISOString(),
  last_evaluated_at: new Date().toISOString(), silenced: false,
};

type Handler = (init: RequestInit | undefined) => Response;
function mockApi(routes: Record<string, Handler>) {
  const calls: { method: string; url: string; init?: RequestInit }[] = [];
  vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
    const url = String(input);
    const method = init?.method ?? 'GET';
    calls.push({ method, url, init });
    const key = Object.keys(routes)
      .filter((k) => {
        const [m, p] = k.split(' ');
        return m === method && url.startsWith(p!);
      })
      .sort((a, b) => b.length - a.length)[0];
    if (!key) return jsonResponse({ title: `not mocked: ${method} ${url}` }, 500);
    return routes[key]!(init);
  });
  return calls;
}

const base = (user: typeof admin | typeof viewer, alerts: ActiveAlert[]) => ({
  'GET /api/v1/auth/session': () => jsonResponse({ setup_required: false, user }),
  'GET /api/v1/alerts/active': () =>
    jsonResponse({ alerts, firing: alerts.filter((a) => a.state === 'firing').length, pending: 0, no_data: 0 }),
  'GET /api/v1/alerts/signals': () => jsonResponse({ signals: SIGNALS }),
  'GET /api/v1/hosts': () => jsonResponse({ hosts: [], next_cursor: null, metrics_available: true, warnings: [] }),
});

describe('alert helpers', () => {
  it('formats values like the server', () => {
    expect(formatAlertValue('percent', 95.24)).toBe('95.2 %');
    expect(formatAlertValue('seconds', 390)).toBe('6 min 30 s');
    expect(formatAlertValue('seconds', 7200)).toBe('2 h');
    expect(formatAlertValue('ratio', 2.345)).toBe('2.35');
    expect(formatAlertValue('percent', null)).toBe('no data');
  });

  it('describes a rule in one sentence', () => {
    const rule = { signal: 'cpu_utilization', metric: null, operator: 'above' as const, threshold: 90, aggregation: 'avg' as const, window_seconds: 300,
      for_seconds: 600, filters: {} };
    expect(describeCondition(rule, SIGNALS[1])).toBe('CPU usage above 90 % (average over 5 min) for 10 min');
    expect(describeCondition({ ...rule, signal: 'host_offline', threshold: 300, for_seconds: 0 }, SIGNALS[0])).toBe('No data for more than 5 min');
    expect(describeCondition({ ...rule, signal: 'log_count', query: 'level:error', threshold: 5, for_seconds: 0 }, SIGNALS[3]))
      .toBe('More than 5 log records matching "level:error" in 5 min');
    expect(describeCondition({ ...rule, signal: 'disk_utilization', aggregation: 'last', filters: { 'system.filesystem.mountpoint': '/' } }, SIGNALS[2]))
      .toBe('Disk usage above 90 % (latest value) for 10 min, where system.filesystem.mountpoint = /');
  });

  it('shows extra labels without the host ones', () => {
    expect(extraLabels({ host_id: 'x', host_name: 'web-1', mountpoint: '/var' })).toBe('/var');
    expect(extraLabels({ host_id: 'x', queue: 'mail' })).toBe('queue=mail');
  });
});

describe('alerts page', () => {
  it('lists firing alerts with value, threshold and host, and counts them in the sidebar', async () => {
    mockApi(base(viewer, [firing]));
    renderAt('/alerts');
    const table = await screen.findByTestId('active-alerts');
    const row = within(table).getAllByRole('row')[1]!;
    expect(row).toHaveTextContent('Firing');
    expect(row).toHaveTextContent('Warning');
    expect(row).toHaveTextContent('Disk almost full');
    expect(row).toHaveTextContent('web-1 · /var');
    expect(row).toHaveTextContent('93.2 %');
    expect(row).toHaveTextContent('above 90 %');
    expect(within(row).getByRole('link', { name: 'web-1' })).toHaveAttribute('href', '/hosts/h1');
    expect(await screen.findByTestId('firing-count')).toHaveTextContent('1');
    // Viewers cannot silence.
    expect(within(table).queryByRole('button', { name: /silence/i })).toBeNull();
  });

  it('shows "all clear" when nothing fires', async () => {
    mockApi(base(viewer, []));
    renderAt('/alerts');
    expect(await screen.findByTestId('no-alerts')).toHaveTextContent('All clear');
  });

  it('lets an admin silence an alert for its rule and host', async () => {
    const calls = mockApi({
      ...base(admin, [firing]),
      'POST /api/v1/alerts/silences': () => jsonResponse({ id: 's1' }, 201),
    });
    renderAt('/alerts');
    const user = userEvent.setup();
    await user.click(await screen.findByRole('button', { name: /silence/i }));
    await user.selectOptions(screen.getByLabelText('Duration'), '240');
    await user.type(screen.getByLabelText('Reason'), 'resizing the disk');
    await user.click(within(screen.getByRole('form', { name: 'Silence alert' })).getByRole('button', { name: /silence/i }));
    await waitFor(() => expect(calls.some((c) => c.method === 'POST')).toBe(true));
    const post = calls.find((c) => c.method === 'POST')!;
    expect(JSON.parse(String(post.init!.body))).toEqual({ rule_id: 'r1', host_id: 'h1', duration_minutes: 240, comment: 'resizing the disk' });
    expect((post.init!.headers as Record<string, string>)['X-Hostlight-Client']).toBe('web');
  });
});

describe('rule editor', () => {
  it('checks percentage thresholds before submitting and accepts both endpoints', async () => {
    const calls = mockApi({
      ...base(admin, []),
      'GET /api/v1/alerts/channels': () => jsonResponse({ channels: [] }),
    });
    renderAt('/alerts/rules/new');
    const field = await screen.findByLabelText('Threshold (%)');
    const save = screen.getByRole('button', { name: /create rule/i });

    for (const value of ['-0.1', '100.1']) {
      fireEvent.change(field, { target: { value } });
      expect(field).toHaveAccessibleDescription('Percent thresholds are between 0 and 100.');
      expect(save).toBeDisabled();
      fireEvent.submit(field.closest('form')!);
      expect(calls.some((call) => call.method === 'POST')).toBe(false);
    }

    for (const value of ['0', '100']) {
      fireEvent.change(field, { target: { value } });
      expect(field).not.toHaveAttribute('aria-invalid');
      expect(save).toBeEnabled();
    }

    await userEvent.selectOptions(screen.getByLabelText('Watch'), 'host_offline');
    expect(screen.getByLabelText('Threshold (seconds)')).toHaveValue(300);
    expect(save).toBeEnabled();
  });

  it('creates a log search rule without aggregation', async () => {
    const calls = mockApi({
      ...base(admin, []),
      'GET /api/v1/alerts/channels': () => jsonResponse({ channels: [], encrypted_at_rest: true, email_configured: false }),
      'GET /api/v1/alerts/rules': () => jsonResponse({ rules: [] }),
      'POST /api/v1/alerts/rules': () => jsonResponse({ id: 'r8' } as Partial<AlertRule>, 201),
    });
    const { router } = renderAt('/alerts/rules/new');
    const user = userEvent.setup();
    await user.type(await screen.findByLabelText('Name'), 'API errors');
    await user.selectOptions(screen.getByLabelText('Watch'), 'log_count');
    expect(screen.queryByLabelText('Aggregation')).not.toBeInTheDocument();
    await user.type(screen.getByLabelText('Log search'), 'level:error service:api');
    await user.clear(screen.getByLabelText('Threshold'));
    await user.type(screen.getByLabelText('Threshold'), '10');
    expect(screen.getByTestId('rule-preview')).toHaveTextContent('More than 10 log records matching "level:error service:api" in 5 min');
    await user.click(screen.getByRole('button', { name: /create rule/i }));
    await waitFor(() => expect(router.state.location.pathname).toBe('/alerts/rules'));
    expect(JSON.parse(String(calls.find((c) => c.method === 'POST')!.init!.body))).toMatchObject({
      name: 'API errors', signal: 'log_count', query: 'level:error service:api', threshold: 10, metric: null,
    });
  });

  it('shows "Not checked yet" for a rule that has never been evaluated, not OK', async () => {
    // Regression (independent test U8): a new rule showed "OK" before its first check.
    const rule = (id: string, name: string, checked: string | null) =>
      ({
        id, name, severity: 'warning', signal: 'cpu_utilization', operator: 'above', threshold: 90, aggregation: 'avg', window_seconds: 300,
        for_seconds: 0, host_ids: [], channel_ids: [], filters: {}, enabled: true, repeat_interval_seconds: 0, firing: 0, pending: 0, no_data: 0,
        last_evaluated_at: checked, last_error: null,
      }) as unknown as AlertRule;
    mockApi({
      ...base(admin, []),
      'GET /api/v1/alerts/rules': () => jsonResponse({ rules: [rule('r1', 'Fresh CPU rule', null), rule('r2', 'Checked CPU rule', new Date().toISOString())] }),
    });
    renderAt('/alerts/rules');
    const fresh = (await screen.findByRole('link', { name: 'Fresh CPU rule' })).closest('tr')!;
    expect(within(fresh).getByText('Not checked yet')).toBeInTheDocument();
    const old = screen.getByRole('link', { name: 'Checked CPU rule' }).closest('tr')!;
    expect(within(old).queryByText('Not checked yet')).not.toBeInTheDocument();
  });

  it('creates a rule from the form with a live summary', async () => {
    const calls = mockApi({
      ...base(admin, []),
      'GET /api/v1/alerts/channels': () =>
        jsonResponse({ channels: [{ id: 'c1', name: 'Pager', type: 'webhook', send_all: false, enabled: true, addresses: [], url_hint: null, has_secret: false }],
          encrypted_at_rest: true, email_configured: false }),
      'GET /api/v1/alerts/rules': () => jsonResponse({ rules: [] }),
      'POST /api/v1/alerts/rules': () => jsonResponse({ id: 'r9' } as Partial<AlertRule>, 201),
    });
    const { router } = renderAt('/alerts/rules/new');
    const user = userEvent.setup();
    await user.type(await screen.findByLabelText('Name'), 'Busy CPU');
    await user.selectOptions(screen.getByLabelText('Severity'), 'critical');
    await user.clear(screen.getByLabelText('Threshold (%)'));
    await user.type(screen.getByLabelText('Threshold (%)'), '85');
    await user.selectOptions(screen.getByLabelText('For'), '600');
    await user.selectOptions(screen.getByLabelText('Notify while firing'), '14400');
    expect(screen.getByLabelText('Notify while firing')).toHaveDisplayValue('Every 4 h');
    await user.click(await screen.findByRole('checkbox', { name: 'Pager' }));
    expect(screen.getByTestId('rule-preview')).toHaveTextContent('CPU usage above 85 % (average over 5 min) for 10 min');
    await user.click(screen.getByRole('button', { name: /create rule/i }));
    await waitFor(() => expect(router.state.location.pathname).toBe('/alerts/rules'));
    const post = calls.find((c) => c.method === 'POST')!;
    expect(JSON.parse(String(post.init!.body))).toMatchObject({
      name: 'Busy CPU', severity: 'critical', signal: 'cpu_utilization', operator: 'above', threshold: 85, aggregation: 'avg', window_seconds: 300,
      for_seconds: 600, host_ids: [], channel_ids: ['c1'], filters: {}, enabled: true, repeat_interval_seconds: 14400,
    });
  });
});
