import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Mail, MessageSquare, Pencil, Plus, Send, Trash2, Webhook } from 'lucide-react';
import { useState, type FormEvent } from 'react';
import { useChannels } from '../api/alertHooks';
import { api } from '../api/client';
import { retry } from '../api/hooks';
import type { Channel, ChannelType } from '../api/types';
import { ErrorCallout, Skeleton, WarningCallout } from '../components/States';
import { formatAgo, formatDateTime } from '../lib/format';
import { Field } from './AuthPages';

const TYPES: Record<ChannelType, { label: string; Icon: typeof Mail; urlHint: string }> = {
  email: { label: 'Email', Icon: Mail, urlHint: '' },
  slack: { label: 'Slack', Icon: MessageSquare, urlHint: 'Incoming webhook URL from a Slack app (https://hooks.slack.com/services/…)' },
  teams: {
    label: 'Microsoft Teams',
    Icon: MessageSquare,
    urlHint: 'In Teams, add the Workflows template "Post to a channel when a webhook request is received" and paste its URL',
  },
  webhook: { label: 'Webhook', Icon: Webhook, urlHint: 'Hostlight POSTs the alert as JSON to this URL' },
};

export function ChannelsPage() {
  const q = useChannels();
  const [editing, setEditing] = useState<Channel | 'new' | null>(null);
  return (
    <>
      <div className="page-header">
        <div>
          <h1 className="page-title">Notification channels</h1>
          <p className="page-subtitle">Where alerts are sent when they fire and when they resolve. Failed sends are retried for about 4 hours.</p>
        </div>
        {!editing && (
          <button type="button" className="button button-primary" onClick={() => setEditing('new')}>
            <Plus size={14} aria-hidden /> Add channel
          </button>
        )}
      </div>
      {q.data && !q.data.encrypted_at_rest && (
        <WarningCallout>
          Channel settings such as webhook URLs are stored unencrypted. Set <span className="mono">HOSTLIGHT_SECRET_KEY</span> on the server to encrypt them.
        </WarningCallout>
      )}
      {editing && (
        <ChannelForm channel={editing === 'new' ? null : editing} emailConfigured={q.data?.email_configured ?? false} onDone={() => setEditing(null)} />
      )}
      {q.isError && <ErrorCallout error={q.error} onRetry={() => q.refetch()} title="Could not load channels" />}
      {q.isPending && <Skeleton height={120} />}
      {q.data && q.data.channels.length === 0 && !editing && (
        <div className="empty">
          <Send size={28} aria-hidden />
          <h2>No channels yet</h2>
          <p>Alerts show in Hostlight only. Add email, Slack, Teams or a webhook to be told when something breaks.</p>
        </div>
      )}
      {q.data && q.data.channels.length > 0 && (
        <div className="table-wrap">
          <table className="data" data-testid="channels-table">
            <thead>
              <tr>
                <th>Channel</th>
                <th className="hide-sm">Sends</th>
                <th>Last notification</th>
                <th className="right">
                  <span className="sr-only">Actions</span>
                </th>
              </tr>
            </thead>
            <tbody>
              {q.data.channels.map((c) => (
                <ChannelRow key={c.id} channel={c} onEdit={() => setEditing(c)} />
              ))}
            </tbody>
          </table>
        </div>
      )}
      <FailedDeliveries />
    </>
  );
}

function ChannelRow({ channel: c, onEdit }: { channel: Channel; onEdit: () => void }) {
  const queryClient = useQueryClient();
  const [confirming, setConfirming] = useState(false);
  const t = TYPES[c.type];
  const test = useMutation({ mutationFn: () => api.testChannel(c.id) });
  const remove = useMutation({
    mutationFn: () => api.deleteChannel(c.id),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['alerts'] }),
  });
  return (
    <tr className={c.enabled ? undefined : 'row-muted'}>
      <td>
        <div className="host-cell">
          <span className="user-display">
            <t.Icon size={14} aria-hidden /> {c.name}
          </span>
          <span className="mono">{c.type === 'email' ? c.addresses.join(', ') : `${t.label} · ${c.url_hint ?? 'no URL'}`}</span>
        </div>
      </td>
      <td className="hide-sm">{!c.enabled ? 'Off' : c.send_all ? 'Every alert' : 'Rules that name it'}</td>
      <td>
        {c.last_status ? (
          <span title={c.last_error ?? undefined}>
            <span className={`badge ${c.last_status === 'sent' ? 'badge-ok' : c.last_status === 'failed' ? 'badge-error' : 'badge-warn'}`}>
              {c.last_status === 'sent' ? 'Sent' : c.last_status === 'failed' ? 'Failed' : 'Retrying'}
            </span>{' '}
            <span className="muted">{formatAgo(c.last_at)}</span>
          </span>
        ) : (
          <span className="muted">None yet</span>
        )}
        {test.data && (
          <div className={test.data.ok ? 'field-ok' : 'field-error'} role="status">
            {test.data.ok ? 'Test sent' : test.data.error}
          </div>
        )}
        {test.isError && (
          <div className="field-error" role="alert">
            {test.error instanceof Error ? test.error.message : 'Test failed'}
          </div>
        )}
      </td>
      <td className="right">
        {confirming ? (
          <span className="confirm-row">
            <button type="button" className="button button-danger" onClick={() => remove.mutate()} disabled={remove.isPending}>
              Delete {c.name}
            </button>
            <button type="button" className="button" onClick={() => setConfirming(false)}>
              Cancel
            </button>
          </span>
        ) : (
          <span className="confirm-row">
            <button type="button" className="button" onClick={() => test.mutate()} disabled={test.isPending} title="Send a test notification now">
              <Send size={14} aria-hidden /> {test.isPending ? 'Sending…' : 'Test'}
            </button>
            <button type="button" className="button icon-button" aria-label={`Edit ${c.name}`} title="Edit" onClick={onEdit}>
              <Pencil size={14} aria-hidden />
            </button>
            <button type="button" className="button icon-button" aria-label={`Delete ${c.name}`} title="Delete" onClick={() => setConfirming(true)}>
              <Trash2 size={14} aria-hidden />
            </button>
          </span>
        )}
      </td>
    </tr>
  );
}

function ChannelForm({ channel, emailConfigured, onDone }: { channel: Channel | null; emailConfigured: boolean; onDone: () => void }) {
  const queryClient = useQueryClient();
  const [type, setType] = useState<ChannelType>(channel?.type ?? 'slack');
  const [name, setName] = useState(channel?.name ?? '');
  const [addresses, setAddresses] = useState(channel?.addresses.join(', ') ?? '');
  const [url, setUrl] = useState('');
  const [secret, setSecret] = useState('');
  const [sendAll, setSendAll] = useState(channel?.send_all ?? true);
  const [enabled, setEnabled] = useState(channel?.enabled ?? true);
  const m = useMutation({
    mutationFn: () => {
      const body = {
        name,
        type: channel ? undefined : type,
        send_all: sendAll,
        enabled,
        addresses: type === 'email' ? addresses.split(/[,\s;]+/).filter(Boolean) : undefined,
        url: type !== 'email' && url ? url : undefined,
        secret: type === 'webhook' && secret ? secret : undefined,
      };
      return channel ? api.updateChannel(channel.id, body) : api.createChannel(body);
    },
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
    <section className="panel form-panel" aria-label={channel ? 'Edit channel' : 'Add channel'}>
      <div className="panel-header">
        <h2 className="panel-title">{channel ? `Edit ${channel.name}` : 'Add channel'}</h2>
      </div>
      <div className="panel-body">
        {m.isError && <ErrorCallout error={m.error} title="Could not save the channel" />}
        {type === 'email' && !emailConfigured && (
          <WarningCallout>
            Email is not set up on the server yet. Set <span className="mono">SMTP_HOST</span> and <span className="mono">SMTP_FROM</span> (see the deployment
            guide); until then email notifications fail and are retried.
          </WarningCallout>
        )}
        <form className="form form-grid" onSubmit={submit} noValidate>
          <Field label="Type">
            {(p) => (
              <select {...p} className="input" value={type} disabled={!!channel} onChange={(e) => setType(e.target.value as ChannelType)}>
                {(Object.keys(TYPES) as ChannelType[]).map((t) => (
                  <option key={t} value={t}>
                    {TYPES[t].label}
                  </option>
                ))}
              </select>
            )}
          </Field>
          <Field label="Name">
            {(p) => <input {...p} className="input" required autoFocus maxLength={128} placeholder="e.g. #ops" value={name} onChange={(e) => setName(e.target.value)} />}
          </Field>
          {type === 'email' ? (
            <Field label="Email addresses" hint="Up to 20, separated by commas">
              {(p) => <input {...p} className="input" value={addresses} onChange={(e) => setAddresses(e.target.value)} placeholder="oncall@example.com" />}
            </Field>
          ) : (
            <Field label="URL" hint={channel ? `Saved: ${channel.url_hint ?? 'none'}. Leave empty to keep it.` : TYPES[type].urlHint}>
              {(p) => <input {...p} className="input mono" type="url" autoComplete="off" value={url} onChange={(e) => setUrl(e.target.value)} placeholder="https://…" />}
            </Field>
          )}
          {type === 'webhook' ? (
            <Field
              label="Signing secret"
              hint={channel?.has_secret ? 'Saved. Leave empty to keep it.' : 'Optional. Requests then carry X-Hostlight-Signature: sha256=HMAC of the body.'}
            >
              {(p) => <input {...p} className="input mono" type="password" autoComplete="new-password" value={secret} onChange={(e) => setSecret(e.target.value)} />}
            </Field>
          ) : (
            <div />
          )}
          <Field label="Sends" hint={sendAll ? 'Every rule notifies this channel' : 'Only rules that select this channel'}>
            {(p) => (
              <select {...p} className="input" value={sendAll ? 'all' : 'some'} onChange={(e) => setSendAll(e.target.value === 'all')}>
                <option value="all">Every alert</option>
                <option value="some">Only rules that name it</option>
              </select>
            )}
          </Field>
          <Field label="State">
            {(p) => (
              <select {...p} className="input" value={enabled ? 'on' : 'off'} onChange={(e) => setEnabled(e.target.value === 'on')}>
                <option value="on">On</option>
                <option value="off">Off</option>
              </select>
            )}
          </Field>
          <div className="form-actions">
            <button type="submit" className="button button-primary" disabled={m.isPending}>
              {m.isPending ? 'Saving…' : channel ? 'Save channel' : 'Add channel'}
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

function FailedDeliveries() {
  const q = useQuery({ queryKey: ['alerts', 'deliveries'], queryFn: ({ signal }) => api.deliveries(undefined, signal), refetchInterval: 30_000, retry });
  const problems = (q.data?.deliveries ?? []).filter((d) => d.status !== 'sent');
  if (problems.length === 0) return null;
  return (
    <section className="panel" aria-label="Notifications not delivered" data-testid="failed-deliveries">
      <div className="panel-header">
        <h2 className="panel-title">Not delivered yet</h2>
      </div>
      <div className="table-wrap flush">
        <table className="data">
          <thead>
            <tr>
              <th>Notification</th>
              <th>Channel</th>
              <th>Status</th>
              <th className="hide-sm">Error</th>
            </tr>
          </thead>
          <tbody>
            {problems.map((d) => (
              <tr key={d.id}>
                <td>
                  <div className="host-cell">
                    <span>{d.title}</span>
                    <span title={formatDateTime(d.created_at)}>{formatAgo(d.created_at)}</span>
                  </div>
                </td>
                <td>{d.channel_name ?? 'Deleted channel'}</td>
                <td>
                  <span className={`badge ${d.status === 'failed' ? 'badge-error' : 'badge-warn'}`}>
                    {d.status === 'failed' ? `Gave up after ${d.attempts}` : `Retrying (${d.attempts})`}
                  </span>
                </td>
                <td className="hide-sm muted">{d.last_error}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </section>
  );
}
