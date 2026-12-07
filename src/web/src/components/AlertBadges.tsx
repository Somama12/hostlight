import { BellOff, CircleAlert, CircleCheck, CircleDashed, CircleHelp, Flame, Info, TriangleAlert } from 'lucide-react';
import type { AlertState, Severity } from '../api/types';

const SEVERITY: Record<Severity, { label: string; cls: string; Icon: typeof Flame }> = {
  critical: { label: 'Critical', cls: 'badge-error', Icon: CircleAlert },
  warning: { label: 'Warning', cls: 'badge-warn', Icon: TriangleAlert },
  info: { label: 'Info', cls: 'badge-muted', Icon: Info },
};

/** Icon plus text, never color alone (ui-design.md section 2.2). */
export function SeverityBadge({ severity }: { severity: Severity }) {
  const s = SEVERITY[severity] ?? SEVERITY.info;
  return (
    <span className={`badge ${s.cls}`}>
      <s.Icon size={12} aria-hidden />
      {s.label}
    </span>
  );
}

const STATE: Record<AlertState | 'ok', { label: string; cls: string; Icon: typeof Flame; hint: string }> = {
  firing: { label: 'Firing', cls: 'badge-error', Icon: Flame, hint: 'The condition holds and has held for the rule\'s "for" duration' },
  pending: { label: 'Pending', cls: 'badge-warn', Icon: CircleDashed, hint: 'The condition holds; waiting for the "for" duration before firing' },
  no_data: { label: 'No data', cls: 'badge-muted', Icon: CircleHelp, hint: 'Was firing, but no data arrived in the window' },
  ok: { label: 'OK', cls: 'badge-ok', Icon: CircleCheck, hint: 'The condition does not hold' },
};

export function AlertStateBadge({ state }: { state: string }) {
  const s = STATE[state as AlertState] ?? STATE.ok;
  return (
    <span className={`badge ${s.cls}`} title={s.hint}>
      <s.Icon size={12} aria-hidden />
      {s.label}
    </span>
  );
}

export function SilencedBadge() {
  return (
    <span className="badge badge-muted" title="A silence matches: no notifications are sent">
      <BellOff size={12} aria-hidden />
      Silenced
    </span>
  );
}
