import { AlertTriangle, CircleX, RefreshCw } from 'lucide-react';
import type { ReactNode } from 'react';
import { ApiError } from '../api/client';

export function errorText(error: unknown): { title: string; detail?: string; traceId?: string } {
  if (error instanceof ApiError) {
    return { title: error.status === 0 ? error.message : error.message.split(':')[0]!, detail: error.detail, traceId: error.traceId };
  }
  return { title: 'Something went wrong', detail: error instanceof Error ? error.message : undefined };
}

/** Page-level error: what failed, and a retry. Never a stack trace (ui-design.md section 8). */
export function ErrorCallout({ error, onRetry, title }: { error: unknown; onRetry?: () => void; title?: string }) {
  const e = errorText(error);
  return (
    <div className="callout callout-error" role="alert">
      <CircleX size={16} aria-hidden />
      <div className="callout-body">
        <div className="callout-title">{title ?? e.title}</div>
        {e.detail && <div className="callout-detail">{e.detail}</div>}
        {e.traceId && <div className="callout-detail mono">Correlation ID: {e.traceId}</div>}
      </div>
      {onRetry && (
        <button className="button" onClick={onRetry}>
          <RefreshCw size={14} aria-hidden /> Retry
        </button>
      )}
    </div>
  );
}

export function WarningCallout({ children }: { children: ReactNode }) {
  return (
    <div className="callout callout-warn" role="status">
      <AlertTriangle size={16} aria-hidden />
      <div className="callout-body">{children}</div>
    </div>
  );
}

export function Skeleton({ height, width = '100%' }: { height: number; width?: number | string }) {
  return <div className="skeleton" style={{ height, width }} aria-hidden />;
}
