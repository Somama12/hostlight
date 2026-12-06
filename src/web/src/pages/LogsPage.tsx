import { keepPreviousData, useInfiniteQuery, useQuery, useQueryClient } from '@tanstack/react-query';
import { Link, useNavigate } from '@tanstack/react-router';
import { ChevronDown, ChevronRight, Pause, Play, Radio, RefreshCw, ScrollText, Search, X } from 'lucide-react';
import { useEffect, useMemo, useRef, useState, type FormEvent } from 'react';
import { api } from '../api/client';
import { retry } from '../api/hooks';
import type { FacetValue, LogHistogramResponse, LogLevel, LogRecord } from '../api/types';
import { ErrorCallout, Skeleton } from '../components/States';
import { formatNumber } from '../lib/format';
import { LEVEL_ORDER, LOG_LEVELS, formatLogTime, logParams, mergeNewest, streamTail, type LogSearch } from '../lib/logs';
import { TIME_RANGES, type TimeRange } from '../lib/time';
import { logsRoute } from '../router';

const PAGE_SIZE = 100;
/** Live tail keeps this many lines in the page. */
const LIVE_MAX = 1000;

export function LogsPage() {
  const search = logsRoute.useSearch();
  const navigate = useNavigate();
  const range = search.range ?? '1h';
  const set = (patch: Partial<LogSearch>) =>
    navigate({ to: '/logs', search: (prev: LogSearch) => clean({ ...prev, ...patch }), replace: true });

  return (
    <>
      <div className="page-header">
        <div>
          <h1 className="page-title">Logs</h1>
          <p className="page-subtitle">Search log lines from your hosts' files and journald, or follow them live.</p>
        </div>
      </div>
      <Toolbar key={search.q ?? ''} search={search} range={range} set={set} />
      {search.live ? <LiveTail search={search} set={set} /> : <SearchResults search={search} range={range} set={set} />}
    </>
  );
}

function clean(s: LogSearch): LogSearch {
  const out: LogSearch = {};
  for (const [k, v] of Object.entries(s) as [keyof LogSearch, unknown][]) {
    if (v !== undefined && v !== '' && v !== false) (out as Record<string, unknown>)[k] = v;
  }
  return out;
}

function Toolbar({ search, range, set }: { search: LogSearch; range: TimeRange; set: (p: Partial<LogSearch>) => void }) {
  const [text, setText] = useState(search.q ?? '');
  const facets = useQuery({
    queryKey: ['log-facets', range],
    queryFn: ({ signal }) => api.logFacets(range, signal),
    staleTime: 30_000,
    retry,
  });
  const submit = (e: FormEvent) => {
    e.preventDefault();
    set({ q: text });
  };
  return (
    <div className="logs-toolbar">
      <form className="logs-search" onSubmit={submit} role="search">
        <Search size={14} aria-hidden />
        <input
          className="input mono"
          aria-label="Search logs"
          placeholder='Search, e.g. timeout -healthcheck "connection refused" service:nginx @systemd.unit:ssh.service'
          value={text}
          onChange={(e) => setText(e.target.value)}
          spellCheck={false}
        />
        {text && (
          <button type="button" className="button icon-button ghost" aria-label="Clear search" title="Clear search" onClick={() => { setText(''); set({ q: undefined }); }}>
            <X size={14} aria-hidden />
          </button>
        )}
        <button type="submit" className="button button-primary">
          Search
        </button>
      </form>
      <div className="logs-filters">
        <FacetSelect label="Level" value={search.level ?? ''} onChange={(v) => set({ level: (v || undefined) as LogSearch['level'] })}
          options={LOG_LEVELS.map((l) => ({ value: l, label: `${l} and above` }))} anyLabel="Any level" />
        <FacetSelect label="Host" value={search.host ?? ''} onChange={(v) => set({ host: v || undefined })}
          options={facetOptions(facets.data?.hosts, search.host)} anyLabel="All hosts" />
        <FacetSelect label="Service" value={search.service ?? ''} onChange={(v) => set({ service: v || undefined })}
          options={facetOptions(facets.data?.services, search.service)} anyLabel="All services" />
        <FacetSelect label="Source" value={search.source ?? ''} onChange={(v) => set({ source: v || undefined })}
          options={facetOptions(facets.data?.sources, search.source)} anyLabel="All sources" />
        {!search.live && (
          <div className="segmented" role="group" aria-label="Time range">
            {TIME_RANGES.map((r) => (
              <button key={r.value} type="button" aria-pressed={range === r.value} title={r.label} onClick={() => set({ range: r.value })}>
                {r.short}
              </button>
            ))}
          </div>
        )}
        <button
          type="button"
          className={search.live ? 'button live-on' : 'button'}
          aria-pressed={!!search.live}
          onClick={() => set({ live: !search.live })}
          title={search.live ? 'Stop following new lines' : 'Follow new lines as they arrive'}
        >
          <Radio size={14} aria-hidden /> Live tail
        </button>
      </div>
    </div>
  );
}

function facetOptions(values: FacetValue[] | undefined, current: string | undefined) {
  const opts = (values ?? []).map((f) => ({ value: f.value, label: `${f.label || f.value} (${formatNumber(f.count, 0)})` }));
  if (current && !opts.some((o) => o.value === current)) opts.unshift({ value: current, label: current });
  return opts;
}

function FacetSelect(props: { label: string; value: string; onChange: (v: string) => void; options: { value: string; label: string }[]; anyLabel: string }) {
  return (
    <label className="control">
      <span className="sr-only">{props.label}</span>
      <select aria-label={props.label} value={props.value} onChange={(e) => props.onChange(e.target.value)}>
        <option value="">{props.anyLabel}</option>
        {props.options.map((o) => (
          <option key={o.value} value={o.value}>
            {o.label}
          </option>
        ))}
      </select>
    </label>
  );
}

function SearchResults({ search, range, set }: { search: LogSearch; range: string; set: (p: Partial<LogSearch>) => void }) {
  const queryClient = useQueryClient();
  const params = logParams(search, { range });
  const key = params.toString();
  const histogram = useQuery({
    queryKey: ['log-histogram', key],
    queryFn: ({ signal }) => api.logHistogram(params, signal),
    placeholderData: keepPreviousData,
    retry,
  });
  const logs = useInfiniteQuery({
    queryKey: ['logs', key],
    queryFn: ({ pageParam, signal }) => {
      const p = new URLSearchParams(params);
      p.set('limit', String(PAGE_SIZE));
      if (pageParam) p.set('cursor', pageParam);
      return api.logs(p, signal);
    },
    initialPageParam: null as string | null,
    getNextPageParam: (last) => last.next_cursor,
    retry,
  });
  const records = useMemo(() => logs.data?.pages.flatMap((p) => p.records) ?? [], [logs.data]);
  const refresh = () => {
    void queryClient.invalidateQueries({ queryKey: ['logs'] });
    void queryClient.invalidateQueries({ queryKey: ['log-histogram'] });
    void queryClient.invalidateQueries({ queryKey: ['log-facets'] });
  };

  return (
    <>
      <div className="logs-summary">
        <span data-testid="log-count">
          {histogram.data ? `${formatNumber(histogram.data.total, 0)} ${histogram.data.total === 1 ? 'line' : 'lines'}` : ' '}
          {histogram.data && <span className="muted"> in the {TIME_RANGES.find((r) => r.value === range)?.label.toLowerCase() ?? range}</span>}
        </span>
        <button type="button" className="button icon-button" aria-label="Refresh" title="Refresh" onClick={refresh}>
          <RefreshCw size={14} aria-hidden className={logs.isFetching || histogram.isFetching ? 'spin' : undefined} />
        </button>
      </div>
      {histogram.data && histogram.data.total > 0 && <VolumeChart data={histogram.data} />}
      {logs.isError && <ErrorCallout error={logs.error} onRetry={() => logs.refetch()} title="Could not search logs" />}
      {logs.isPending && <Skeleton height={240} />}
      {logs.data && records.length === 0 && <NoLogs filtered={!!(search.q || search.level || search.host || search.service || search.source)} />}
      {records.length > 0 && (
        <LogTable records={records} set={set}>
          {logs.hasNextPage && (
            <div className="table-footer">
              <button type="button" className="button" onClick={() => logs.fetchNextPage()} disabled={logs.isFetchingNextPage}>
                {logs.isFetchingNextPage ? 'Loading…' : 'Load older lines'}
              </button>
            </div>
          )}
        </LogTable>
      )}
    </>
  );
}

function NoLogs({ filtered }: { filtered: boolean }) {
  if (filtered) {
    return (
      <div className="empty">
        <Search size={28} aria-hidden />
        <h2>No matching lines</h2>
        <p>Nothing matches these filters in this time range. Try a longer range or fewer filters.</p>
      </div>
    );
  }
  return (
    <div className="empty" data-testid="logs-empty">
      <ScrollText size={28} aria-hidden />
      <h2>No logs yet</h2>
      <p>Turn on log collection in the agent on your hosts, then lines show up here within seconds.</p>
      <ol className="steps">
        <li>
          Add a <code>logs</code> section to <code>/etc/hostlight/agent.yaml</code>:
          <code className="code-block">{'logs:\n  files:\n    - paths: ["/var/log/nginx/*.log"]\n  journald:\n    enabled: true'}</code>
        </li>
        <li>
          Restart the agent: <code className="code-block">sudo systemctl restart hostlight-agent</code>
        </li>
      </ol>
    </div>
  );
}

const LEVEL_LABEL: Record<LogLevel, string> = {
  fatal: 'Fatal',
  error: 'Error',
  warn: 'Warn',
  info: 'Info',
  debug: 'Debug',
  trace: 'Trace',
  unknown: 'Other',
};

/** Stacked bars of lines per interval, by level. */
function VolumeChart({ data }: { data: LogHistogramResponse }) {
  const totals = data.timestamps.map((_, i) => LEVEL_ORDER.reduce((sum, l) => sum + (data.counts[l]?.[i] ?? 0), 0));
  const max = Math.max(1, ...totals);
  const present = LEVEL_ORDER.filter((l) => data.counts[l]?.some((n) => n > 0));
  return (
    <div className="log-volume" role="img" aria-label={`Log volume: ${data.total} lines`}>
      <div className="log-volume-bars">
        {data.timestamps.map((t, i) => {
          const at = new Date(t * 1000);
          const tip = `${at.toLocaleString()}: ${totals[i]} lines` + present.map((l) => (data.counts[l]?.[i] ? `\n${LEVEL_LABEL[l]}: ${data.counts[l]![i]}` : '')).join('');
          return (
            <div key={t} className="log-volume-bar" title={tip}>
              {present.map((l) => {
                const n = data.counts[l]?.[i] ?? 0;
                return n > 0 ? <div key={l} className={`seg level-bg-${l}`} style={{ height: `${(n / max) * 100}%` }} /> : null;
              })}
            </div>
          );
        })}
      </div>
      <div className="log-volume-legend">
        {present.map((l) => (
          <span key={l}>
            <i className={`swatch level-bg-${l}`} aria-hidden /> {LEVEL_LABEL[l]}
          </span>
        ))}
      </div>
    </div>
  );
}

function LogTable({ records, set, children, live }: { records: LogRecord[]; set: (p: Partial<LogSearch>) => void; children?: React.ReactNode; live?: boolean }) {
  const [open, setOpen] = useState<string | null>(null);
  return (
    <div className="table-wrap log-table" data-testid="log-table">
      <div className="log-rows" role="list" aria-live={live ? 'polite' : undefined}>
        {records.map((r) => (
          <LogRow key={r.id} r={r} open={open === r.id} toggle={() => setOpen(open === r.id ? null : r.id)} set={set} />
        ))}
      </div>
      {children}
    </div>
  );
}

function LogRow({ r, open, toggle, set }: { r: LogRecord; open: boolean; toggle: () => void; set: (p: Partial<LogSearch>) => void }) {
  return (
    <div className={open ? 'log-row open' : 'log-row'} role="listitem" data-testid="log-row">
      <button type="button" className="log-line" onClick={toggle} aria-expanded={open}>
        {open ? <ChevronDown size={12} aria-hidden /> : <ChevronRight size={12} aria-hidden />}
        <time className="log-time" dateTime={r.time} title={r.time}>
          {formatLogTime(r.time)}
        </time>
        <span className={`log-level level-${r.level}`}>{LEVEL_LABEL[r.level]}</span>
        <span className="log-host" title={r.host_name}>{r.host_name}</span>
        <span className="log-service" title={r.service}>{r.service}</span>
        <span className="log-body">{r.body}</span>
      </button>
      {open && (
        <div className="log-detail">
          <pre className="log-full">{r.body}</pre>
          <dl className="log-fields">
            <Field name="Time" value={r.time} />
            <Field name="Host" value={r.host_name} action={() => set({ host: r.host_id })} link={<Link to="/hosts/$hostId" params={{ hostId: r.host_id }}>Open host</Link>} />
            <Field name="Service" value={r.service} action={() => set({ service: r.service })} />
            <Field name="Source" value={r.source} action={() => set({ source: r.source })} />
            <Field name="Severity" value={r.severity_text ? `${r.severity_text} (${r.severity_number})` : String(r.severity_number)} />
            {r.trace_id && <Field name="Trace" value={r.trace_id} />}
            {Object.entries(r.attributes)
              .filter(([k]) => k !== 'log.file.path')
              .map(([k, v]) => (
                <Field key={k} name={k} value={v} action={() => set({ q: `@${k}:${/\s/.test(v) ? `"${v}"` : v}` })} />
              ))}
          </dl>
        </div>
      )}
    </div>
  );
}

function Field({ name, value, action, link }: { name: string; value: string; action?: () => void; link?: React.ReactNode }) {
  return (
    <>
      <dt>{name}</dt>
      <dd>
        <span className="mono">{value}</span>
        {action && (
          <button type="button" className="link-button" onClick={action} title={`Show only lines with ${name} ${value}`}>
            Filter
          </button>
        )}
        {link}
      </dd>
    </>
  );
}

type TailState = 'connecting' | 'live' | 'paused' | 'error';

/** Shows the latest lines, then follows new ones over server-sent events. A new
 * filter or a retry starts a fresh session. */
function LiveTail({ search, set }: { search: LogSearch; set: (p: Partial<LogSearch>) => void }) {
  const [attempt, setAttempt] = useState(0);
  const key = logParams(search).toString();
  return <LiveTailSession key={`${key}#${attempt}`} search={search} set={set} retry={() => setAttempt((a) => a + 1)} />;
}

function LiveTailSession({ search, set, retry: reconnect }: { search: LogSearch; set: (p: Partial<LogSearch>) => void; retry: () => void }) {
  const [records, setRecords] = useState<LogRecord[]>([]);
  const [state, setState] = useState<TailState>('connecting');
  const [error, setError] = useState<string | null>(null);
  const [dropped, setDropped] = useState(0);
  const paused = useRef(false);
  const held = useRef<LogRecord[]>([]);

  useEffect(() => {
    const ctrl = new AbortController();
    const params = logParams(search);
    (async () => {
      try {
        // Start with what is already there, so the page is never empty while waiting.
        const p = new URLSearchParams(params);
        p.set('range', '1h');
        p.set('limit', '100');
        const first = await api.logs(p, ctrl.signal);
        setRecords(first.records);
        setState(paused.current ? 'paused' : 'live');
        await streamTail(
          params,
          ctrl.signal,
          (recs) => {
            if (paused.current) held.current = [...held.current, ...recs];
            else setRecords((prev) => mergeNewest(prev, recs, LIVE_MAX));
          },
          (n) => setDropped((d) => d + n),
        );
        if (!ctrl.signal.aborted) throw new Error('The live tail connection closed.');
      } catch (e) {
        if (ctrl.signal.aborted) return;
        setState('error');
        setError(e instanceof Error ? e.message : String(e));
      }
    })();
    return () => ctrl.abort();
    // eslint-disable-next-line react-hooks/exhaustive-deps -- the parent remounts this session when the filters change
  }, []);

  const togglePause = () => {
    paused.current = !paused.current;
    if (!paused.current) {
      const h = held.current;
      held.current = [];
      setRecords((prev) => mergeNewest(prev, h, LIVE_MAX));
      setState('live');
    } else {
      setState('paused');
    }
  };

  return (
    <>
      <div className="logs-summary">
        <span className={`live-status live-${state}`} data-testid="live-status" role="status">
          <i aria-hidden />
          {state === 'connecting' && 'Connecting…'}
          {state === 'live' && 'Live: new lines appear at the top'}
          {state === 'paused' && 'Paused: new lines are held until you resume'}
          {state === 'error' && 'Disconnected'}
          {dropped > 0 && <span className="muted"> · {dropped} lines skipped because this page fell behind</span>}
        </span>
        {state !== 'error' && (
          <button type="button" className="button" onClick={togglePause}>
            {state === 'paused' ? <Play size={14} aria-hidden /> : <Pause size={14} aria-hidden />} {state === 'paused' ? 'Resume' : 'Pause'}
          </button>
        )}
      </div>
      {state === 'error' && <ErrorCallout error={new Error(error ?? 'Live tail failed')} title="Live tail stopped" onRetry={reconnect} />}
      {records.length === 0 && state !== 'error' && (
        <div className="empty">
          <Radio size={28} aria-hidden />
          <h2>Waiting for new lines</h2>
          <p>Matching lines from the last hour and every new one will show up here.</p>
        </div>
      )}
      {records.length > 0 && <LogTable records={records} set={set} live />}
    </>
  );
}
