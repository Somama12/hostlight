import { useInfiniteQuery } from '@tanstack/react-query';
import { ScrollText } from 'lucide-react';
import { useState } from 'react';
import { api } from '../api/client';
import { retry } from '../api/hooks';
import type { AuditEvent } from '../api/types';
import { ErrorCallout, Skeleton } from '../components/States';
import { formatAgo, formatDateTime } from '../lib/format';

/** Areas the server filters on (the part of an action before the dot). */
const AREAS: { value: string; label: string }[] = [
  { value: '', label: 'All actions' },
  { value: 'auth', label: 'Sign-in and passwords' },
  { value: 'user', label: 'Users' },
  { value: 'ingest_key', label: 'API keys' },
  { value: 'enrollment_token', label: 'Enrollment tokens' },
  { value: 'agent', label: 'Agents' },
  { value: 'alert_rule', label: 'Alert rules' },
  { value: 'channel', label: 'Notification channels' },
  { value: 'silence', label: 'Silences' },
];

const ACTION_TEXT: Record<string, string> = {
  'auth.setup': 'Completed first-run setup',
  'auth.sign_in': 'Signed in',
  'auth.sign_in_failed': 'Failed to sign in',
  'auth.sign_in_locked': 'Sign-in refused (account locked)',
  'auth.sign_out': 'Signed out',
  'auth.password_changed': 'Changed their password',
  'user.role_changed': 'Changed role for',
  'user.created': 'Created user',
  'user.deleted': 'Deleted user',
  'user.password_reset': 'Reset password of',
  'ingest_key.created': 'Created API key',
  'ingest_key.revoked': 'Revoked API key',
  'enrollment_token.created': 'Created enrollment token',
  'agent.enrolled': 'Enrolled host',
  'agent.revoked': 'Revoked agent',
  'alert_rule.created': 'Created alert rule',
  'alert_rule.updated': 'Changed alert rule',
  'alert_rule.deleted': 'Deleted alert rule',
  'channel.created': 'Created channel',
  'channel.updated': 'Changed channel',
  'channel.deleted': 'Deleted channel',
  'channel.tested': 'Tested channel',
  'silence.created': 'Created silence',
  'silence.ended': 'Ended silence',
};

const FAILURES = new Set(['auth.sign_in_failed', 'auth.sign_in_locked']);

export function actionText(action: string) {
  return ACTION_TEXT[action] ?? action;
}

const ISO_TIME = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}/;

/** Timestamps in details read like the rest of the page, not as raw ISO 8601. */
export function detailValue(v: unknown): string {
  return typeof v === 'string' && ISO_TIME.test(v) ? formatDateTime(v) : String(v);
}

function Details({ e }: { e: AuditEvent }) {
  const parts = Object.entries(e.details ?? {}).map(([k, v]) => `${k.replace(/_/g, ' ')}: ${detailValue(v)}`);
  if (parts.length === 0) return null;
  return <span className="muted">{parts.join(' · ')}</span>;
}

/** Who did what, newest first (admins only). Kept for a year by default (Audit:RetentionDays). */
export function AuditPage() {
  const [area, setArea] = useState('');
  const q = useInfiniteQuery({
    queryKey: ['audit-events', area],
    queryFn: ({ pageParam, signal }) => api.auditEvents({ cursor: pageParam, action: area || undefined }, signal),
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry,
  });
  const events = q.data?.pages.flatMap((p) => p.events) ?? [];

  return (
    <>
      <div className="page-header">
        <div>
          <h1 className="page-title">Audit log</h1>
          <p className="page-subtitle">
            Sign-ins and every change to users, API keys, agents and alerting, with who made it and from which address. Secrets are never recorded.
          </p>
        </div>
        <label className="sr-only" htmlFor="audit-area">
          Show
        </label>
        <select id="audit-area" className="input" value={area} onChange={(e) => setArea(e.target.value)} aria-label="Show">
          {AREAS.map((a) => (
            <option key={a.value} value={a.value}>
              {a.label}
            </option>
          ))}
        </select>
      </div>
      {q.isPending && <Skeleton height={160} />}
      {q.isError && !q.data && <ErrorCallout error={q.error} onRetry={() => q.refetch()} title="Could not load the audit log" />}
      {q.data && events.length === 0 && (
        <div className="empty">
          <ScrollText size={28} aria-hidden />
          <h2>Nothing recorded yet</h2>
          <p>Actions appear here as soon as someone signs in or changes a setting.</p>
        </div>
      )}
      {events.length > 0 && (
        <>
          <div className="table-wrap">
            <table className="data" data-testid="audit-table">
              <thead>
                <tr>
                  <th>When</th>
                  <th>Who</th>
                  <th>Action</th>
                  <th className="hide-sm">Address</th>
                </tr>
              </thead>
              <tbody>
                {events.map((e) => (
                  <tr key={e.id}>
                    <td className="num" title={formatDateTime(e.at)}>
                      {formatAgo(e.at)}
                    </td>
                    <td className="mono">{e.actor}</td>
                    <td>
                      <div className="host-cell">
                        <span>
                          {FAILURES.has(e.action) ? <span className="badge badge-warn">{actionText(e.action)}</span> : actionText(e.action)}
                          {e.target_name && <strong> {e.target_name}</strong>}
                        </span>
                        <Details e={e} />
                      </div>
                    </td>
                    <td className="mono hide-sm">{e.ip_address ?? <span className="muted">—</span>}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
          {q.hasNextPage && (
            <div className="table-footer">
              <button className="button" onClick={() => q.fetchNextPage()} disabled={q.isFetchingNextPage}>
                {q.isFetchingNextPage ? 'Loading…' : 'Load older entries'}
              </button>
            </div>
          )}
        </>
      )}
    </>
  );
}
