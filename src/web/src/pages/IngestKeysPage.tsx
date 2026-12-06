import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { CircleCheck, Copy, KeyRound, Trash2 } from 'lucide-react';
import { useState, type FormEvent } from 'react';
import { api } from '../api/client';
import { retry } from '../api/hooks';
import type { CreatedIngestKey, IngestKey } from '../api/types';
import { ErrorCallout, Skeleton } from '../components/States';
import { formatAgo } from '../lib/format';
import { Field } from './AuthPages';

/** OTLP/HTTP endpoint as seen from the browser. Port 4318 serves the same API on a standard Compose install. */
function otlpEndpoint() {
  return window.location.origin;
}

/** Ingest keys let OpenTelemetry SDKs and Collectors send metrics and logs (write-only, no dashboard access). */
export function IngestKeysPage() {
  const q = useQuery({ queryKey: ['ingest-keys'], queryFn: ({ signal }) => api.ingestKeys(signal), retry });
  const [adding, setAdding] = useState(false);
  const [created, setCreated] = useState<CreatedIngestKey | null>(null);

  return (
    <>
      <div className="page-header">
        <div>
          <h1 className="page-title">API keys</h1>
          <p className="page-subtitle">
            Keys for OpenTelemetry SDKs and Collectors. A key can only send metrics and logs over OTLP; it cannot read data or sign in. Hosts
            running the Hostlight agent do not need one.
          </p>
        </div>
        {!adding && (
          <button
            type="button"
            className="button button-primary"
            onClick={() => {
              setCreated(null);
              setAdding(true);
            }}
          >
            <KeyRound size={14} aria-hidden /> Create key
          </button>
        )}
      </div>
      {adding && (
        <CreateKey
          onDone={(c) => {
            setAdding(false);
            setCreated(c);
          }}
        />
      )}
      {created && <NewKey created={created} onDismiss={() => setCreated(null)} />}
      {q.isError && <ErrorCallout error={q.error} onRetry={() => q.refetch()} title="Could not load API keys" />}
      {q.isPending && <Skeleton height={160} />}
      {q.data && q.data.keys.length === 0 && !adding && !created && (
        <section className="panel" data-testid="no-ingest-keys">
          <div className="panel-body muted">No API keys yet. Create one for each application or Collector, so you can revoke them separately.</div>
        </section>
      )}
      {q.data && q.data.keys.length > 0 && (
        <div className="table-wrap">
          <table className="data" data-testid="ingest-keys-table">
            <thead>
              <tr>
                <th>Name</th>
                <th>Key</th>
                <th className="right hide-sm">Created</th>
                <th className="right">Last used</th>
                <th className="right">
                  <span className="sr-only">Actions</span>
                </th>
              </tr>
            </thead>
            <tbody>
              {q.data.keys.map((k) => (
                <tr key={k.id} className={k.revoked_at ? 'muted' : undefined}>
                  <td>
                    <div className="host-cell">
                      <span className="user-display">{k.name}</span>
                      {k.created_by && <span className="muted">by {k.created_by}</span>}
                    </div>
                  </td>
                  <td className="mono">{k.key_prefix}…</td>
                  <td className="right num hide-sm">{formatAgo(k.created_at)}</td>
                  <td className="right num">{k.last_used_at ? formatAgo(k.last_used_at) : <span className="muted">Never</span>}</td>
                  <td className="right">{k.revoked_at ? <span className="badge badge-muted">Revoked</span> : <RevokeKey ingestKey={k} />}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </>
  );
}

function NewKey({ created, onDismiss }: { created: CreatedIngestKey; onDismiss: () => void }) {
  const [copied, setCopied] = useState(false);
  const endpoint = otlpEndpoint();
  const copy = async () => {
    try {
      await navigator.clipboard.writeText(created.secret);
      setCopied(true);
    } catch {
      setCopied(false);
    }
  };
  return (
    <section className="panel form-panel" aria-label="New API key">
      <div className="panel-header">
        <h2 className="panel-title">Key “{created.key.name}” created</h2>
      </div>
      <div className="panel-body">
        <div className="callout callout-ok" role="status">
          <CircleCheck size={16} aria-hidden />
          <div className="callout-body">Copy the key now. It is not shown again; if it is lost, revoke it and create a new one.</div>
        </div>
        <code className="code-block" data-testid="ingest-key-secret">
          {created.secret}
        </code>
        <div className="form-actions">
          <button type="button" className="button" onClick={copy}>
            <Copy size={14} aria-hidden /> {copied ? 'Copied' : 'Copy key'}
          </button>
          <button type="button" className="button" onClick={onDismiss}>
            Done
          </button>
        </div>
        <p className="muted">Use it as a bearer token. For an OpenTelemetry SDK:</p>
        <code className="code-block">{`OTEL_EXPORTER_OTLP_ENDPOINT=${endpoint}
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_HEADERS="Authorization=Bearer <key>"`}</code>
        <p className="muted">For an OpenTelemetry Collector (otlphttp exporter):</p>
        <code className="code-block">{`exporters:
  otlphttp/hostlight:
    endpoint: ${endpoint}
    headers:
      Authorization: "Bearer \${env:HOSTLIGHT_INGEST_KEY}"`}</code>
      </div>
    </section>
  );
}

function CreateKey({ onDone }: { onDone: (created: CreatedIngestKey | null) => void }) {
  const queryClient = useQueryClient();
  const [name, setName] = useState('');
  const [touched, setTouched] = useState(false);
  const m = useMutation({
    mutationFn: () => api.createIngestKey(name.trim()),
    onSuccess: async (created) => {
      await queryClient.invalidateQueries({ queryKey: ['ingest-keys'] });
      onDone(created);
    },
  });
  const problem = touched && !name.trim() ? 'Give the key a name, e.g. the application or Collector that uses it.' : null;
  const submit = (e: FormEvent) => {
    e.preventDefault();
    setTouched(true);
    if (!name.trim()) return;
    m.mutate();
  };
  return (
    <section className="panel form-panel" aria-label="Create API key">
      <div className="panel-header">
        <h2 className="panel-title">Create API key</h2>
      </div>
      <div className="panel-body">
        {m.isError && <ErrorCallout error={m.error} title="Could not create the key" />}
        <form className="form" onSubmit={submit} noValidate>
          <Field label="Name" hint="What will use it, e.g. checkout-service or edge-collector" error={problem}>
            {(p) => <input {...p} className="input" autoComplete="off" required autoFocus maxLength={128} value={name} onChange={(e) => setName(e.target.value)} />}
          </Field>
          <div className="form-actions">
            <button type="submit" className="button button-primary" disabled={m.isPending}>
              <KeyRound size={14} aria-hidden /> {m.isPending ? 'Creating…' : 'Create key'}
            </button>
            <button type="button" className="button" onClick={() => onDone(null)}>
              Cancel
            </button>
          </div>
        </form>
      </div>
    </section>
  );
}

/** Two-step revoke: the first click asks, the second revokes. No browser dialogs. */
function RevokeKey({ ingestKey }: { ingestKey: IngestKey }) {
  const queryClient = useQueryClient();
  const [confirming, setConfirming] = useState(false);
  const m = useMutation({
    mutationFn: () => api.revokeIngestKey(ingestKey.id),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['ingest-keys'] }),
  });
  if (m.isError) {
    return (
      <span className="field-error" role="alert">
        {m.error instanceof Error ? m.error.message : 'Revoke failed'}
      </span>
    );
  }
  if (!confirming) {
    return (
      <button
        type="button"
        className="button icon-button"
        aria-label={`Revoke ${ingestKey.name}`}
        title={`Revoke ${ingestKey.name}`}
        onClick={() => setConfirming(true)}
      >
        <Trash2 size={14} aria-hidden />
      </button>
    );
  }
  return (
    <span className="confirm-row">
      <button type="button" className="button button-danger" onClick={() => m.mutate()} disabled={m.isPending}>
        Revoke {ingestKey.name}
      </button>
      <button type="button" className="button" onClick={() => setConfirming(false)}>
        Cancel
      </button>
    </span>
  );
}
