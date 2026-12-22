import type {
  ActiveAlertsResponse,
  AlertHistoryResponse,
  AlertRule,
  AlertRuleInput,
  Channel,
  ChannelInput,
  ChannelListResponse,
  Delivery,
  HostDetailResponse,
  HostListResponse,
  LogFacetsResponse,
  LogHistogramResponse,
  LogSearchResponse,
  ProblemDetails,
  Role,
  SessionResponse,
  Silence,
  SignalInfo,
  TimeseriesResponse,
  User,
  UserListResponse,
  IngestKeyListResponse,
  AuditEventsResponse,
  RetentionSettings,
  CreatedIngestKey,
  CreatedEnrollmentToken,
  VersionInfo,
} from './types';

/**
 * Sent on every request that changes state. Browsers cannot add a custom header to a
 * cross-site request without a CORS preflight, which the server never grants (ADR-016).
 */
export const CLIENT_HEADER = 'X-Hostlight-Client';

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

/** Called when the server answers 401 to an API call: the session ended. */
let onUnauthorized: (() => void) | undefined;
export function setUnauthorizedHandler(handler: (() => void) | undefined) {
  onUnauthorized = handler;
}

async function request<T>(path: string, init: { method?: string; body?: unknown; signal?: AbortSignal } = {}): Promise<T> {
  const method = init.method ?? 'GET';
  const headers: Record<string, string> = { Accept: 'application/json' };
  if (method !== 'GET') headers[CLIENT_HEADER] = 'web';
  if (init.body !== undefined) headers['Content-Type'] = 'application/json';
  let resp: Response;
  try {
    resp = await fetch(path, {
      method,
      headers,
      body: init.body === undefined ? undefined : JSON.stringify(init.body),
      credentials: 'same-origin',
      signal: init.signal,
    });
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
    // Sign-in endpoints answer 401 for a wrong password; that is not a lost session.
    if (resp.status === 401 && !path.startsWith('/api/v1/auth/')) onUnauthorized?.();
    throw new ApiError(resp.status, problem.title ?? `Request failed (${resp.status})`, problem.detail, problem.trace_id);
  }
  if (resp.status === 204) return undefined as T;
  return (await resp.json()) as T;
}

function getJson<T>(path: string, signal?: AbortSignal): Promise<T> {
  return request<T>(path, { signal });
}

export const api = {
  session(signal?: AbortSignal) {
    return getJson<SessionResponse>('/api/v1/auth/session', signal);
  },
  setup(body: { setup_code: string; user_name: string; display_name?: string; password: string }) {
    return request<SessionResponse>('/api/v1/auth/setup', { method: 'POST', body });
  },
  login(body: { user_name: string; password: string }) {
    return request<SessionResponse>('/api/v1/auth/login', { method: 'POST', body });
  },
  /** Demo instances only: sign in as the shared read-only viewer. */
  demoSignIn() {
    return request<SessionResponse>('/api/v1/auth/demo', { method: 'POST' });
  },
  logout() {
    return request<void>('/api/v1/auth/logout', { method: 'POST' });
  },
  changePassword(body: { current_password: string; new_password: string }) {
    return request<void>('/api/v1/auth/password', { method: 'POST', body });
  },
  users(signal?: AbortSignal) {
    return getJson<UserListResponse>('/api/v1/users', signal);
  },
  createUser(body: { user_name: string; display_name?: string; password: string; role: Role }) {
    return request<User>('/api/v1/users', { method: 'POST', body });
  },
  changeRole(id: string, role: Role) {
    return request<void>(`/api/v1/users/${encodeURIComponent(id)}/role`, { method: 'PUT', body: { role } });
  },
  deleteUser(id: string) {
    return request<void>(`/api/v1/users/${encodeURIComponent(id)}`, { method: 'DELETE' });
  },
  retention(signal?: AbortSignal) {
    return getJson<RetentionSettings>('/api/v1/settings/retention', signal);
  },
  setRetention(body: { logs_days: number }) {
    return request<RetentionSettings>('/api/v1/settings/retention', { method: 'PUT', body });
  },
  auditEvents(params: { cursor?: string | null; action?: string; limit?: number }, signal?: AbortSignal) {
    const q = new URLSearchParams({ limit: String(params.limit ?? 100) });
    if (params.cursor) q.set('cursor', params.cursor);
    if (params.action) q.set('action', params.action);
    return getJson<AuditEventsResponse>(`/api/v1/audit-events?${q}`, signal);
  },
  version(signal?: AbortSignal) {
    return getJson<VersionInfo>('/api/v1/version', signal);
  },
  createEnrollmentToken(body: { ttl_hours: number; max_uses: number; description?: string }) {
    return request<CreatedEnrollmentToken>('/api/v1/enrollment-tokens', { method: 'POST', body });
  },
  ingestKeys(signal?: AbortSignal) {
    return getJson<IngestKeyListResponse>('/api/v1/ingest-keys', signal);
  },
  createIngestKey(name: string) {
    return request<CreatedIngestKey>('/api/v1/ingest-keys', { method: 'POST', body: { name } });
  },
  revokeIngestKey(id: string) {
    return request<void>(`/api/v1/ingest-keys/${encodeURIComponent(id)}`, { method: 'DELETE' });
  },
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
  signals(signal?: AbortSignal) {
    return getJson<{ signals: SignalInfo[] }>('/api/v1/alerts/signals', signal);
  },
  activeAlerts(hostId?: string, signal?: AbortSignal) {
    const q = hostId ? `?host_id=${encodeURIComponent(hostId)}` : '';
    return getJson<ActiveAlertsResponse>(`/api/v1/alerts/active${q}`, signal);
  },
  alertHistory(params: { cursor?: string | null; ruleId?: string; hostId?: string; limit?: number }, signal?: AbortSignal) {
    const q = new URLSearchParams({ limit: String(params.limit ?? 50) });
    if (params.cursor) q.set('cursor', params.cursor);
    if (params.ruleId) q.set('rule_id', params.ruleId);
    if (params.hostId) q.set('host_id', params.hostId);
    return getJson<AlertHistoryResponse>(`/api/v1/alerts/history?${q}`, signal);
  },
  alertRules(signal?: AbortSignal) {
    return getJson<{ rules: AlertRule[] }>('/api/v1/alerts/rules', signal);
  },
  alertRule(id: string, signal?: AbortSignal) {
    return getJson<AlertRule>(`/api/v1/alerts/rules/${encodeURIComponent(id)}`, signal);
  },
  createAlertRule(body: AlertRuleInput) {
    return request<AlertRule>('/api/v1/alerts/rules', { method: 'POST', body });
  },
  updateAlertRule(id: string, body: AlertRuleInput) {
    return request<AlertRule>(`/api/v1/alerts/rules/${encodeURIComponent(id)}`, { method: 'PUT', body });
  },
  deleteAlertRule(id: string) {
    return request<void>(`/api/v1/alerts/rules/${encodeURIComponent(id)}`, { method: 'DELETE' });
  },
  channels(signal?: AbortSignal) {
    return getJson<ChannelListResponse>('/api/v1/alerts/channels', signal);
  },
  createChannel(body: ChannelInput) {
    return request<Channel>('/api/v1/alerts/channels', { method: 'POST', body });
  },
  updateChannel(id: string, body: ChannelInput) {
    return request<Channel>(`/api/v1/alerts/channels/${encodeURIComponent(id)}`, { method: 'PUT', body });
  },
  deleteChannel(id: string) {
    return request<void>(`/api/v1/alerts/channels/${encodeURIComponent(id)}`, { method: 'DELETE' });
  },
  testChannel(id: string) {
    return request<{ ok: boolean; error: string | null }>(`/api/v1/alerts/channels/${encodeURIComponent(id)}/test`, { method: 'POST' });
  },
  deliveries(status?: string, signal?: AbortSignal) {
    return getJson<{ deliveries: Delivery[] }>(`/api/v1/alerts/deliveries${status ? `?status=${status}` : ''}`, signal);
  },
  silences(signal?: AbortSignal) {
    return getJson<{ silences: Silence[] }>('/api/v1/alerts/silences', signal);
  },
  createSilence(body: { rule_id?: string | null; host_id?: string | null; duration_minutes: number; comment: string }) {
    return request<Silence>('/api/v1/alerts/silences', { method: 'POST', body });
  },
  logs(params: URLSearchParams, signal?: AbortSignal) {
    return getJson<LogSearchResponse>(`/api/v1/logs?${params}`, signal);
  },
  logHistogram(params: URLSearchParams, signal?: AbortSignal) {
    return getJson<LogHistogramResponse>(`/api/v1/logs/histogram?${params}`, signal);
  },
  logFacets(range: string, signal?: AbortSignal) {
    return getJson<LogFacetsResponse>(`/api/v1/logs/facets?range=${encodeURIComponent(range)}`, signal);
  },
  endSilence(id: string) {
    return request<void>(`/api/v1/alerts/silences/${encodeURIComponent(id)}`, { method: 'DELETE' });
  },
};

export interface TimeseriesQuery {
  metrics: string[];
  range: string;
  groupBy?: string[];
  agg?: 'avg' | 'min' | 'max' | 'last';
}
