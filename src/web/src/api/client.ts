import type { HostDetailResponse, HostListResponse, ProblemDetails, TimeseriesResponse } from './types';

/** A failed API call, carrying the server's problem details when there are any. */
export class ApiError extends Error {
  readonly status: number;
  readonly detail: string | undefined;
  readonly traceId: string | undefined;

  constructor(status: number, title: string, detail?: string, traceId?: string) {
    super(detail ? `${title}: ${detail}` : title);
    this.name = 'ApiError';
    this.status = status;
    this.detail = detail;
    this.traceId = traceId;
  }

  /** 503 and network failures are worth retrying; 4xx are not. */
  get retryable(): boolean {
    return this.status === 0 || this.status >= 500;
  }
}

async function getJson<T>(path: string, signal?: AbortSignal): Promise<T> {
  let resp: Response;
  try {
    resp = await fetch(path, { headers: { Accept: 'application/json' }, signal });
  } catch (e) {
    if (e instanceof DOMException && e.name === 'AbortError') throw e;
    throw new ApiError(0, 'Cannot reach the Hostlight server', 'Check that the server is running and reachable.');
  }
  if (!resp.ok) {
    let problem: ProblemDetails = {};
    try {
      problem = (await resp.json()) as ProblemDetails;
    } catch {
      // Not JSON (e.g. a proxy error page); fall back to the status text.
    }
    throw new ApiError(resp.status, problem.title ?? `Request failed (${resp.status})`, problem.detail, problem.trace_id);
  }
  return (await resp.json()) as T;
}

export const api = {
  hosts(cursor?: string | null, limit = 100, signal?: AbortSignal) {
    const q = new URLSearchParams({ limit: String(limit) });
    if (cursor) q.set('cursor', cursor);
    return getJson<HostListResponse>(`/api/v1/hosts?${q}`, signal);
  },
  host(id: string, signal?: AbortSignal) {
    return getJson<HostDetailResponse>(`/api/v1/hosts/${encodeURIComponent(id)}`, signal);
  },
  timeseries(id: string, query: TimeseriesQuery, signal?: AbortSignal) {
    const q = new URLSearchParams({ range: query.range });
    for (const m of query.metrics) q.append('metric', m);
    if (query.groupBy?.length) q.set('group_by', query.groupBy.join(','));
    if (query.agg) q.set('agg', query.agg);
    return getJson<TimeseriesResponse>(`/api/v1/hosts/${encodeURIComponent(id)}/timeseries?${q}`, signal);
  },
};

export interface TimeseriesQuery {
  metrics: string[];
  range: string;
  groupBy?: string[];
  agg?: 'avg' | 'min' | 'max' | 'last';
}
