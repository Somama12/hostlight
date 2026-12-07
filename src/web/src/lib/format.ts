// Number formatting for values, axes and tooltips. Bytes use IEC units (ui-design.md section 7).

const IEC = ['B', 'KiB', 'MiB', 'GiB', 'TiB', 'PiB'];
const NO_DATA = '—';

function trim(n: number, digits: number): string {
  return n.toLocaleString('en-US', { maximumFractionDigits: digits, minimumFractionDigits: 0 });
}

export function formatBytes(v: number | null | undefined, digits = 1): string {
  if (v == null || !Number.isFinite(v)) return NO_DATA;
  const sign = v < 0 ? '-' : '';
  let n = Math.abs(v);
  let i = 0;
  while (n >= 1024 && i < IEC.length - 1) {
    n /= 1024;
    i++;
  }
  return `${sign}${trim(n, i === 0 ? 0 : digits)} ${IEC[i]}`;
}

export function formatPercent(fraction: number | null | undefined, digits = 1): string {
  if (fraction == null || !Number.isFinite(fraction)) return NO_DATA;
  const p = fraction * 100;
  return `${trim(p, p !== 0 && Math.abs(p) < 1 ? 2 : digits)}%`;
}

export function formatNumber(v: number | null | undefined, digits = 2): string {
  if (v == null || !Number.isFinite(v)) return NO_DATA;
  const a = Math.abs(v);
  if (a >= 1e9) return `${trim(v / 1e9, 1)}G`;
  if (a >= 1e6) return `${trim(v / 1e6, 1)}M`;
  if (a >= 1e4) return `${trim(v / 1e3, 1)}k`;
  return trim(v, digits);
}

/** Compact duration: 3d 4h, 5h 12m, 42m, 18s. */
export function formatDuration(seconds: number | null | undefined): string {
  if (seconds == null || !Number.isFinite(seconds) || seconds < 0) return NO_DATA;
  const s = Math.floor(seconds);
  const d = Math.floor(s / 86400);
  const h = Math.floor((s % 86400) / 3600);
  const m = Math.floor((s % 3600) / 60);
  if (d > 0) return `${d}d ${h}h`;
  if (h > 0) return `${h}h ${m}m`;
  if (m > 0) return `${m}m`;
  return `${s}s`;
}

/** "12s ago", "5m ago", "3h ago", "2d ago", or "never". */
export function formatAgo(iso: string | null | undefined, now: number = Date.now()): string {
  if (!iso) return 'never';
  const t = Date.parse(iso);
  if (Number.isNaN(t)) return NO_DATA;
  const s = Math.max(0, Math.round((now - t) / 1000));
  if (s < 60) return `${s}s ago`;
  if (s < 3600) return `${Math.floor(s / 60)}m ago`;
  if (s < 86400) return `${Math.floor(s / 3600)}h ago`;
  return `${Math.floor(s / 86400)}d ago`;
}

export function formatDateTime(iso: string | null | undefined): string {
  if (!iso) return NO_DATA;
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return NO_DATA;
  return d.toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'medium' });
}

/**
 * Formats a value in an OpenTelemetry unit ("1", "By", "By/s", "s", "{packet}/s", ...).
 * Used for chart axes and tooltips.
 */
export function formatUnit(v: number | null | undefined, unit: string): string {
  if (v == null || !Number.isFinite(v)) return NO_DATA;
  switch (unit) {
    case '1':
      return formatPercent(v);
    case 'By':
      return formatBytes(v);
    case 'By/s':
      return `${formatBytes(v)}/s`;
    case 's':
      return formatDuration(v);
    default: {
      const rate = unit.endsWith('/s');
      const base = rate ? unit.slice(0, -2) : unit;
      const label = base.startsWith('{') && base.endsWith('}') ? base.slice(1, -1) : base;
      const n = formatNumber(v);
      if (rate) return `${n} ${label}/s`;
      return label && label !== 'thread' && label !== 'cpu' && label !== 'process' ? `${n} ${label}` : n;
    }
  }
}

/** Short axis labels: the unit name lives in the panel header, so counts show numbers only. */
export function formatAxis(v: number, unit: string): string {
  if (unit === '1' || unit === 'By' || unit === 'By/s' || unit === 's') return formatUnit(v, unit);
  return formatNumber(v);
}
