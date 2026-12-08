import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Link, useNavigate } from '@tanstack/react-router';
import { Plus, Save, Trash2 } from 'lucide-react';
import { useState, type FormEvent } from 'react';
import { useAlertRules, useChannels, useSignals } from '../api/alertHooks';
import { api } from '../api/client';
import { retry, useHosts } from '../api/hooks';
import type { Aggregation, AlertRule, AlertRuleInput, Operator, Severity, SignalInfo } from '../api/types';
import { AlertStateBadge, SeverityBadge } from '../components/AlertBadges';
import { ErrorCallout, Skeleton, WarningCallout } from '../components/States';
import { describeCondition, formatAlertValue, SEVERITIES } from '../lib/alerts';
import { formatAgo } from '../lib/format';
import { isAdmin, sessionQuery } from '../lib/session';
import { ruleRoute } from '../router';
import { Field } from './AuthPages';

export function AlertRulesPage() {
  const q = useAlertRules();
  const signals = useSignals().data?.signals ?? [];
  const admin = isAdmin(useQuery(sessionQuery).data?.user);
  return (
    <>
      <div className="page-header">
        <div>
          <h1 className="page-title">Alert rules</h1>
          <p className="page-subtitle">Conditions checked on every host every 30 seconds. A rule fires once per host (or per disk) and resolves by itself.</p>
        </div>
        {admin && (
          <Link to="/alerts/rules/$ruleId" params={{ ruleId: 'new' }} className="button button-primary">
            <Plus size={14} aria-hidden /> New rule
          </Link>
        )}
      </div>
      {q.isError && <ErrorCallout error={q.error} onRetry={() => q.refetch()} title="Could not load rules" />}
      {q.isPending && <Skeleton height={200} />}
      {q.data && (
        <div className="table-wrap">
          <table className="data" data-testid="rules-table">
            <thead>
              <tr>
                <th>Rule</th>
                <th>Severity</th>
                <th className="hide-sm">Condition</th>
                <th>Now</th>
                <th className="right hide-sm">Checked</th>
              </tr>
            </thead>
            <tbody>
              {q.data.rules.map((r) => (
                <tr key={r.id} className={r.enabled ? undefined : 'row-muted'}>
                  <td>
                    <div className="host-cell">
                      <Link to="/alerts/rules/$ruleId" params={{ ruleId: r.id }}>
                        {r.name}
                      </Link>
                      <span>{r.host_ids.length ? `${r.host_ids.length} ${r.host_ids.length === 1 ? 'host' : 'hosts'}` : 'All hosts'}</span>
                    </div>
                  </td>
                  <td>
                    <SeverityBadge severity={r.severity} />
                  </td>
                  <td className="hide-sm">{describeCondition(r, signals.find((s) => s.id === r.signal))}</td>
                  <td>
                    <RuleNow rule={r} />
                  </td>
                  <td className="right num hide-sm">{r.enabled ? (r.last_evaluated_at ? formatAgo(r.last_evaluated_at) : 'Not yet') : '—'}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </>
  );
}

function RuleNow({ rule: r }: { rule: AlertRule }) {
  if (!r.enabled) return <span className="badge badge-muted">Off</span>;
  if (r.last_error)
    return (
      <span className="badge badge-warn" title={r.last_error}>
        Check failed
      </span>
    );
  if (!r.last_evaluated_at)
    return (
      <span className="badge badge-muted" title="This rule has not been checked yet; checks run every 30 seconds.">
        Not checked yet
      </span>
    );
  if (!r.firing && !r.pending && !r.no_data) return <AlertStateBadge state="ok" />;
  return (
    <span className="badge-stack">
      {r.firing > 0 && (
        <span className="num">
          <AlertStateBadge state="firing" /> {r.firing}
        </span>
      )}
      {r.pending > 0 && (
        <span className="num">
          <AlertStateBadge state="pending" /> {r.pending}
        </span>
      )}
      {r.no_data > 0 && (
        <span className="num">
          <AlertStateBadge state="no_data" /> {r.no_data}
        </span>
      )}
    </span>
  );
}

/** New rule (no id) or an existing one. Viewers see it read-only. */
export function AlertRuleEditPage() {
  const { ruleId } = ruleRoute.useParams();
  const isNew = ruleId === 'new';
  const q = useQuery({ queryKey: ['alerts', 'rule', ruleId], queryFn: ({ signal }) => api.alertRule(ruleId, signal), enabled: !isNew, retry });
  const signals = useSignals();
  if (!isNew && q.isError) return <ErrorCallout error={q.error} onRetry={() => q.refetch()} title="Could not load the rule" />;
  if ((!isNew && q.isPending) || signals.isPending) return <Skeleton height={320} />;
  if (signals.isError) return <ErrorCallout error={signals.error} onRetry={() => signals.refetch()} />;
  return <RuleForm key={ruleId} rule={isNew ? null : q.data!} signals={signals.data.signals} />;
}

const WINDOWS = [60, 120, 300, 600, 900, 1800, 3600];
const FORS = [0, 60, 120, 300, 600, 900, 1800, 3600];
const minutesLabel = (s: number) => (s === 0 ? 'At once' : s < 3600 ? `${s / 60} min` : `${s / 3600} h`);
const REPEATS = [0, 1800, 3600, 4 * 3600, 12 * 3600, 86400];
const repeatLabel = (s: number) => (s === 0 ? 'Once' : s < 3600 ? `Every ${s / 60} min` : s < 86400 ? `Every ${s / 3600} h` : 'Every day');

function RuleForm({ rule, signals }: { rule: AlertRule | null; signals: SignalInfo[] }) {
  const admin = isAdmin(useQuery(sessionQuery).data?.user);
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  const hosts = useHosts(0).data?.pages.flatMap((p) => p.hosts) ?? [];
  const channels = useChannels().data?.channels ?? [];
  const [name, setName] = useState(rule?.name ?? '');
  const [description, setDescription] = useState(rule?.description ?? '');
  const [signalId, setSignalId] = useState(rule?.signal ?? 'cpu_utilization');
  const signal = signals.find((s) => s.id === signalId);
  const [metric, setMetric] = useState(rule?.metric ?? '');
  const [query, setQuery] = useState(rule?.query ?? '');
  const [operator, setOperator] = useState<Operator>(rule?.operator ?? 'above');
  const [threshold, setThreshold] = useState(String(rule?.threshold ?? signal?.default_threshold ?? 90));
  const [aggregation, setAggregation] = useState<Aggregation>(rule?.aggregation ?? 'avg');
  const [windowSeconds, setWindow] = useState(rule?.window_seconds || 300);
  const [forSeconds, setFor] = useState(rule?.for_seconds ?? 300);
  const [severity, setSeverity] = useState<Severity>(rule?.severity ?? 'warning');
  const [enabled, setEnabled] = useState(rule?.enabled ?? true);
  const [allHosts, setAllHosts] = useState(!rule?.host_ids.length);
  const [hostIds, setHostIds] = useState<string[]>(rule?.host_ids ?? []);
  const [channelIds, setChannelIds] = useState<string[]>(rule?.channel_ids ?? []);
  const [repeatSeconds, setRepeat] = useState(rule?.repeat_interval_seconds ?? 0);
  const [filterText, setFilterText] = useState(
    Object.entries(rule?.filters ?? {})
      .map(([k, v]) => `${k}=${v}`)
      .join('\n'),
  );
  const [confirmDelete, setConfirmDelete] = useState(false);
  const readOnly = !admin;

  const parseFilters = (): Record<string, string> => {
    const f: Record<string, string> = {};
    for (const line of filterText.split('\n')) {
      const i = line.indexOf('=');
      if (i > 0) f[line.slice(0, i).trim()] = line.slice(i + 1).trim();
    }
    return f;
  };

  const body = (): AlertRuleInput => ({
    name,
    description: description || null,
    enabled,
    severity,
    signal: signalId,
    metric: signalId === 'metric' ? metric : null,
    query: signalId === 'log_count' ? query : null,
    filters: signal?.filter_keys.length ? parseFilters() : {},
    aggregation,
    window_seconds: windowSeconds,
    operator,
    threshold: Number(threshold),
    for_seconds: forSeconds,
    host_ids: allHosts ? [] : hostIds,
    channel_ids: channelIds,
    repeat_interval_seconds: repeatSeconds || null,
  });

  const save = useMutation({
    mutationFn: () => (rule ? api.updateAlertRule(rule.id, body()) : api.createAlertRule(body())),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: ['alerts'] });
      await navigate({ to: '/alerts/rules' });
    },
  });
  const remove = useMutation({
    mutationFn: () => api.deleteAlertRule(rule!.id),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: ['alerts'] });
      await navigate({ to: '/alerts/rules' });
    },
  });

  const isPercent = signal?.unit === 'percent';
  const thresholdError = isPercent && (Number(threshold) < 0 || Number(threshold) > 100)
    ? 'Percent thresholds are between 0 and 100.'
    : null;

  const submit = (e: FormEvent) => {
    e.preventDefault();
    if (!thresholdError) save.mutate();
  };
  const pickSignal = (id: string) => {
    setSignalId(id);
    const s = signals.find((x) => x.id === id);
    if (s && !rule) {
      setThreshold(String(s.default_threshold));
      setOperator(s.default_operator);
      if (id === 'host_offline') setFor(0);
      if (id === 'disk_utilization') setAggregation('last');
    }
  };
  const unitSuffix = isPercent ? '%' : signal?.unit === 'seconds' ? 'seconds' : '';
  const preview = describeCondition(
    {
      signal: signalId,
      metric,
      query,
      operator,
      threshold: Number(threshold),
      aggregation,
      window_seconds: windowSeconds,
      for_seconds: forSeconds,
      filters: parseFilters(),
    },
    signal,
  );

  return (
    <>
      <div className="page-header">
        <div>
          <h1 className="page-title">{rule ? rule.name : 'New alert rule'}</h1>
          <p className="page-subtitle">
            <Link to="/alerts/rules">All rules</Link>
            {rule?.last_evaluated_at && ` · checked ${formatAgo(rule.last_evaluated_at)}`}
          </p>
        </div>
        {rule && admin && (
          <div className="confirm-row">
            {!confirmDelete ? (
              <button type="button" className="button" onClick={() => setConfirmDelete(true)}>
                <Trash2 size={14} aria-hidden /> Delete
              </button>
            ) : (
              <>
                <button type="button" className="button button-danger" onClick={() => remove.mutate()} disabled={remove.isPending}>
                  Delete {rule.name}
                </button>
                <button type="button" className="button" onClick={() => setConfirmDelete(false)}>
                  Cancel
                </button>
              </>
            )}
          </div>
        )}
      </div>
      {readOnly && <WarningCallout>Only administrators can change alert rules.</WarningCallout>}
      {rule?.last_error && <WarningCallout>The last check failed: {rule.last_error}</WarningCallout>}
      {remove.isError && <ErrorCallout error={remove.error} title="Could not delete the rule" />}
      <section className="panel form-panel" aria-label="Rule">
        <div className="panel-body">
          {save.isError && <ErrorCallout error={save.error} title="Could not save the rule" />}
          <form className="form" onSubmit={submit} noValidate>
            <fieldset className="form-grid" disabled={readOnly}>
              <Field label="Name">
                {(p) => <input {...p} className="input" required maxLength={128} value={name} onChange={(e) => setName(e.target.value)} />}
              </Field>
              <Field label="Severity">
                {(p) => (
                  <select {...p} className="input" value={severity} onChange={(e) => setSeverity(e.target.value as Severity)}>
                    {SEVERITIES.map((s) => (
                      <option key={s.value} value={s.value}>
                        {s.label}
                      </option>
                    ))}
                  </select>
                )}
              </Field>
              <Field label="Watch" hint={signal?.description}>
                {(p) => (
                  <select {...p} className="input" value={signalId} onChange={(e) => pickSignal(e.target.value)}>
                    {signals.map((s) => (
                      <option key={s.id} value={s.id}>
                        {s.label}
                      </option>
                    ))}
                  </select>
                )}
              </Field>
              {signalId === 'metric' ? (
                <Field label="Metric name" hint="A gauge metric, e.g. system.process.count">
                  {(p) => <input {...p} className="input mono" value={metric} onChange={(e) => setMetric(e.target.value)} />}
                </Field>
              ) : signalId === 'log_count' ? (
                <Field label="Log search" hint={'Same syntax as the Logs page, e.g. level:error service:api -"health check"'}>
                  {(p) => <input {...p} className="input mono" maxLength={1024} value={query} onChange={(e) => setQuery(e.target.value)} />}
                </Field>
              ) : (
                <div />
              )}
              {signal?.uses_window && (
                <>
                  {signalId !== 'log_count' && (
                    <Field label="Aggregation" hint="How the samples in the window become one value">
                      {(p) => (
                        <select {...p} className="input" value={aggregation} onChange={(e) => setAggregation(e.target.value as Aggregation)}>
                          <option value="avg">Average</option>
                          <option value="max">Maximum</option>
                          <option value="min">Minimum</option>
                          <option value="last">Latest value</option>
                        </select>
                      )}
                    </Field>
                  )}
                  <Field label="Window">
                    {(p) => (
                      <select {...p} className="input" value={windowSeconds} onChange={(e) => setWindow(Number(e.target.value))}>
                        {WINDOWS.map((w) => (
                          <option key={w} value={w}>
                            Last {minutesLabel(w)}
                          </option>
                        ))}
                      </select>
                    )}
                  </Field>
                </>
              )}
              <Field label="Condition">
                {(p) => (
                  <select {...p} className="input" value={operator} onChange={(e) => setOperator(e.target.value as Operator)} disabled={signalId === 'host_offline'}>
                    <option value="above">Above</option>
                    <option value="below">Below</option>
                  </select>
                )}
              </Field>
              <Field label={`Threshold${unitSuffix ? ` (${unitSuffix})` : ''}`} error={thresholdError}>
                {(p) => <input {...p} className="input num" type="number" step="any" required value={threshold} onChange={(e) => setThreshold(e.target.value)} />}
              </Field>
              <Field label="For" hint="How long the condition must hold before the alert fires">
                {(p) => (
                  <select {...p} className="input" value={forSeconds} onChange={(e) => setFor(Number(e.target.value))}>
                    {FORS.map((f) => (
                      <option key={f} value={f}>
                        {minutesLabel(f)}
                      </option>
                    ))}
                  </select>
                )}
              </Field>
              <Field label="Notify while firing" hint="Send the alert again as a reminder until it resolves">
                {(p) => (
                  <select {...p} className="input" value={repeatSeconds} onChange={(e) => setRepeat(Number(e.target.value))}>
                    {(REPEATS.includes(repeatSeconds) ? REPEATS : [...REPEATS, repeatSeconds].sort((a, b) => a - b)).map((r) => (
                      <option key={r} value={r}>
                        {REPEATS.includes(r) ? repeatLabel(r) : `Every ${Math.round(r / 60)} min`}
                      </option>
                    ))}
                  </select>
                )}
              </Field>
              <Field label="State">
                {(p) => (
                  <select {...p} className="input" value={enabled ? 'on' : 'off'} onChange={(e) => setEnabled(e.target.value === 'on')}>
                    <option value="on">On</option>
                    <option value="off">Off (not checked)</option>
                  </select>
                )}
              </Field>
              {signal && signal.filter_keys.length > 0 && (
                <div className="field span-all">
                  <label htmlFor="f-filters">Label filters</label>
                  <textarea
                    id="f-filters"
                    className="input textarea mono"
                    rows={2}
                    placeholder={signal.id === 'disk_utilization' ? 'system.filesystem.mountpoint=/var' : 'label=value, one per line'}
                    value={filterText}
                    onChange={(e) => setFilterText(e.target.value)}
                  />
                  <div className="field-hint">Optional. One label=value per line; only matching series are checked.</div>
                </div>
              )}
              <div className="field span-all">
                <span className="field-label">Hosts</span>
                <label className="check">
                  <input type="checkbox" checked={allHosts} onChange={(e) => setAllHosts(e.target.checked)} /> Every host, including hosts added later
                </label>
                {!allHosts && (
                  <div className="check-list" role="group" aria-label="Hosts">
                    {hosts.map((h) => (
                      <label key={h.id} className="check">
                        <input
                          type="checkbox"
                          checked={hostIds.includes(h.id)}
                          onChange={(e) => setHostIds(e.target.checked ? [...hostIds, h.id] : hostIds.filter((x) => x !== h.id))}
                        />{' '}
                        {h.host_name}
                      </label>
                    ))}
                  </div>
                )}
              </div>
              <div className="field span-all">
                <span className="field-label">Notify</span>
                {channels.filter((c) => c.send_all).length > 0 && (
                  <div className="field-hint">
                    Always: {channels.filter((c) => c.send_all).map((c) => c.name).join(', ')} (these channels receive every alert)
                  </div>
                )}
                <div className="check-list" role="group" aria-label="Channels">
                  {channels
                    .filter((c) => !c.send_all)
                    .map((c) => (
                      <label key={c.id} className="check">
                        <input
                          type="checkbox"
                          checked={channelIds.includes(c.id)}
                          onChange={(e) => setChannelIds(e.target.checked ? [...channelIds, c.id] : channelIds.filter((x) => x !== c.id))}
                        />{' '}
                        {c.name}
                      </label>
                    ))}
                </div>
                {channels.length === 0 && (
                  <div className="field-hint">
                    No channels yet: alerts show here only. <Link to="/alerts/channels">Add a channel</Link> for email, Slack, Teams or a webhook.
                  </div>
                )}
              </div>
              <Field label="Description" hint="Optional. Shown to whoever looks into the alert.">
                {(p) => <input {...p} className="input" maxLength={1024} value={description} onChange={(e) => setDescription(e.target.value)} />}
              </Field>
              <div className="field">
                <span className="field-label">Summary</span>
                <div className="rule-preview" data-testid="rule-preview">
                  <SeverityBadge severity={severity} /> {preview}
                </div>
              </div>
              {!readOnly && (
                <div className="form-actions">
                  <button type="submit" className="button button-primary" disabled={save.isPending || !!thresholdError}>
                    <Save size={14} aria-hidden /> {save.isPending ? 'Saving…' : rule ? 'Save rule' : 'Create rule'}
                  </button>
                  <Link to="/alerts/rules" className="button">
                    Cancel
                  </Link>
                </div>
              )}
            </fieldset>
          </form>
        </div>
      </section>
      {rule && <RuleHistory ruleId={rule.id} unit={rule.unit} />}
    </>
  );
}

function RuleHistory({ ruleId, unit }: { ruleId: string; unit: AlertRule['unit'] }) {
  const q = useQuery({ queryKey: ['alerts', 'history', 'rule', ruleId], queryFn: ({ signal }) => api.alertHistory({ ruleId, limit: 10 }, signal), retry });
  if (!q.data?.events.length) return null;
  return (
    <section className="panel" aria-label="Recent changes">
      <div className="panel-header">
        <h2 className="panel-title">Recent changes</h2>
      </div>
      <div className="table-wrap flush">
        <table className="data">
          <tbody>
            {q.data.events.map((e) => (
              <tr key={e.id}>
                <td className="num">{formatAgo(e.at)}</td>
                <td>
                  <AlertStateBadge state={e.to_state} />
                </td>
                <td>{e.host_name}</td>
                <td className="right num">{e.value == null ? '—' : formatAlertValue(unit, e.value)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </section>
  );
}
