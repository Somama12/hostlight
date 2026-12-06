import { useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Link, useNavigate } from '@tanstack/react-router';
import { BellOff, BellRing, CircleCheck } from 'lucide-react';
import { useState, type FormEvent } from 'react';
import { useActiveAlerts } from '../api/alertHooks';
import { api } from '../api/client';
import { retry } from '../api/hooks';
import type { ActiveAlert } from '../api/types';
import { AlertStateBadge, SeverityBadge, SilencedBadge } from '../components/AlertBadges';
import { ErrorCallout, Skeleton } from '../components/States';
import { extraLabels, formatAlertValue, SILENCE_DURATIONS } from '../lib/alerts';
import { formatAgo, formatDateTime } from '../lib/format';
import { isAdmin, sessionQuery } from '../lib/session';
import { alertsRoute } from '../router';

export function AlertsPage() {
  const { tab = 'active' } = alertsRoute.useSearch();
  const navigate = useNavigate();
  return (
    <>
      <div className="page-header">
        <div>
          <h1 className="page-title">Alerts</h1>
          <p className="page-subtitle">What is wrong right now, and what changed recently. Checked every 30 seconds.</p>
        </div>
        <div className="segmented" role="group" aria-label="View">
          {(['active', 'history'] as const).map((t) => (
            <button key={t} type="button" aria-pressed={tab === t} onClick={() => navigate({ to: '/alerts', search: { tab: t }, replace: true })}>
              {t === 'active' ? 'Active' : 'History'}
            </button>
          ))}
        </div>
      </div>
      {tab === 'active' ? <ActiveAlerts /> : <AlertHistory />}
    </>
  );
}

function ActiveAlerts() {
  const q = useActiveAlerts();
  const admin = isAdmin(useQuery(sessionQuery).data?.user);
  if (q.isPending) return <Skeleton height={160} />;
  if (q.isError && !q.data) return <ErrorCallout error={q.error} onRetry={() => q.refetch()} title="Could not load alerts" />;
  const { alerts, firing, pending, no_data } = q.data!;
  return (
    <>
      {q.isError && <ErrorCallout error={q.error} title="Refresh failed; showing the last loaded data" />}
      {alerts.length === 0 ? (
        <div className="empty" data-testid="no-alerts">
          <CircleCheck size={28} aria-hidden />
          <h2>All clear</h2>
          <p>
            No alert is firing. <Link to="/alerts/rules">See the rules</Link> that are being checked.
          </p>
        </div>
      ) : (
        <>
          <div className="toolbar">
            <div className="summary-pills" aria-label="Alerts by state">
              {firing > 0 && (
                <span className="num">
                  <AlertStateBadge state="firing" /> {firing}
                </span>
              )}
              {pending > 0 && (
                <span className="num">
                  <AlertStateBadge state="pending" /> {pending}
                </span>
              )}
              {no_data > 0 && (
                <span className="num">
                  <AlertStateBadge state="no_data" /> {no_data}
                </span>
              )}
            </div>
          </div>
          <div className="table-wrap">
            <table className="data" data-testid="active-alerts">
              <thead>
                <tr>
                  <th>State</th>
                  <th>Severity</th>
                  <th>Alert</th>
                  <th className="right">Value</th>
                  <th className="right hide-sm">Since</th>
                  {admin && (
                    <th className="right">
                      <span className="sr-only">Actions</span>
                    </th>
                  )}
                </tr>
              </thead>
              <tbody>
                {alerts.map((a) => (
                  <AlertRow key={a.id} alert={a} admin={admin} />
                ))}
              </tbody>
            </table>
          </div>
        </>
      )}
    </>
  );
}

function AlertRow({ alert: a, admin }: { alert: ActiveAlert; admin: boolean }) {
  const [silencing, setSilencing] = useState(false);
  const extra = extraLabels(a.labels);
  return (
    <>
      <tr data-testid="alert-row">
        <td>
          <span className="badge-stack">
            <AlertStateBadge state={a.state} />
            {a.silenced && <SilencedBadge />}
          </span>
        </td>
        <td>
          <SeverityBadge severity={a.severity} />
        </td>
        <td>
          <div className="host-cell">
            <Link to="/alerts/rules/$ruleId" params={{ ruleId: a.rule_id }}>
              {a.rule_name}
            </Link>
            <span>
              {a.host_id ? (
                <Link to="/hosts/$hostId" params={{ hostId: a.host_id }}>
                  {a.host_name ?? 'host'}
                </Link>
              ) : (
                'No host'
              )}
              {extra && ` · ${extra}`}
            </span>
          </div>
        </td>
        <td className="right num">
          {formatAlertValue(a.unit, a.value)}
          <div className="muted cell-sub">
            {a.operator} {formatAlertValue(a.unit, a.threshold)}
          </div>
        </td>
        <td className="right num hide-sm" title={formatDateTime(a.fired_at ?? a.active_since)}>
          {formatAgo(a.fired_at ?? a.active_since)}
        </td>
        {admin && (
          <td className="right">
            {!silencing && (
              <button type="button" className="button" onClick={() => setSilencing(true)} title="Stop notifications for this rule on this host">
                <BellOff size={14} aria-hidden /> Silence
              </button>
            )}
          </td>
        )}
      </tr>
      {silencing && (
        <tr className="inline-form-row">
          <td colSpan={6}>
            <QuickSilence alert={a} onDone={() => setSilencing(false)} />
          </td>
        </tr>
      )}
    </>
  );
}

function QuickSilence({ alert, onDone }: { alert: ActiveAlert; onDone: () => void }) {
  const queryClient = useQueryClient();
  const [minutes, setMinutes] = useState(60);
  const [comment, setComment] = useState('');
  const m = useMutation({
    mutationFn: () => api.createSilence({ rule_id: alert.rule_id, host_id: alert.host_id, duration_minutes: minutes, comment: comment.trim() }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: ['alerts'] });
      onDone();
    },
  });
  const submit = (e: FormEvent) => {
    e.preventDefault();
    if (comment.trim()) m.mutate();
  };
  return (
    <form className="inline-form" onSubmit={submit} aria-label="Silence alert">
      <span className="muted">
        Silence <strong>{alert.rule_name}</strong>
        {alert.host_name ? ` on ${alert.host_name}` : ''} for
      </span>
      <select className="input" aria-label="Duration" value={minutes} onChange={(e) => setMinutes(Number(e.target.value))}>
        {SILENCE_DURATIONS.map((d) => (
          <option key={d.minutes} value={d.minutes}>
            {d.label}
          </option>
        ))}
      </select>
      <input className="input grow" aria-label="Reason" placeholder="Reason, e.g. investigating" required autoFocus value={comment}
        onChange={(e) => setComment(e.target.value)} maxLength={512} />
      <button type="submit" className="button button-primary" disabled={m.isPending || !comment.trim()}>
        <BellOff size={14} aria-hidden /> Silence
      </button>
      <button type="button" className="button" onClick={onDone}>
        Cancel
      </button>
      {m.isError && (
        <span className="field-error" role="alert">
          {m.error instanceof Error ? m.error.message : 'Could not silence'}
        </span>
      )}
    </form>
  );
}

const STATE_TEXT: Record<string, string> = { ok: 'OK', pending: 'Pending', firing: 'Firing', no_data: 'No data' };

function AlertHistory() {
  const q = useInfiniteQuery({
    queryKey: ['alerts', 'history'],
    queryFn: ({ pageParam, signal }) => api.alertHistory({ cursor: pageParam }, signal),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    refetchInterval: 30_000,
    retry,
  });
  if (q.isPending) return <Skeleton height={160} />;
  if (q.isError && !q.data) return <ErrorCallout error={q.error} onRetry={() => q.refetch()} title="Could not load alert history" />;
  const events = q.data!.pages.flatMap((p) => p.events);
  if (events.length === 0) {
    return (
      <div className="empty">
        <BellRing size={28} aria-hidden />
        <h2>No alert history yet</h2>
        <p>State changes of every alert appear here and are kept for 30 days.</p>
      </div>
    );
  }
  return (
    <>
      <div className="table-wrap">
        <table className="data" data-testid="alert-history">
          <thead>
            <tr>
              <th>When</th>
              <th>Change</th>
              <th>Alert</th>
              <th className="right">Value</th>
            </tr>
          </thead>
          <tbody>
            {events.map((e) => {
              const extra = extraLabels(e.labels);
              return (
                <tr key={e.id}>
                  <td className="num" title={formatDateTime(e.at)}>
                    {formatAgo(e.at)}
                  </td>
                  <td>
                    <span className="badge-stack">
                      <span className="muted">{STATE_TEXT[e.from_state] ?? e.from_state} →</span>
                      <AlertStateBadge state={e.to_state} />
                      {e.silenced && <SilencedBadge />}
                    </span>
                  </td>
                  <td>
                    <div className="host-cell">
                      <span>
                        <SeverityBadge severity={e.severity} /> {e.rule_name}
                      </span>
                      <span>
                        {e.host_name ?? ''}
                        {extra && ` · ${extra}`}
                      </span>
                    </div>
                  </td>
                  <td className="right num">{e.value == null ? <span className="muted">—</span> : formatAlertValue(e.unit, e.value)}</td>
                </tr>
              );
            })}
          </tbody>
        </table>
      </div>
      {q.hasNextPage && (
        <div className="table-footer">
          <button className="button" onClick={() => q.fetchNextPage()} disabled={q.isFetchingNextPage}>
            {q.isFetchingNextPage ? 'Loading…' : 'Load older changes'}
          </button>
        </div>
      )}
    </>
  );
}
