import { useMutation, useQuery } from '@tanstack/react-query';
import { CircleCheck, Copy, Plus } from 'lucide-react';
import { useState, type FormEvent } from 'react';
import { api } from '../api/client';
import { retry } from '../api/hooks';
import type { CreatedEnrollmentToken } from '../api/types';
import { agentInstallCommand, isPlainHttp, normalizeServerUrl, serverUrlProblem } from '../lib/install';
import { Field } from '../pages/AuthPages';
import { ErrorCallout, WarningCallout } from './States';

export const versionQuery = {
  queryKey: ['version'],
  queryFn: ({ signal }: { signal: AbortSignal }) => api.version(signal),
  staleTime: Infinity,
  retry,
};

const TTL_CHOICES = [
  { hours: 1, label: '1 hour' },
  { hours: 24, label: '24 hours' },
  { hours: 24 * 7, label: '7 days' },
];

/**
 * "Add host": creates an enrollment token and shows the one command to run on the
 * new host. The token is shown once and only in this panel.
 */
export function AddHostPanel({ onClose }: { onClose: () => void }) {
  const version = useQuery(versionQuery).data;
  const [serverUrl, setServerUrl] = useState(() => window.location.origin);
  const [ttlHours, setTtlHours] = useState(24);
  const [maxUses, setMaxUses] = useState(1);
  const [touched, setTouched] = useState(false);
  const [created, setCreated] = useState<CreatedEnrollmentToken | null>(null);
  const [copied, setCopied] = useState(false);
  const m = useMutation({
    mutationFn: () => api.createEnrollmentToken({ ttl_hours: ttlHours, max_uses: maxUses }),
    onSuccess: setCreated,
  });
  const url = normalizeServerUrl(serverUrl);
  const problem = touched ? serverUrlProblem(url) : null;
  const usesProblem = !Number.isInteger(maxUses) || maxUses < 1 || maxUses > 1000 ? 'Between 1 and 1000 hosts.' : null;

  const submit = (e: FormEvent) => {
    e.preventDefault();
    setTouched(true);
    if (serverUrlProblem(url) || usesProblem) return;
    m.mutate();
  };

  if (created) {
    const command = agentInstallCommand({ version, serverUrl: url, token: created.token });
    const copy = async () => {
      try {
        await navigator.clipboard.writeText(command);
        setCopied(true);
      } catch {
        setCopied(false);
      }
    };
    return (
      <section className="panel form-panel" aria-label="Add a host">
        <div className="panel-header">
          <h2 className="panel-title">Run this on the new host</h2>
        </div>
        <div className="panel-body">
          <div className="callout callout-ok" role="status">
            <CircleCheck size={16} aria-hidden />
            <div className="callout-body">
              Enrollment token created. It works for {created.max_uses === 1 ? 'one host' : `up to ${created.max_uses} hosts`} until{' '}
              {new Date(created.expires_at).toLocaleString()}, and is not shown again.
            </div>
          </div>
          <code className="code-block" data-testid="agent-install-command">
            {command}
          </code>
          <div className="form-actions">
            <button type="button" className="button button-primary" onClick={copy}>
              <Copy size={14} aria-hidden /> {copied ? 'Copied' : 'Copy command'}
            </button>
            <button type="button" className="button" onClick={onClose}>
              Done
            </button>
          </div>
          <p className="muted">
            The script downloads the agent package for the host’s distribution and CPU, checks its SHA-256 checksum, enrolls the host and
            starts the <span className="mono">hostlight-agent</span> service. The host appears in this list within a minute. Linux with
            systemd, amd64 or arm64.
          </p>
          {isPlainHttp(url) && (
            <WarningCallout>
              This URL uses plain HTTP, so the command adds <span className="mono">--insecure</span>. Use it only for a trial on a trusted
              network; put HTTPS in front of the server for real hosts.
            </WarningCallout>
          )}
        </div>
      </section>
    );
  }

  return (
    <section className="panel form-panel" aria-label="Add a host">
      <div className="panel-header">
        <h2 className="panel-title">Add a host</h2>
      </div>
      <div className="panel-body">
        {m.isError && <ErrorCallout error={m.error} title="Could not create an enrollment token" />}
        <form className="form" onSubmit={submit} noValidate>
          <Field label="Server URL" hint="The address agents use to reach this server" error={problem}>
            {(p) => (
              <input
                {...p}
                className="input"
                type="url"
                autoComplete="off"
                required
                value={serverUrl}
                onChange={(e) => setServerUrl(e.target.value)}
                onBlur={() => setTouched(true)}
              />
            )}
          </Field>
          <Field label="Token valid for" hint="The token is only needed to enroll; enrolled hosts keep working after it expires">
            {(p) => (
              <select {...p} className="input" value={ttlHours} onChange={(e) => setTtlHours(Number(e.target.value))}>
                {TTL_CHOICES.map((c) => (
                  <option key={c.hours} value={c.hours}>
                    {c.label}
                  </option>
                ))}
              </select>
            )}
          </Field>
          <Field label="Number of hosts" hint="How many hosts can enroll with this token" error={usesProblem}>
            {(p) => (
              <input
                {...p}
                className="input"
                type="number"
                min={1}
                max={1000}
                value={Number.isNaN(maxUses) ? '' : maxUses}
                onChange={(e) => setMaxUses(e.target.valueAsNumber)}
              />
            )}
          </Field>
          <div className="form-actions">
            <button type="submit" className="button button-primary" disabled={m.isPending}>
              <Plus size={14} aria-hidden /> {m.isPending ? 'Creating…' : 'Create install command'}
            </button>
            <button type="button" className="button" onClick={onClose}>
              Cancel
            </button>
          </div>
        </form>
      </div>
    </section>
  );
}
