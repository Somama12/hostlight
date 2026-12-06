import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { BellOff } from 'lucide-react';
import { useState, type FormEvent } from 'react';
import { useAlertRules, useSilences } from '../api/alertHooks';
import { api } from '../api/client';
import { useHosts } from '../api/hooks';
import { ErrorCallout, Skeleton } from '../components/States';
import { SILENCE_DURATIONS } from '../lib/alerts';
import { formatAgo, formatDateTime } from '../lib/format';
import { isAdmin, sessionQuery } from '../lib/session';
import { Field } from './AuthPages';

export function SilencesPage() {
  const q = useSilences();
  const admin = isAdmin(useQuery(sessionQuery).data?.user);
  const [adding, setAdding] = useState(false);
  return (
    <>
      <div className="page-header">
        <div>
          <h1 className="page-title">Silences</h1>
          <p className="page-subtitle">
            Pause notifications for a rule, a host or everything, e.g. during maintenance. Alerts are still checked and recorded.
          </p>
        </div>
        {admin && !adding && (
          <button type="button" className="button button-primary" onClick={() => setAdding(true)}>
            <BellOff size={14} aria-hidden /> New silence
          </button>
        )}
      </div>
      {adding && <SilenceForm onDone={() => setAdding(false)} />}
      {q.isError && <ErrorCallout error={q.error} onRetry={() => q.refetch()} title="Could not load silences" />}
      {q.isPending && <Skeleton height={120} />}
      {q.data && q.data.silences.length === 0 && !adding && (
        <div className="empty">
          <BellOff size={28} aria-hidden />
          <h2>No silences</h2>
          <p>Nothing is paused. Silences from the last 7 days are listed here.</p>
        </div>
      )}
      {q.data && q.data.silences.length > 0 && (
        <div className="table-wrap">
          <table className="data" data-testid="silences-table">
            <thead>
              <tr>
                <th>Silences</th>
                <th>Reason</th>
                <th>Until</th>
                {admin && (
                  <th className="right">
                    <span className="sr-only">Actions</span>
                  </th>
                )}
              </tr>
            </thead>
            <tbody>
              {q.data.silences.map((s) => (
                <tr key={s.id} className={s.active ? undefined : 'row-muted'}>
                  <td>
                    <div className="host-cell">
                      <span>{s.rule_name ?? 'Every rule'}</span>
                      <span>{s.host_name ? `on ${s.host_name}` : 'on every host'}</span>
                    </div>
                  </td>
                  <td>
                    <div className="host-cell">
                      <span>{s.comment}</span>
                      <span>by {s.created_by}</span>
                    </div>
                  </td>
                  <td className="num" title={formatDateTime(s.ends_at)}>
                    {s.active ? (
                      <>
                        <span className="badge badge-warn">Active</span> {formatDateTime(s.ends_at)}
                      </>
                    ) : (
                      <span className="muted">Ended {formatAgo(s.ends_at)}</span>
                    )}
                  </td>
                  {admin && <td className="right">{s.active && <EndSilence id={s.id} />}</td>}
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </>
  );
}

function EndSilence({ id }: { id: string }) {
  const queryClient = useQueryClient();
  const m = useMutation({ mutationFn: () => api.endSilence(id), onSuccess: () => queryClient.invalidateQueries({ queryKey: ['alerts'] }) });
  return (
    <button type="button" className="button" onClick={() => m.mutate()} disabled={m.isPending}>
      End now
    </button>
  );
}

function SilenceForm({ onDone }: { onDone: () => void }) {
  const queryClient = useQueryClient();
  const rules = useAlertRules().data?.rules ?? [];
  const hosts = useHosts(0).data?.pages.flatMap((p) => p.hosts) ?? [];
  const [ruleId, setRuleId] = useState('');
  const [hostId, setHostId] = useState('');
  const [minutes, setMinutes] = useState(60);
  const [comment, setComment] = useState('');
  const m = useMutation({
    mutationFn: () => api.createSilence({ rule_id: ruleId || null, host_id: hostId || null, duration_minutes: minutes, comment }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: ['alerts'] });
      onDone();
    },
  });
  const submit = (e: FormEvent) => {
    e.preventDefault();
    m.mutate();
  };
  return (
    <section className="panel form-panel" aria-label="New silence">
      <div className="panel-header">
        <h2 className="panel-title">New silence</h2>
      </div>
      <div className="panel-body">
        {m.isError && <ErrorCallout error={m.error} title="Could not create the silence" />}
        <form className="form form-grid" onSubmit={submit} noValidate>
          <Field label="Rule">
            {(p) => (
              <select {...p} className="input" value={ruleId} onChange={(e) => setRuleId(e.target.value)}>
                <option value="">Every rule</option>
                {rules.map((r) => (
                  <option key={r.id} value={r.id}>
                    {r.name}
                  </option>
                ))}
              </select>
            )}
          </Field>
          <Field label="Host">
            {(p) => (
              <select {...p} className="input" value={hostId} onChange={(e) => setHostId(e.target.value)}>
                <option value="">Every host</option>
                {hosts.map((h) => (
                  <option key={h.id} value={h.id}>
                    {h.host_name}
                  </option>
                ))}
              </select>
            )}
          </Field>
          <Field label="Duration">
            {(p) => (
              <select {...p} className="input" value={minutes} onChange={(e) => setMinutes(Number(e.target.value))}>
                {SILENCE_DURATIONS.map((d) => (
                  <option key={d.minutes} value={d.minutes}>
                    {d.label}
                  </option>
                ))}
              </select>
            )}
          </Field>
          <Field label="Reason">
            {(p) => <input {...p} className="input" required autoFocus maxLength={512} placeholder="e.g. kernel upgrade" value={comment} onChange={(e) => setComment(e.target.value)} />}
          </Field>
          <div className="form-actions">
            <button type="submit" className="button button-primary" disabled={m.isPending}>
              <BellOff size={14} aria-hidden /> {m.isPending ? 'Saving…' : 'Silence'}
            </button>
            <button type="button" className="button" onClick={onDone}>
              Cancel
            </button>
          </div>
        </form>
      </div>
    </section>
  );
}
