import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Trash2, UserPlus } from 'lucide-react';
import { useState, type FormEvent } from 'react';
import { api } from '../api/client';
import { retry } from '../api/hooks';
import type { Role } from '../api/types';
import { ErrorCallout, Skeleton } from '../components/States';
import { formatAgo } from '../lib/format';
import { PASSWORD_MIN_LENGTH, passwordProblem, sessionQuery } from '../lib/session';
import { Field } from './AuthPages';

const ROLE_TEXT: Record<Role, { label: string; hint: string }> = {
  admin: { label: 'Admin', hint: 'Everything, including managing users' },
  viewer: { label: 'Viewer', hint: 'Read-only: hosts and metrics' },
};

export function UsersPage() {
  const me = useQuery(sessionQuery).data?.user;
  const q = useQuery({ queryKey: ['users'], queryFn: ({ signal }) => api.users(signal), retry });
  const [adding, setAdding] = useState(false);

  return (
    <>
      <div className="page-header">
        <div>
          <h1 className="page-title">Users</h1>
          <p className="page-subtitle">People who can sign in to this Hostlight server. Viewers can look at everything; admins can also manage users.</p>
        </div>
        {!adding && (
          <button type="button" className="button button-primary" onClick={() => setAdding(true)}>
            <UserPlus size={14} aria-hidden /> Add user
          </button>
        )}
      </div>
      {adding && <AddUser onDone={() => setAdding(false)} />}
      {q.isError && <ErrorCallout error={q.error} onRetry={() => q.refetch()} title="Could not load users" />}
      {q.isPending && <Skeleton height={160} />}
      {q.data && (
        <div className="table-wrap">
          <table className="data" data-testid="users-table">
            <thead>
              <tr>
                <th>User</th>
                <th>Role</th>
                <th className="right hide-sm">Created</th>
                <th className="right">Last sign-in</th>
                <th className="right">
                  <span className="sr-only">Actions</span>
                </th>
              </tr>
            </thead>
            <tbody>
              {q.data.users.map((u) => (
                <tr key={u.id}>
                  <td>
                    <div className="host-cell">
                      <span className="user-display">{u.display_name}</span>
                      <span className="mono">{u.user_name}</span>
                    </div>
                  </td>
                  <td>
                    <span className={`badge ${u.role === 'admin' ? 'badge-ok' : 'badge-muted'}`} title={ROLE_TEXT[u.role]?.hint}>
                      {ROLE_TEXT[u.role]?.label ?? u.role}
                    </span>
                    {me?.role === 'admin' && me.id !== u.id && <ChangeRole id={u.id} name={u.user_name} role={u.role} />}
                  </td>
                  <td className="right num hide-sm">{formatAgo(u.created_at)}</td>
                  <td className="right num">{u.last_login_at ? formatAgo(u.last_login_at) : <span className="muted">Never</span>}</td>
                  <td className="right">{u.id === me?.id ? <span className="muted">You</span> : <DeleteUser id={u.id} name={u.user_name} />}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </>
  );
}

function ChangeRole({ id, name, role }: { id: string; name: string; role: Role }) {
  const queryClient = useQueryClient();
  const next = role === 'admin' ? 'viewer' : 'admin';
  const [confirming, setConfirming] = useState(false);
  const mutation = useMutation({
    mutationFn: () => api.changeRole(id, next),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: ['users'] });
      setConfirming(false);
    },
  });
  if (!confirming) {
    return <button type="button" className="button" onClick={() => setConfirming(true)} aria-label={`Change role for ${name}`}>Change role</button>;
  }
  return (
    <div>
      <p>Make {name} {next === 'admin' ? 'an admin' : 'a viewer'} and end their sessions?</p>
      <button type="button" className="button" disabled={mutation.isPending} onClick={() => mutation.mutate()}>Confirm role change</button>
      <button type="button" className="button" disabled={mutation.isPending} onClick={() => { mutation.reset(); setConfirming(false); }}>Cancel</button>
      {mutation.isError && <ErrorCallout error={mutation.error} title="Could not change role" />}
    </div>
  );
}

/** Two-step delete: the first click asks, the second deletes. No browser dialogs. */
function DeleteUser({ id, name }: { id: string; name: string }) {
  const queryClient = useQueryClient();
  const [confirming, setConfirming] = useState(false);
  const m = useMutation({
    mutationFn: () => api.deleteUser(id),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['users'] }),
  });
  if (m.isError) {
    return (
      <span className="field-error" role="alert">
        {m.error instanceof Error ? m.error.message : 'Delete failed'}
      </span>
    );
  }
  if (!confirming) {
    return (
      <button type="button" className="button icon-button" aria-label={`Delete ${name}`} title={`Delete ${name}`} onClick={() => setConfirming(true)}>
        <Trash2 size={14} aria-hidden />
      </button>
    );
  }
  return (
    <span className="confirm-row">
      <button type="button" className="button button-danger" onClick={() => m.mutate()} disabled={m.isPending}>
        Delete {name}
      </button>
      <button type="button" className="button" onClick={() => setConfirming(false)}>
        Cancel
      </button>
    </span>
  );
}

function AddUser({ onDone }: { onDone: () => void }) {
  const queryClient = useQueryClient();
  const [userName, setUserName] = useState('');
  const [displayName, setDisplayName] = useState('');
  const [role, setRole] = useState<Role>('viewer');
  const [password, setPassword] = useState('');
  const [touched, setTouched] = useState(false);
  const m = useMutation({
    mutationFn: () => api.createUser({ user_name: userName, display_name: displayName || undefined, password, role }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: ['users'] });
      onDone();
    },
  });
  const pwProblem = touched ? passwordProblem(password, userName) : null;

  const submit = (e: FormEvent) => {
    e.preventDefault();
    setTouched(true);
    if (passwordProblem(password, userName)) return;
    m.mutate();
  };

  return (
    <section className="panel form-panel" aria-label="Add user">
      <div className="panel-header">
        <h2 className="panel-title">Add user</h2>
      </div>
      <div className="panel-body">
        {m.isError && <ErrorCallout error={m.error} title="Could not add the user" />}
        <form className="form form-grid" onSubmit={submit} noValidate>
          <Field label="User name" hint="Letters, digits and . _ @ + -">
            {(p) => <input {...p} className="input" autoComplete="off" required autoFocus value={userName} onChange={(e) => setUserName(e.target.value)} />}
          </Field>
          <Field label="Display name" hint="Optional">
            {(p) => <input {...p} className="input" autoComplete="off" value={displayName} onChange={(e) => setDisplayName(e.target.value)} />}
          </Field>
          <Field label="Role" hint={ROLE_TEXT[role].hint}>
            {(p) => (
              <select {...p} className="input" value={role} onChange={(e) => setRole(e.target.value as Role)}>
                <option value="viewer">Viewer</option>
                <option value="admin">Admin</option>
              </select>
            )}
          </Field>
          <Field label="Initial password" hint={`At least ${PASSWORD_MIN_LENGTH} characters. Share it privately; they can change it under Account.`} error={pwProblem}>
            {(p) => (
              <input
                {...p}
                className="input"
                type="password"
                autoComplete="new-password"
                required
                value={password}
                onChange={(e) => setPassword(e.target.value)}
              />
            )}
          </Field>
          <div className="form-actions">
            <button type="submit" className="button button-primary" disabled={m.isPending}>
              <UserPlus size={14} aria-hidden /> {m.isPending ? 'Adding…' : 'Add user'}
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
