import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { AuditEvent, IngestKey, RetentionSettings, SessionResponse, User } from '../api/types';
import { safeRedirect, passwordProblem } from '../lib/session';
import { jsonResponse, renderAt } from '../test/render';
import { AUTH_RETRY_MS } from '../components/Shell';

// uPlot needs canvas and matchMedia, which jsdom lacks; charts are covered by the Playwright tests.
vi.mock('../components/TimeSeriesChart', () => ({ TimeSeriesChart: () => null }));

afterEach(() => vi.restoreAllMocks());

const admin = { id: 'u1', user_name: 'ada', display_name: 'Ada Admin', role: 'admin' as const };
const viewer = { id: 'u2', user_name: 'vic', display_name: 'Vic Viewer', role: 'viewer' as const };
const session = (s: Partial<SessionResponse>) => () => jsonResponse({ setup_required: false, user: null, ...s });
const emptyHosts = () => jsonResponse({ hosts: [], next_cursor: null, metrics_available: true, warnings: [] });

type Handler = (init: RequestInit | undefined) => Response;

/** Routes match on "METHOD path-prefix"; every call is recorded. */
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

describe('sign-in', () => {
  it('sends a signed-out visitor to the sign-in page and back after signing in', async () => {
    let signedIn = false;
    const calls = mockApi({
      'GET /api/v1/auth/session': () => session({ user: signedIn ? admin : null })(),
      'POST /api/v1/auth/login': (init) => {
        const body = JSON.parse(String(init?.body)) as { user_name: string; password: string };
        if (body.password !== 'correct horse battery') return jsonResponse({ title: 'Sign-in failed', detail: 'The user name or password is not correct.' }, 401);
        signedIn = true;
        return jsonResponse({ setup_required: false, user: admin });
      },
      'GET /api/v1/hosts': emptyHosts,
    });
    const { router } = renderAt('/hosts?refresh=off');
    expect(await screen.findByRole('heading', { name: 'Sign in' })).toBeInTheDocument();
    expect(router.state.location.search).toEqual({ redirect: '/hosts?refresh=off' });

    const user = userEvent.setup();
    await user.type(screen.getByLabelText('User name'), 'ada');
    await user.type(screen.getByLabelText('Password'), 'wrong password');
    await user.click(screen.getByRole('button', { name: /sign in/i }));
    expect(await screen.findByRole('alert')).toHaveTextContent('The user name or password is not correct.');
    expect(screen.getByLabelText('Password')).toHaveValue('');

    await user.type(screen.getByLabelText('Password'), 'correct horse battery');
    await user.click(screen.getByRole('button', { name: /sign in/i }));
    expect(await screen.findByTestId('no-hosts')).toBeInTheDocument();
    expect(router.state.location.pathname).toBe('/hosts');
    expect(router.state.location.search).toEqual({ refresh: 'off' });
    expect(within(screen.getByTestId('user-menu')).getByText('Ada Admin')).toBeInTheDocument();

    const login = calls.find((c) => c.method === 'POST')!;
    expect((login.init?.headers as Record<string, string>)['X-Hostlight-Client']).toBe('web');
  });

  it('returns to sign-in when the API answers 401 (session ended elsewhere)', async () => {
    mockApi({
      'GET /api/v1/auth/session': session({ user: viewer }),
      'GET /api/v1/hosts': () => jsonResponse({ title: 'Sign-in required' }, 401),
    });
    const { router } = renderAt('/hosts');
    expect(await screen.findByRole('heading', { name: 'Sign in' })).toBeInTheDocument();
    expect(router.state.location.pathname).toBe('/login');
  });

  it('signs out', async () => {
    let out = false;
    const calls = mockApi({
      'GET /api/v1/auth/session': () => session({ user: out ? null : viewer })(),
      'POST /api/v1/auth/logout': () => {
        out = true;
        return new Response(null, { status: 204 });
      },
      'GET /api/v1/hosts': emptyHosts,
    });
    const { router } = renderAt('/hosts');
    await userEvent.setup().click(await screen.findByRole('button', { name: 'Sign out' }));
    expect(await screen.findByRole('heading', { name: 'Sign in' })).toBeInTheDocument();
    expect(router.state.location.pathname).toBe('/login');
    expect(calls.some((c) => c.method === 'POST' && c.url === '/api/v1/auth/logout')).toBe(true);
  });

  it('shows a retry, not a sign-in form, when the session cannot be checked', async () => {
    mockApi({ 'GET /api/v1/auth/session': () => jsonResponse({ title: 'Service unavailable', detail: 'PostgreSQL is unavailable' }, 503) });
    renderAt('/hosts');
    expect(await screen.findByText('Could not check your session')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /retry/i })).toBeInTheDocument();
    expect(screen.queryByRole('heading', { name: 'Sign in' })).not.toBeInTheDocument();
  });

  it('recovers by itself when the server can check sessions again', async () => {
    // Regression (independent retest N1): the page stayed on the error until Retry was clicked.
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      let down = true;
      mockApi({
        'GET /api/v1/auth/session': () =>
          down ? jsonResponse({ title: 'Service unavailable', detail: 'PostgreSQL is unavailable' }, 503) : session({ user: viewer })(),
        'GET /api/v1/hosts': emptyHosts,
      });
      const { router } = renderAt('/hosts');
      expect(await screen.findByText('Could not check your session')).toBeInTheDocument();
      down = false;
      await vi.advanceTimersByTimeAsync(AUTH_RETRY_MS + 100);
      await waitFor(() => expect(screen.queryByText('Could not check your session')).not.toBeInTheDocument());
      expect(router.state.location.pathname).toBe('/hosts');
    } finally {
      vi.useRealTimers();
    }
  });

  it('explains the problem on the sign-in page too, not a bare framework error', async () => {
    // Regression (independent test T51): /login showed only "Something went wrong!".
    mockApi({ 'GET /api/v1/auth/session': () => jsonResponse({ title: 'Service unavailable', detail: 'PostgreSQL is unavailable' }, 503) });
    renderAt('/login');
    expect(await screen.findByText('Could not check your session')).toBeInTheDocument();
    expect(screen.getByText('PostgreSQL is unavailable')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /retry/i })).toBeInTheDocument();
  });
});

describe('demo mode', () => {
  it('lets a visitor explore a demo instance as a read-only viewer without a password', async () => {
    let signedIn = false;
    const calls = mockApi({
      'GET /api/v1/auth/session': () => session({ demo: true, user: signedIn ? viewer : null })(),
      'POST /api/v1/auth/demo': () => {
        signedIn = true;
        return jsonResponse({ setup_required: false, user: viewer, demo: true });
      },
      'GET /api/v1/hosts': emptyHosts,
    });
    renderAt('/hosts');
    expect(await screen.findByRole('heading', { name: 'Hostlight live demo' })).toBeInTheDocument();
    // Operators can still sign in with a password.
    expect(screen.getByLabelText('Password')).toBeInTheDocument();

    await userEvent.setup().click(screen.getByRole('button', { name: /explore the demo/i }));
    expect(await screen.findByText('You are exploring a read-only demo.')).toBeInTheDocument();
    expect(calls.filter((c) => c.method === 'POST').map((c) => c.url)).toEqual(['/api/v1/auth/demo']);
  });

  it('shows no demo button or banner on a normal server', async () => {
    mockApi({
      'GET /api/v1/auth/session': session({}),
    });
    renderAt('/login');
    expect(await screen.findByRole('heading', { name: 'Sign in' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /explore the demo/i })).not.toBeInTheDocument();
  });
});

describe('first-run setup', () => {
  it('fills in the setup code passed in the address fragment and clears it', async () => {
    window.history.replaceState(null, '', '/setup#code=abcd-efgh-jkmn');
    mockApi({ 'GET /api/v1/auth/session': session({ setup_required: true }) });
    renderAt('/setup');
    expect(await screen.findByLabelText('Setup code')).toHaveValue('ABCD-EFGH-JKMN');
    expect(window.location.hash).toBe('');
  });

  it('asks for the setup code and creates the administrator', async () => {
    let done = false;
    const calls = mockApi({
      'GET /api/v1/auth/session': () => session(done ? { user: admin } : { setup_required: true })(),
      'POST /api/v1/auth/setup': () => {
        done = true;
        return jsonResponse({ setup_required: false, user: admin });
      },
      'GET /api/v1/hosts': emptyHosts,
    });
    const { router } = renderAt('/');
    expect(await screen.findByRole('heading', { name: 'Welcome to Hostlight' })).toBeInTheDocument();
    expect(router.state.location.pathname).toBe('/setup');

    const user = userEvent.setup();
    await user.type(screen.getByLabelText('Setup code'), 'ABCD-EFGH-JKMN');
    await user.type(screen.getByLabelText('User name'), 'ada');
    await user.type(screen.getByLabelText('Password'), 'short');
    await user.type(screen.getByLabelText('Confirm password'), 'different');
    await user.click(screen.getByRole('button', { name: /create administrator/i }));
    expect(screen.getByText('Use at least 12 characters.')).toBeInTheDocument();
    expect(screen.getByText('The passwords do not match.')).toBeInTheDocument();
    expect(calls.some((c) => c.method === 'POST')).toBe(false);

    await user.clear(screen.getByLabelText('Password'));
    await user.type(screen.getByLabelText('Password'), 'correct horse battery');
    await user.clear(screen.getByLabelText('Confirm password'));
    await user.type(screen.getByLabelText('Confirm password'), 'correct horse battery');
    await user.click(screen.getByRole('button', { name: /create administrator/i }));
    expect(await screen.findByTestId('no-hosts')).toBeInTheDocument();
    const body = JSON.parse(String(calls.find((c) => c.method === 'POST')!.init!.body));
    expect(body).toEqual({ setup_code: 'ABCD-EFGH-JKMN', user_name: 'ada', password: 'correct horse battery' });
  });

  it('is not reachable once an administrator exists', async () => {
    mockApi({ 'GET /api/v1/auth/session': session({}) });
    const { router } = renderAt('/setup');
    expect(await screen.findByRole('heading', { name: 'Sign in' })).toBeInTheDocument();
    expect(router.state.location.pathname).toBe('/login');
  });
});

describe('roles', () => {
  const users: User[] = [
    { ...admin, created_at: '2026-12-01T00:00:00Z', last_login_at: new Date().toISOString() },
    { ...viewer, created_at: '2026-12-02T00:00:00Z', last_login_at: null },
  ];

  it('hides user management from viewers', async () => {
    mockApi({ 'GET /api/v1/auth/session': session({ user: viewer }), 'GET /api/v1/hosts': emptyHosts });
    const { router } = renderAt('/users');
    expect(await screen.findByTestId('no-hosts')).toBeInTheDocument();
    expect(router.state.location.pathname).toBe('/hosts');
    expect(screen.queryByRole('link', { name: 'Users' })).not.toBeInTheDocument();
  });

  it('confirms a role change for another user and refreshes the list', async () => {
    let role = viewer.role;
    const calls = mockApi({
      'GET /api/v1/auth/session': session({ user: admin }),
      'GET /api/v1/users': () => jsonResponse({ users: [users[0], { ...users[1], role }] }),
      'PUT /api/v1/users/u2/role': (init) => {
        role = JSON.parse(String(init!.body)).role;
        return new Response(null, { status: 204 });
      },
    });
    renderAt('/users');
    const change = await screen.findByRole('button', { name: 'Change role for vic' });
    expect(screen.queryByRole('button', { name: 'Change role for ada' })).not.toBeInTheDocument();
    const user = userEvent.setup();
    await user.click(change);
    await user.click(screen.getByRole('button', { name: 'Cancel' }));
    expect(calls.some((c) => c.method === 'PUT')).toBe(false);
    await user.click(screen.getByRole('button', { name: 'Change role for vic' }));
    await user.click(screen.getByRole('button', { name: 'Confirm role change' }));
    await waitFor(() => expect(screen.getByRole('row', { name: /vic/i })).toHaveTextContent('Admin'));
  });

  it('lets admins list, add and delete users', async () => {
    const calls = mockApi({
      'GET /api/v1/auth/session': session({ user: admin }),
      'GET /api/v1/users': () => jsonResponse({ users }),
      'POST /api/v1/users': () => jsonResponse(users[1], 201),
      'DELETE /api/v1/users/': () => new Response(null, { status: 204 }),
    });
    renderAt('/users');
    const table = await screen.findByTestId('users-table');
    const rows = within(table).getAllByRole('row');
    expect(rows).toHaveLength(3);
    expect(rows[1]).toHaveTextContent('You'); // no delete button for yourself
    expect(rows[2]).toHaveTextContent('Never');

    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: 'Add user' }));
    const form = screen.getByRole('region', { name: 'Add user' });
    await user.type(within(form).getByLabelText('User name'), 'bob');
    await user.selectOptions(within(form).getByLabelText('Role'), 'admin');
    await user.type(within(form).getByLabelText('Initial password'), 'a long initial password');
    await user.click(within(form).getByRole('button', { name: 'Add user' }));
    await waitFor(() => expect(screen.queryByRole('region', { name: 'Add user' })).not.toBeInTheDocument());
    const post = calls.find((c) => c.method === 'POST')!;
    expect(JSON.parse(String(post.init!.body))).toEqual({ user_name: 'bob', password: 'a long initial password', role: 'admin' });

    await user.click(screen.getByRole('button', { name: 'Delete vic' }));
    await user.click(screen.getByRole('button', { name: 'Delete vic' }));
    await waitFor(() => expect(calls.some((c) => c.method === 'DELETE' && c.url === '/api/v1/users/u2')).toBe(true));
  });
});

describe('API keys', () => {
  const keys: IngestKey[] = [
    { id: 'k1', name: 'checkout', key_prefix: 'hlik_ab12cd', created_by: 'ada', created_at: '2026-12-01T00:00:00Z', last_used_at: null, revoked_at: null },
    { id: 'k2', name: 'old', key_prefix: 'hlik_zz99yy', created_by: null, created_at: '2026-11-01T00:00:00Z', last_used_at: null, revoked_at: '2026-11-02T00:00:00Z' },
  ];

  it('are for admins only', async () => {
    mockApi({ 'GET /api/v1/auth/session': session({ user: viewer }), 'GET /api/v1/hosts': emptyHosts });
    const { router } = renderAt('/settings/api-keys');
    expect(await screen.findByTestId('no-hosts')).toBeInTheDocument();
    expect(router.state.location.pathname).toBe('/hosts');
    expect(screen.queryByRole('link', { name: 'API keys' })).not.toBeInTheDocument();
  });

  it('can be created, shown once with setup snippets, and revoked', async () => {
    const created = { key: { ...keys[0]!, id: 'k3', name: 'edge-collector' }, secret: 'hlik_secretvalue123' };
    const calls = mockApi({
      'GET /api/v1/auth/session': session({ user: admin }),
      'GET /api/v1/ingest-keys': () => jsonResponse({ keys }),
      'POST /api/v1/ingest-keys': () => jsonResponse(created, 201),
      'DELETE /api/v1/ingest-keys/': () => new Response(null, { status: 204 }),
    });
    renderAt('/settings/api-keys');
    const table = await screen.findByTestId('ingest-keys-table');
    const rows = within(table).getAllByRole('row');
    expect(rows).toHaveLength(3);
    expect(rows[1]).toHaveTextContent('hlik_ab12cd');
    expect(rows[2]).toHaveTextContent('Revoked');
    expect(within(rows[2]!).queryByRole('button')).not.toBeInTheDocument();

    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: 'Create key' }));
    const form = screen.getByRole('region', { name: 'Create API key' });
    await user.click(within(form).getByRole('button', { name: 'Create key' }));
    expect(within(form).getByText(/Give the key a name/)).toBeInTheDocument();
    expect(calls.some((c) => c.method === 'POST')).toBe(false);

    await user.type(within(form).getByLabelText('Name'), 'edge-collector');
    await user.click(within(form).getByRole('button', { name: 'Create key' }));
    const shown = await screen.findByRole('region', { name: 'New API key' });
    expect(within(shown).getByTestId('ingest-key-secret')).toHaveTextContent('hlik_secretvalue123');
    expect(shown).toHaveTextContent('OTEL_EXPORTER_OTLP_HEADERS');
    expect(JSON.parse(String(calls.find((c) => c.method === 'POST')!.init!.body))).toEqual({ name: 'edge-collector' });
    await user.click(within(shown).getByRole('button', { name: 'Done' }));
    expect(screen.queryByRole('region', { name: 'New API key' })).not.toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: 'Revoke checkout' }));
    await user.click(screen.getByRole('button', { name: 'Revoke checkout' }));
    await waitFor(() => expect(calls.some((c) => c.method === 'DELETE' && c.url === '/api/v1/ingest-keys/k1')).toBe(true));
  });
});

describe('audit log', () => {
  const ev = (id: number, action: string, extra: Partial<AuditEvent> = {}): AuditEvent => ({
    id,
    at: new Date().toISOString(),
    actor: 'ada',
    actor_user_id: 'u1',
    ip_address: '203.0.113.7',
    action,
    target_type: null,
    target_id: null,
    target_name: null,
    details: null,
    ...extra,
  });

  it('is hidden from viewers', async () => {
    mockApi({ 'GET /api/v1/auth/session': session({ user: viewer }), 'GET /api/v1/hosts': emptyHosts });
    const { router } = renderAt('/settings/audit');
    expect(await screen.findByTestId('no-hosts')).toBeInTheDocument();
    expect(router.state.location.pathname).toBe('/hosts');
    expect(screen.queryByRole('link', { name: 'Audit log' })).not.toBeInTheDocument();
  });

  it('lists entries, filters by area and loads older pages', async () => {
    const calls = mockApi({
      'GET /api/v1/auth/session': session({ user: admin }),
      'GET /api/v1/audit-events': (init) => {
        void init;
        const url = calls[calls.length - 1]!.url;
        if (url.includes('cursor=2')) return jsonResponse({ events: [ev(1, 'auth.sign_in')], next_cursor: null });
        if (url.includes('action=user')) return jsonResponse({ events: [ev(5, 'user.deleted', { target_name: 'bob' })], next_cursor: null });
        return jsonResponse({
          events: [
            ev(3, 'user.created', { target_name: 'vic', details: { role: 'viewer' } }),
            ev(2, 'auth.sign_in_failed', { actor: 'mallory', actor_user_id: null }),
          ],
          next_cursor: '2',
        });
      },
    });
    renderAt('/settings/audit');
    const table = await screen.findByTestId('audit-table');
    const rows = within(table).getAllByRole('row');
    expect(rows[1]).toHaveTextContent('Created user vic');
    expect(rows[1]).toHaveTextContent('role: viewer');
    expect(rows[1]).toHaveTextContent('203.0.113.7');
    expect(rows[2]).toHaveTextContent('mallory');
    expect(rows[2]).toHaveTextContent('Failed to sign in');

    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: 'Load older entries' }));
    await waitFor(() => expect(within(screen.getByTestId('audit-table')).getAllByRole('row')).toHaveLength(4));
    expect(screen.queryByRole('button', { name: 'Load older entries' })).not.toBeInTheDocument();

    await user.selectOptions(screen.getByLabelText('Show'), 'user');
    await waitFor(() => expect(screen.getByTestId('audit-table')).toHaveTextContent('Deleted user bob'));
    expect(calls.some((c) => c.url.includes('action=user'))).toBe(true);
  });
});

describe('data retention', () => {
  const settings: RetentionSettings = {
    logs_days: 7,
    logs_days_source: 'config',
    logs_days_updated_at: null,
    logs_days_updated_by: null,
    metrics_days: 15,
    alert_history_days: 30,
    audit_days: 365,
    storage: [
      { table: 'logs', rows: 1200, bytes_on_disk: 2048 },
      { table: 'metric_samples', rows: 0, bytes_on_disk: 0 },
    ],
  };

  it('shows the current settings and saves a new log retention with a warning when shorter', async () => {
    const calls = mockApi({
      'GET /api/v1/auth/session': session({ user: admin }),
      'GET /api/v1/settings/retention': () => jsonResponse(settings),
      'PUT /api/v1/settings/retention': (init) => {
        const body = JSON.parse(String(init!.body));
        return jsonResponse({ ...settings, logs_days: body.logs_days, logs_days_source: 'ui', logs_days_updated_by: 'ada', logs_days_updated_at: new Date().toISOString() });
      },
    });
    renderAt('/settings/retention');
    const input = await screen.findByLabelText('Keep logs for (days)');
    expect(input).toHaveValue(7);
    expect(screen.getByText(/from the server configuration/)).toBeInTheDocument();
    expect(screen.getByTestId('fixed-retention')).toHaveTextContent('15 days');
    expect(screen.getByTestId('storage-table')).toHaveTextContent('Log records');
    const save = screen.getByRole('button', { name: 'Save' });
    expect(save).toBeDisabled();

    const user = userEvent.setup();
    await user.clear(input);
    await user.type(input, '400');
    expect(screen.getByText(/from 1 to 365/)).toBeInTheDocument();
    expect(save).toBeDisabled();

    await user.clear(input);
    await user.type(input, '3');
    expect(screen.getByRole('alert')).toHaveTextContent('older than 3 days will be deleted');
    await user.click(save);
    expect(await screen.findByText('Logs are now kept for 3 days.')).toBeInTheDocument();
    expect(JSON.parse(String(calls.find((c) => c.method === 'PUT')!.init!.body))).toEqual({ logs_days: 3 });
    expect(screen.getByText(/Set to 3 by ada/)).toBeInTheDocument();
  });

  it('is hidden from viewers', async () => {
    mockApi({ 'GET /api/v1/auth/session': session({ user: viewer }), 'GET /api/v1/hosts': emptyHosts });
    const { router } = renderAt('/settings/retention');
    expect(await screen.findByTestId('no-hosts')).toBeInTheDocument();
    expect(router.state.location.pathname).toBe('/hosts');
  });
});

describe('session helpers', () => {
  it('only follows same-app redirects', () => {
    expect(safeRedirect('/hosts/abc?range=1h')).toBe('/hosts/abc?range=1h');
    expect(safeRedirect('//evil.example')).toBe('/hosts');
    expect(safeRedirect('/\\evil.example')).toBe('/hosts');
    expect(safeRedirect('https://evil.example')).toBe('/hosts');
    expect(safeRedirect(undefined)).toBe('/hosts');
  });

  it('checks passwords like the server', () => {
    expect(passwordProblem('elevenchars', 'x')).toMatch(/12/);
    expect(passwordProblem('ada-the-admin', 'Ada-The-Admin')).toMatch(/user name/);
    expect(passwordProblem('correct horse battery', 'ada')).toBeNull();
  });
});
