import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { CircleCheck, Save } from 'lucide-react';
import { useState, type FormEvent } from 'react';
import { api } from '../api/client';
import { retry } from '../api/hooks';
import type { RetentionSettings } from '../api/types';
import { ErrorCallout, Skeleton } from '../components/States';
import { formatAgo, formatBytes, formatNumber } from '../lib/format';
import { Field } from './AuthPages';

const TABLE_TEXT: Record<string, string> = {
  logs: 'Log records',
  metric_samples: 'Metric samples',
  metric_series: 'Metric series',
};

/** How long data is kept, and how much disk it uses now (admins only). */
export function RetentionPage() {
  const q = useQuery({ queryKey: ['retention'], queryFn: ({ signal }) => api.retention(signal), retry });
  return (
    <>
      <div className="page-header">
        <div>
          <h1 className="page-title">Data retention</h1>
          <p className="page-subtitle">How long Hostlight keeps data. Older data is deleted automatically, a whole day at a time.</p>
        </div>
      </div>
      {q.isError && <ErrorCallout error={q.error} onRetry={() => q.refetch()} title="Could not load retention settings" />}
      {q.isPending && <Skeleton height={200} />}
      {q.data && (
        <>
          <LogRetentionForm current={q.data} />
          <section className="panel" aria-label="Other data">
            <div className="panel-header">
              <h2 className="panel-title">Other data</h2>
            </div>
            <div className="panel-body">
              <dl className="kv" data-testid="fixed-retention">
                <dt>Metrics</dt>
                <dd>{q.data.metrics_days} days (fixed in this version)</dd>
                <dt>Alert history</dt>
                <dd>{q.data.alert_history_days} days</dd>
                <dt>Audit log</dt>
                <dd>{q.data.audit_days > 0 ? `${q.data.audit_days} days` : 'Kept forever'}</dd>
              </dl>
              <p className="muted">Alert history and audit log retention are server settings (Alerting:HistoryRetentionDays, HOSTLIGHT_AUDIT_RETENTION_DAYS).</p>
            </div>
          </section>
          <div className="table-wrap">
            <table className="data" data-testid="storage-table">
              <caption className="sr-only">Storage used now</caption>
              <thead>
                <tr>
                  <th>Stored now</th>
                  <th className="right">Rows</th>
                  <th className="right">On disk</th>
                </tr>
              </thead>
              <tbody>
                {q.data.storage.map((t) => (
                  <tr key={t.table}>
                    <td>{TABLE_TEXT[t.table] ?? t.table}</td>
                    <td className="right num">{formatNumber(t.rows, 0)}</td>
                    <td className="right num">{formatBytes(t.bytes_on_disk)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        </>
      )}
    </>
  );
}

function LogRetentionForm({ current }: { current: RetentionSettings }) {
  const queryClient = useQueryClient();
  const [days, setDays] = useState(String(current.logs_days));
  const m = useMutation({
    mutationFn: (value: number) => api.setRetention({ logs_days: value }),
    onSuccess: (data) => queryClient.setQueryData(['retention'], data),
  });
  const parsed = Number(days);
  const problem = !Number.isInteger(parsed) || parsed < 1 || parsed > 365 ? 'Enter a whole number of days from 1 to 365.' : null;
  const shorter = !problem && parsed < current.logs_days;
  const submit = (e: FormEvent) => {
    e.preventDefault();
    if (problem) return;
    m.mutate(parsed);
  };
  return (
    <section className="panel form-panel" aria-label="Log retention">
      <div className="panel-header">
        <h2 className="panel-title">Logs</h2>
      </div>
      <div className="panel-body">
        {m.isError && <ErrorCallout error={m.error} title="Could not change log retention" />}
        {m.isSuccess && (
          <div className="callout callout-ok" role="status">
            <CircleCheck size={16} aria-hidden />
            <div className="callout-body">Logs are now kept for {m.data.logs_days} days.</div>
          </div>
        )}
        <form className="form" onSubmit={submit} noValidate>
          <Field
            label="Keep logs for (days)"
            hint={
              current.logs_days_source === 'ui' && current.logs_days_updated_at
                ? `Set to ${current.logs_days} by ${current.logs_days_updated_by ?? 'an administrator'} ${formatAgo(current.logs_days_updated_at)}.`
                : `${current.logs_days} days from the server configuration (Logs:RetentionDays). Saving here overrides it.`
            }
            error={days === '' ? null : problem}
          >
            {(p) => <input {...p} className="input" type="number" min={1} max={365} step={1} inputMode="numeric" value={days} onChange={(e) => setDays(e.target.value)} />}
          </Field>
          {shorter && (
            <p className="field-error" role="alert">
              Logs older than {parsed} days will be deleted within a few minutes. This cannot be undone.
            </p>
          )}
          <div className="form-actions">
            <button type="submit" className="button button-primary" disabled={m.isPending || !!problem || parsed === current.logs_days}>
              <Save size={14} aria-hidden /> {m.isPending ? 'Saving…' : 'Save'}
            </button>
          </div>
        </form>
      </div>
    </section>
  );
}
