import { CircleAlert, CircleCheck, CircleDashed, CircleMinus, CircleX } from 'lucide-react';
import type { HostStatus } from '../api/types';

const STATUS: Record<HostStatus, { label: string; cls: string; Icon: typeof CircleCheck; hint: string }> = {
  online: { label: 'Online', cls: 'badge-ok', Icon: CircleCheck, hint: 'Metrics received in the last 2 minutes' },
  stale: { label: 'Stale', cls: 'badge-warn', Icon: CircleAlert, hint: 'No metrics for 2 to 5 minutes' },
  offline: { label: 'Offline', cls: 'badge-error', Icon: CircleX, hint: 'No metrics or heartbeat for more than 5 minutes' },
  pending: { label: 'Pending', cls: 'badge-muted', Icon: CircleDashed, hint: 'Enrolled, but nothing received yet' },
  revoked: { label: 'Revoked', cls: 'badge-muted', Icon: CircleMinus, hint: 'Agent key revoked' },
};

/** Status is always icon + text, never color alone (ui-design.md section 2.2). */
export function StatusBadge({ status }: { status: HostStatus }) {
  const s = STATUS[status] ?? STATUS.offline;
  return (
    <span className={`badge ${s.cls}`} title={s.hint}>
      <s.Icon size={12} aria-hidden />
      {s.label}
    </span>
  );
}

export function statusLabel(status: HostStatus): string {
  return STATUS[status]?.label ?? status;
}
