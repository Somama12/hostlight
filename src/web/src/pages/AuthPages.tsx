import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useNavigate } from '@tanstack/react-router';
import { Activity, Eye, KeyRound, LogIn, ShieldCheck } from 'lucide-react';
import { useState, type FormEvent, type ReactNode } from 'react';
import { api } from '../api/client';
import { ErrorCallout } from '../components/States';
import { PASSWORD_MIN_LENGTH, passwordProblem, rememberSession, safeRedirect, sessionQuery } from '../lib/session';
import { loginRoute } from '../router';

/** Centered card for the pages shown before sign-in. */
function AuthCard({ title, subtitle, children }: { title: string; subtitle: ReactNode; children: ReactNode }) {
  return (
    <div className="auth-page">
      <div className="auth-card">
        <div className="brand auth-brand">
          <Activity size={20} aria-hidden />
          <span>Hostlight</span>
        </div>
        <h1 className="auth-title">{title}</h1>
        <p className="auth-subtitle">{subtitle}</p>
        {children}
      </div>
    </div>
  );
}

export function Field({
  label,
  hint,
  error,
  children,
}: {
  label: string;
  hint?: ReactNode;
  error?: string | null;
  children: (props: { id: string; 'aria-describedby'?: string; 'aria-invalid'?: boolean }) => ReactNode;
}) {
  const id = `f-${label.toLowerCase().replace(/[^a-z]+/g, '-')}`;
  const describedBy = error ? `${id}-error` : hint ? `${id}-hint` : undefined;
  return (
    <div className="field">
      <label htmlFor={id}>{label}</label>
      {children({ id, 'aria-describedby': describedBy, 'aria-invalid': error ? true : undefined })}
      {error ? (
        <div id={`${id}-error`} className="field-error">
          {error}
        </div>
      ) : (
        hint && (
          <div id={`${id}-hint`} className="field-hint">
            {hint}
          </div>
        )
      )}
    </div>
  );
}

export function LoginPage() {
  const search = loginRoute.useSearch();
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  const [userName, setUserName] = useState('');
  const [password, setPassword] = useState('');
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);
  const demo = useQuery(sessionQuery).data?.demo === true;

  const exploreDemo = async () => {
    setBusy(true);
    setError(null);
    try {
      const session = await api.demoSignIn();
      rememberSession(queryClient, session);
      await navigate({ href: safeRedirect(search.redirect), replace: true });
    } catch (err) {
      setError(err);
      setBusy(false);
    }
  };

  const submit = async (e: FormEvent) => {
    e.preventDefault();
    setBusy(true);
    setError(null);
    try {
      const session = await api.login({ user_name: userName, password });
      rememberSession(queryClient, session);
      await navigate({ href: safeRedirect(search.redirect), replace: true });
    } catch (err) {
      setError(err);
      setPassword('');
      setBusy(false);
    }
  };

  return (
    <AuthCard
      title={demo ? 'Hostlight live demo' : 'Sign in'}
      subtitle={demo ? 'Click around a real Hostlight server with live data. Read-only, no account needed.' : 'Sign in to see your hosts and metrics.'}
    >
      {error != null && <ErrorCallout error={error} />}
      {demo && (
        <>
          <button type="button" className="button button-primary demo-button" onClick={exploreDemo} disabled={busy}>
            <Eye size={14} aria-hidden /> Explore the demo
          </button>
          <div className="auth-divider">or sign in</div>
        </>
      )}
      <form className="form" onSubmit={submit} aria-label="Sign in">
        <Field label="User name">
          {(p) => (
            <input {...p} className="input" autoComplete="username" autoFocus required value={userName} onChange={(e) => setUserName(e.target.value)} />
          )}
        </Field>
        <Field label="Password">
          {(p) => (
            <input
              {...p}
              className="input"
              type="password"
              autoComplete="current-password"
              required
              value={password}
              onChange={(e) => setPassword(e.target.value)}
            />
          )}
        </Field>
        <button type="submit" className="button button-primary" disabled={busy}>
          <LogIn size={14} aria-hidden /> {busy ? 'Signing in…' : 'Sign in'}
        </button>
      </form>
      <p className="auth-footnote">
        Forgot your password? An administrator can reset it with <code className="mono">hostlight-server users reset-password</code>.
      </p>
    </AuthCard>
  );
}

export function SetupPage() {
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  // The try-it-locally script opens /setup#code=XXXX-XXXX-XXXX. A fragment never reaches the
  // server or its logs; it is cleared from the address bar once read.
  const [code, setCode] = useState(() => codeFromFragment());
  const [userName, setUserName] = useState('');
  const [displayName, setDisplayName] = useState('');
  const [password, setPassword] = useState('');
  const [confirm, setConfirm] = useState('');
  const [touched, setTouched] = useState(false);
  const [error, setError] = useState<unknown>(null);
  const [busy, setBusy] = useState(false);

  const pwProblem = touched ? passwordProblem(password, userName) : null;
  const confirmProblem = touched && confirm !== password ? 'The passwords do not match.' : null;

  const submit = async (e: FormEvent) => {
    e.preventDefault();
    setTouched(true);
    if (passwordProblem(password, userName) || confirm !== password) return;
    setBusy(true);
    setError(null);
    try {
      const session = await api.setup({ setup_code: code, user_name: userName, display_name: displayName || undefined, password });
      rememberSession(queryClient, session);
      await navigate({ to: '/hosts', replace: true });
    } catch (err) {
      setError(err);
      setBusy(false);
    }
  };

  return (
    <AuthCard
      title="Welcome to Hostlight"
      subtitle="Create the administrator account. You can add more people after this, as admins or read-only viewers."
    >
      {error != null && <ErrorCallout error={error} title="Could not create the administrator" />}
      <form className="form" onSubmit={submit} aria-label="Create administrator" noValidate>
        <Field
          label="Setup code"
          hint={
            <>
              Printed by the installer. To show it again, run <code className="mono">sudo hostlight setup-code</code> on the server
              (Docker Compose: <code className="mono">docker compose logs server | grep &quot;setup code&quot;</code>).
            </>
          }
        >
          {(p) => (
            <input
              {...p}
              className="input mono"
              placeholder="XXXX-XXXX-XXXX"
              autoComplete="one-time-code"
              autoFocus
              required
              value={code}
              onChange={(e) => setCode(e.target.value)}
            />
          )}
        </Field>
        <Field label="User name" hint="Letters, digits and . _ @ + - (an email address works).">
          {(p) => <input {...p} className="input" autoComplete="username" required value={userName} onChange={(e) => setUserName(e.target.value)} />}
        </Field>
        <Field label="Display name" hint="Optional. Shown in the top bar.">
          {(p) => <input {...p} className="input" autoComplete="name" value={displayName} onChange={(e) => setDisplayName(e.target.value)} />}
        </Field>
        <Field label="Password" hint={`At least ${PASSWORD_MIN_LENGTH} characters. A passphrase of a few words works well.`} error={pwProblem}>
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
        <Field label="Confirm password" error={confirmProblem}>
          {(p) => (
            <input
              {...p}
              className="input"
              type="password"
              autoComplete="new-password"
              required
              value={confirm}
              onChange={(e) => setConfirm(e.target.value)}
            />
          )}
        </Field>
        <button type="submit" className="button button-primary" disabled={busy}>
          <ShieldCheck size={14} aria-hidden /> {busy ? 'Creating…' : 'Create administrator'}
        </button>
      </form>
      <p className="auth-footnote">
        <KeyRound size={12} aria-hidden /> The setup code changes every time the server restarts and stops working once an administrator
        exists.
      </p>
    </AuthCard>
  );
}

/** Reads a setup code passed as #code=... and removes it from the address bar. */
export function codeFromFragment(): string {
  if (typeof window === 'undefined') return '';
  const match = /^#code=([0-9A-Za-z-]{1,32})$/.exec(window.location.hash);
  if (!match) return '';
  window.history.replaceState(window.history.state, '', window.location.pathname + window.location.search);
  return (match[1] ?? '').toUpperCase();
}
