import { useMutation, useQuery } from '@tanstack/react-query';
import { CircleCheck, KeyRound } from 'lucide-react';
import { useState, type FormEvent } from 'react';
import { api } from '../api/client';
import { ErrorCallout } from '../components/States';
import { PASSWORD_MIN_LENGTH, passwordProblem, sessionQuery } from '../lib/session';
import { Field } from './AuthPages';

export function AccountPage() {
  const user = useQuery(sessionQuery).data?.user;
  const [current, setCurrent] = useState('');
  const [next, setNext] = useState('');
  const [confirm, setConfirm] = useState('');
  const [touched, setTouched] = useState(false);
  const m = useMutation({
    mutationFn: () => api.changePassword({ current_password: current, new_password: next }),
    onSuccess: () => {
      setCurrent('');
      setNext('');
      setConfirm('');
      setTouched(false);
    },
  });
  if (!user) return null;
  const pwProblem = touched ? passwordProblem(next, user.user_name) : null;
  const confirmProblem = touched && confirm !== next ? 'The passwords do not match.' : null;

  const submit = (e: FormEvent) => {
    e.preventDefault();
    setTouched(true);
    if (passwordProblem(next, user.user_name) || confirm !== next) return;
    m.mutate();
  };

  return (
    <>
      <div className="page-header">
        <div>
          <h1 className="page-title">Account</h1>
          <p className="page-subtitle">
            Signed in as <span className="mono">{user.user_name}</span> ({user.role === 'admin' ? 'Admin' : 'Viewer'}).
          </p>
        </div>
      </div>
      <section className="panel form-panel" aria-label="Change password">
        <div className="panel-header">
          <h2 className="panel-title">Change password</h2>
        </div>
        <div className="panel-body">
          {m.isError && <ErrorCallout error={m.error} title="Could not change the password" />}
          {m.isSuccess && (
            <div className="callout callout-ok" role="status">
              <CircleCheck size={16} aria-hidden />
              <div className="callout-body">Password changed. Your other sessions were signed out.</div>
            </div>
          )}
          <form className="form" onSubmit={submit} noValidate>
            <Field label="Current password">
              {(p) => (
                <input {...p} className="input" type="password" autoComplete="current-password" required value={current} onChange={(e) => setCurrent(e.target.value)} />
              )}
            </Field>
            <Field label="New password" hint={`At least ${PASSWORD_MIN_LENGTH} characters.`} error={pwProblem}>
              {(p) => <input {...p} className="input" type="password" autoComplete="new-password" required value={next} onChange={(e) => setNext(e.target.value)} />}
            </Field>
            <Field label="Confirm new password" error={confirmProblem}>
              {(p) => (
                <input {...p} className="input" type="password" autoComplete="new-password" required value={confirm} onChange={(e) => setConfirm(e.target.value)} />
              )}
            </Field>
            <div className="form-actions">
              <button type="submit" className="button button-primary" disabled={m.isPending}>
                <KeyRound size={14} aria-hidden /> {m.isPending ? 'Saving…' : 'Change password'}
              </button>
            </div>
          </form>
        </div>
      </section>
    </>
  );
}
