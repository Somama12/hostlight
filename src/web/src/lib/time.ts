/** Time ranges offered in the UI. Values are passed to the API as `range`. */
export const TIME_RANGES = [
  { value: '15m', label: 'Last 15 minutes', short: '15m' },
  { value: '1h', label: 'Last 1 hour', short: '1h' },
  { value: '6h', label: 'Last 6 hours', short: '6h' },
  { value: '24h', label: 'Last 24 hours', short: '24h' },
  { value: '7d', label: 'Last 7 days', short: '7d' },
] as const;

export type TimeRange = (typeof TIME_RANGES)[number]['value'];
export const DEFAULT_RANGE: TimeRange = '1h';

/** Automatic refresh intervals (ADR-007: polling, default 30 s). */
export const REFRESH_INTERVALS = [
  { value: 'off', label: 'Off', ms: 0 },
  { value: '10s', label: '10s', ms: 10_000 },
  { value: '30s', label: '30s', ms: 30_000 },
  { value: '1m', label: '1m', ms: 60_000 },
  { value: '5m', label: '5m', ms: 300_000 },
] as const;

export type RefreshInterval = (typeof REFRESH_INTERVALS)[number]['value'];
export const DEFAULT_REFRESH: RefreshInterval = '30s';

export function isTimeRange(v: unknown): v is TimeRange {
  return TIME_RANGES.some((r) => r.value === v);
}

export function isRefreshInterval(v: unknown): v is RefreshInterval {
  return REFRESH_INTERVALS.some((r) => r.value === v);
}

export function refreshMs(v: RefreshInterval): number {
  return REFRESH_INTERVALS.find((r) => r.value === v)?.ms ?? 0;
}
