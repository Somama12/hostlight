import type { ReactNode } from 'react';

interface Props {
  label: string;
  value: string | null;
  hint?: ReactNode;
  /** 0..1, draws a meter; warn at 80 %, error at 90 %. */
  fraction?: number | null;
  loading?: boolean;
  testId?: string;
}

export function StatTile({ label, value, hint, fraction, loading, testId }: Props) {
  const level = fraction == null ? '' : fraction >= 0.9 ? 'error' : fraction >= 0.8 ? 'warn' : '';
  return (
    <div className="stat" data-testid={testId}>
      <div className="stat-label">{label}</div>
      {loading ? (
        <div className="skeleton" style={{ height: 28, marginTop: 6, width: '60%' }} aria-hidden />
      ) : (
        <div className={`stat-value${value == null ? ' no-data' : ''}`}>{value ?? 'No data'}</div>
      )}
      {hint && <div className="stat-hint">{hint}</div>}
      {fraction != null && (
        <div className={`meter ${level}`} role="meter" aria-valuemin={0} aria-valuemax={100} aria-valuenow={Math.round(fraction * 100)} aria-label={label}>
          <span style={{ width: `${Math.min(100, Math.max(0, fraction * 100))}%` }} />
        </div>
      )}
    </div>
  );
}
