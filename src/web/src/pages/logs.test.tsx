import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, describe, expect, it, vi } from 'vitest';
import type { LogRecord } from '../api/types';
import { formatLogTime, logParams, mergeNewest, parseEvent } from '../lib/logs';
import { jsonResponse, renderAt } from '../test/render';

// uPlot draws on canvas, which jsdom lacks (the host page imports it).
vi.mock('../components/TimeSeriesChart', () => ({ TimeSeriesChart: () => null }));

afterEach(() => vi.restoreAllMocks());

const rec = (over: Partial<LogRecord> = {}): LogRecord => ({
  id: 'a1',
  time: '2026-12-06T06:00:00.123456789Z',
  observed_time: '2026-12-06T06:00:00.2Z',
  host_id: 'h1',
  host_name: 'web-1',
  service: 'nginx',
  source: '/var/log/nginx/error.log',
  level: 'error',
  severity_number: 17,
  severity_text: 'ERROR',
  body: 'upstream timed out',
  trace_id: null,
  span_id: null,
  attributes: { 'log.file.path': '/var/log/nginx/error.log', 'log.file.name': 'error.log' },
  ...over,
});

const signedIn = () => jsonResponse({ setup_required: false, user: { id: 'u1', user_name: 'ada', display_name: 'Ada', role: 'viewer' } });
const facets = () =>
  jsonResponse({
    from: '', to: '',
    hosts: [{ value: 'h1', label: 'web-1', count: 12 }],
    services: [{ value: 'nginx', label: 'nginx', count: 10 }],
    sources: [{ value: '/var/log/nginx/error.log', label: '/var/log/nginx/error.log', count: 10 }],
    levels: [{ value: 'error', label: 'error', count: 2 }],
  });
const histogram = (total: number) => () =>
  jsonResponse({ from: '', to: '', step_seconds: 60, timestamps: [1, 61], counts: { error: [1, 0], info: [0, total - 1] }, total });

function mockApi(routes: Record<string, (url: string) => Response>) {
  routes = { '/api/v1/auth/session': signedIn, '/api/v1/logs/facets': facets, ...routes };
  return vi.spyOn(globalThis, 'fetch').mockImplementation(async (input) => {
    const url = String(input);
    const key = Object.keys(routes).sort((a, b) => b.length - a.length).find((k) => url.startsWith(k));
    if (!key) return jsonResponse({ title: 'not mocked: ' + url }, 500);
    return routes[key]!(url);
  });
}

describe('logs helpers', () => {
  it('builds API parameters from the page filters', () => {
    expect(logParams({ q: ' boom ', level: 'warn', host: 'h1', service: 'a,b', source: '/x', range: '6h' }, { range: '6h' }).toString()).toBe(
      'q=boom&level=warn&host_id=h1&service=a%2Cb&source=%2Fx&range=6h',
    );
  });

  it('parses server-sent events and ignores comments', () => {
    expect(parseEvent('event: logs\ndata: {"records":[]}')).toEqual({ type: 'logs', data: '{"records":[]}' });
    expect(parseEvent(': keep-alive')).toBeNull();
  });

  it('merges tail records newest first without duplicates and bounded', () => {
    const merged = mergeNewest([rec({ id: '1' })], [rec({ id: '1' }), rec({ id: '2' }), rec({ id: '3' })], 2);
    expect(merged.map((r) => r.id)).toEqual(['3', '2']);
  });

  it('formats times with milliseconds, with a date for other days', () => {
    const t = '2026-12-06T06:00:00.123456789Z';
    expect(formatLogTime(t, new Date(t))).toMatch(/^\d{2}:\d{2}:\d{2}\.123$/);
    expect(formatLogTime(t, new Date('2026-12-09T12:00:00Z'))).toMatch(/^Dec \d+ \d{2}:\d{2}:\d{2}\.123$/);
  });
});

describe('Logs page', () => {
  it('searches with filters from the URL, shows volume and expands a line', async () => {
    const fetchMock = mockApi({
      '/api/v1/logs/histogram': histogram(12),
      '/api/v1/logs?': () => jsonResponse({ from: '', to: '', records: [rec(), rec({ id: 'b', level: 'info', body: 'GET / 200', severity_text: 'INFO' })], next_cursor: 'c1' }),
    });
    renderAt('/logs?q=timed&level=warn&range=6h');
    expect(await screen.findByText('upstream timed out')).toBeInTheDocument();
    expect(screen.getByTestId('log-count')).toHaveTextContent('12 lines in the last 6 hours');
    expect(screen.getByRole('img', { name: /Log volume: 12 lines/ })).toBeInTheDocument();
    expect(screen.getByLabelText('Search logs')).toHaveValue('timed');
    const searchCall = fetchMock.mock.calls.map((c) => String(c[0])).find((u) => u.startsWith('/api/v1/logs?'))!;
    expect(searchCall).toContain('q=timed');
    expect(searchCall).toContain('level=warn');
    expect(searchCall).toContain('range=6h');

    await userEvent.click(screen.getByText('upstream timed out'));
    const row = screen.getAllByTestId('log-row')[0]!;
    expect(within(row).getByText('log.file.name')).toBeInTheDocument();
    expect(within(row).getByRole('link', { name: 'Open host' })).toHaveAttribute('href', '/hosts/h1');
    expect(screen.getByRole('button', { name: 'Load older lines' })).toBeInTheDocument();
  });

  it('explains how to turn on log collection when there are no logs', async () => {
    mockApi({
      '/api/v1/logs/histogram': () => jsonResponse({ from: '', to: '', step_seconds: 60, timestamps: [], counts: {}, total: 0 }),
      '/api/v1/logs?': () => jsonResponse({ from: '', to: '', records: [], next_cursor: null }),
    });
    renderAt('/logs');
    expect(await screen.findByTestId('logs-empty')).toHaveTextContent('agent.yaml');
  });

  it('shows a retry when log storage is down', async () => {
    mockApi({
      '/api/v1/logs/histogram': () => jsonResponse({ title: 'Service unavailable', detail: 'Log storage (ClickHouse) is unavailable.' }, 503),
      '/api/v1/logs?': () => jsonResponse({ title: 'Service unavailable', detail: 'Log storage (ClickHouse) is unavailable.' }, 503),
    });
    renderAt('/logs');
    expect(await screen.findByText('Could not search logs', {}, { timeout: 5000 })).toBeInTheDocument();
    expect(screen.getByText(/ClickHouse/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Retry/ })).toBeInTheDocument();
  });

  it('live tail shows recent lines, then streamed ones on top, and can pause', async () => {
    const encoder = new TextEncoder();
    let push: (s: string) => void = () => {};
    const stream = new ReadableStream<Uint8Array>({
      start(c) {
        push = (s) => c.enqueue(encoder.encode(s));
      },
    });
    mockApi({
      '/api/v1/logs?': () => jsonResponse({ from: '', to: '', records: [rec({ id: 'old', body: 'older line' })], next_cursor: null }),
      '/api/v1/logs/tail': () => new Response(stream, { status: 200, headers: { 'Content-Type': 'text/event-stream' } }),
    });
    renderAt('/logs?live=true');
    expect(await screen.findByText('older line')).toBeInTheDocument();
    await waitFor(() => expect(screen.getByTestId('live-status')).toHaveTextContent('Live'));
    push(': connected\n\n');
    push(`event: logs\ndata: ${JSON.stringify({ records: [rec({ id: 'n1', body: 'fresh line' })] })}\n\n`);
    expect(await screen.findByText('fresh line')).toBeInTheDocument();
    const bodies = screen.getAllByTestId('log-row').map((r) => r.textContent);
    expect(bodies[0]).toContain('fresh line');

    fireEvent.click(screen.getByRole('button', { name: /Pause/ }));
    push(`event: logs\ndata: ${JSON.stringify({ records: [rec({ id: 'n2', body: 'held line' })] })}\n\n`);
    push(`event: dropped\ndata: {"count":3}\n\n`);
    await waitFor(() => expect(screen.getByTestId('live-status')).toHaveTextContent('3 lines skipped'));
    expect(screen.queryByText('held line')).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: /Resume/ }));
    expect(await screen.findByText('held line')).toBeInTheDocument();
  });

  it('is in the navigation for viewers', async () => {
    mockApi({ '/api/v1/hosts?': () => jsonResponse({ hosts: [], next_cursor: null, metrics_available: true, warnings: [] }) });
    renderAt('/hosts');
    expect(await screen.findByRole('link', { name: /Log search/ })).toHaveAttribute('href', '/logs');
  });
});
