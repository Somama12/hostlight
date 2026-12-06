import type { AlertRule, Severity, SignalInfo, SignalUnit } from '../api/types';

/** Mirrors Units.Format on the server: "95.2 %", "6 min 30 s", "2.35". */
export function formatAlertValue(unit: SignalUnit | null | undefined, v: number | null | undefined): string {
  if (v == null || !Number.isFinite(v)) return 'no data';
  switch (unit) {
    case 'percent':
      return `${trimNum(v, 1)} %`;
    case 'seconds':
      return formatSeconds(v);
    case 'ratio':
      return trimNum(v, 2);
    default:
      return Math.abs(v) >= 1e6 || (Math.abs(v) < 1e-3 && v !== 0) ? v.toPrecision(4) : trimNum(v, 3);
  }
}

function trimNum(v: number, digits: number): string {
  return String(Number(v.toFixed(digits)));
}

/** 42 s, 5 min, 6 min 30 s, 2 h 1 min. */
export function formatSeconds(seconds: number): string {
  const s = Math.round(seconds);
  if (s < 60) return `${s} s`;
  if (s < 3600) return s % 60 === 0 ? `${s / 60} min` : `${Math.floor(s / 60)} min ${s % 60} s`;
  const h = Math.floor(s / 3600);
  const m = Math.floor((s % 3600) / 60);
  return m === 0 ? `${h} h` : `${h} h ${m} min`;
}

const AGG_TEXT: Record<string, string> = { avg: 'average', max: 'maximum', min: 'minimum', last: 'latest value' };

/** One sentence: "CPU usage above 90 % (average over 5 min) for 10 min". */
export function describeCondition(
  rule: Pick<AlertRule, 'signal' | 'metric' | 'operator' | 'threshold' | 'aggregation' | 'window_seconds' | 'for_seconds' | 'filters'> & { query?: string | null },
  signal: SignalInfo | undefined): string {
  const what = rule.signal === 'metric' ? (rule.metric ?? 'Metric') : (signal?.label ?? rule.signal);
  const unit = signal?.unit ?? 'value';
  let text: string;
  if (rule.signal === 'host_offline') {
    text = `No data for more than ${formatSeconds(rule.threshold)}`;
  } else if (rule.signal === 'log_count') {
    const more = rule.operator === 'below' ? 'Fewer' : 'More';
    text = `${more} than ${formatAlertValue('value', rule.threshold)} log records matching "${rule.query ?? ''}" in ${formatSeconds(rule.window_seconds)}`;
  } else {
    text = `${what} ${rule.operator} ${formatAlertValue(unit, rule.threshold)}`;
    if (signal?.uses_window) {
      text += rule.aggregation === 'last' ? ' (latest value)' : ` (${AGG_TEXT[rule.aggregation] ?? rule.aggregation} over ${formatSeconds(rule.window_seconds)})`;
    }
  }
  if (rule.for_seconds > 0) text += ` for ${formatSeconds(rule.for_seconds)}`;
  const filters = Object.entries(rule.filters ?? {});
  if (filters.length) text += `, where ${filters.map(([k, v]) => `${k} = ${v}`).join(', ')}`;
  return text;
}

export const SEVERITIES: { value: Severity; label: string }[] = [
  { value: 'critical', label: 'Critical' },
  { value: 'warning', label: 'Warning' },
  { value: 'info', label: 'Info' },
];

/** Readable label pairs shown next to the host, without the host labels themselves. */
export function extraLabels(labels: Record<string, string>): string {
  return Object.entries(labels)
    .filter(([k]) => k !== 'host_id' && k !== 'host_name' && k !== 'host.name')
    .map(([k, v]) => (k === 'mountpoint' ? v : `${k}=${v}`))
    .join(' · ');
}

/** Durations offered for silences, in minutes. */
export const SILENCE_DURATIONS = [
  { minutes: 60, label: '1 hour' },
  { minutes: 240, label: '4 hours' },
  { minutes: 1440, label: '1 day' },
  { minutes: 10080, label: '1 week' },
];
