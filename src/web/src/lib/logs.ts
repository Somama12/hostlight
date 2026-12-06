import type { LogLevel, LogRecord } from '../api/types';
import type { TimeRange } from './time';

/** Filters of the Logs page; they live in the URL so a search can be shared. */
export interface LogSearch {
  q?: string;
  range?: TimeRange;
  level?: Exclude<LogLevel, 'unknown'>;
  host?: string;
  service?: string;
  source?: string;
  live?: boolean;
}

export const LOG_LEVELS: Exclude<LogLevel, 'unknown'>[] = ['trace', 'debug', 'info', 'warn', 'error', 'fatal'];

/** Bar colors, most severe on top of the stack. */
export const LEVEL_ORDER: LogLevel[] = ['fatal', 'error', 'warn', 'info', 'debug', 'trace', 'unknown'];

export function isLogLevel(v: unknown): v is Exclude<LogLevel, 'unknown'> {
  return typeof v === 'string' && (LOG_LEVELS as string[]).includes(v);
}

/** Query string for the logs API (search, histogram and tail take the same filters). */
export function logParams(s: LogSearch, extra: Record<string, string> = {}): URLSearchParams {
  const p = new URLSearchParams();
  if (s.q?.trim()) p.set('q', s.q.trim());
  if (s.level) p.set('level', s.level);
  if (s.host) p.set('host_id', s.host);
  if (s.service) p.append('service', s.service);
  if (s.source) p.append('source', s.source);
  for (const [k, v] of Object.entries(extra)) p.set(k, v);
  return p;
}

/** "14:03:07.123" today, "Dec 5 14:03:07.123" on other days, in local time. */
export function formatLogTime(iso: string, now: Date = new Date()): string {
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return iso;
  const pad = (n: number, w = 2) => String(n).padStart(w, '0');
  const time = `${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}.${pad(d.getMilliseconds(), 3)}`;
  if (d.toDateString() === now.toDateString()) return time;
  return `${d.toLocaleString('en', { month: 'short' })} ${d.getDate()} ${time}`;
}

/** Newest first, without duplicates (tail and search can deliver the same record). */
export function mergeNewest(existing: LogRecord[], incoming: LogRecord[], max: number): LogRecord[] {
  const seen = new Set(existing.map((r) => r.id));
  const fresh = incoming.filter((r) => !seen.has(r.id)).reverse();
  return [...fresh, ...existing].slice(0, max);
}

/**
 * Reads the server-sent events of /api/v1/logs/tail with fetch, so the request
 * carries the session cookie and can be aborted. Calls onRecords for each
 * "logs" event (oldest first) and onDropped when the server skipped records
 * because this client fell behind.
 */
export async function streamTail(
  params: URLSearchParams,
  signal: AbortSignal,
  onRecords: (records: LogRecord[]) => void,
  onDropped: (count: number) => void,
): Promise<void> {
  const resp = await fetch(`/api/v1/logs/tail?${params}`, { credentials: 'same-origin', headers: { Accept: 'text/event-stream' }, signal });
  if (!resp.ok || !resp.body) {
    let detail = `Live tail failed (${resp.status})`;
    try {
      const p = (await resp.json()) as { detail?: string };
      if (p.detail) detail = p.detail;
    } catch {
      // not JSON
    }
    throw new Error(detail);
  }
  const reader = resp.body.pipeThrough(new TextDecoderStream()).getReader();
  let buffer = '';
  for (;;) {
    const { value, done } = await reader.read();
    if (done) return;
    buffer += value;
    let end: number;
    while ((end = buffer.indexOf('\n\n')) >= 0) {
      const chunk = buffer.slice(0, end);
      buffer = buffer.slice(end + 2);
      const event = parseEvent(chunk);
      if (event?.type === 'logs') onRecords((JSON.parse(event.data) as { records: LogRecord[] }).records);
      if (event?.type === 'dropped') onDropped((JSON.parse(event.data) as { count: number }).count);
    }
  }
}

export function parseEvent(chunk: string): { type: string; data: string } | null {
  let type = 'message';
  const data: string[] = [];
  for (const line of chunk.split('\n')) {
    if (line.startsWith(':')) continue;
    if (line.startsWith('event:')) type = line.slice(6).trim();
    else if (line.startsWith('data:')) data.push(line.slice(5).replace(/^ /, ''));
  }
  return data.length ? { type, data: data.join('\n') } : null;
}
