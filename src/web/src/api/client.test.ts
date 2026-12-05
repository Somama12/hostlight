import { afterEach, describe, expect, it, vi } from 'vitest';
import { ApiError, api } from './client';

afterEach(() => vi.restoreAllMocks());

describe('api client', () => {
  it('builds the timeseries query string', async () => {
    const fetchMock = vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response('{}', { status: 200 }));
    await api.timeseries('abc', { metrics: ['a.b', 'c.d'], range: '6h', groupBy: ['x', 'y'], agg: 'max' });
    expect(fetchMock.mock.calls[0]![0]).toBe('/api/v1/hosts/abc/timeseries?range=6h&metric=a.b&metric=c.d&group_by=x%2Cy&agg=max');
  });

  it('turns problem details into an ApiError with the correlation id', async () => {
    vi.spyOn(globalThis, 'fetch').mockResolvedValue(
      new Response(JSON.stringify({ title: 'Service unavailable', detail: 'ClickHouse is down', status: 503, trace_id: 't-1' }), {
        status: 503,
      }),
    );
    const err = await api.hosts().catch((e: unknown) => e);
    expect(err).toBeInstanceOf(ApiError);
    expect(err).toMatchObject({ status: 503, detail: 'ClickHouse is down', traceId: 't-1', retryable: true });
  });

  it('reports network failures as retryable status 0', async () => {
    vi.spyOn(globalThis, 'fetch').mockRejectedValue(new TypeError('Failed to fetch'));
    const err = (await api.host('x').catch((e: unknown) => e)) as ApiError;
    expect(err.status).toBe(0);
    expect(err.retryable).toBe(true);
  });

  it('does not retry client errors', () => {
    expect(new ApiError(400, 'Invalid query').retryable).toBe(false);
  });
});
