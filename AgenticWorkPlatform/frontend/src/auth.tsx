import { useEffect, useState, type ReactNode } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  getSession,
  signIn,
  signOut,
  setStoredToken,
  LOGIN_REQUIRED_EVENT,
  SESSION_QUERY_KEY,
  ApiError,
  type SessionInfo,
} from './api/client';

/** Shared session query: the gate, the identity chip, and the Access panel all read this key. */
export function useSession() {
  return useQuery({ queryKey: SESSION_QUERY_KEY, queryFn: getSession, retry: false, staleTime: 30_000 });
}

/**
 * Blocks the shell until a session exists. Any 401 from the API clears the stored token and
 * re-shows the dialog, so an expired Windshift PAT or local session cannot leave the portal
 * silently failing behind a dead principal.
 */
export function AuthGate({ children }: { children: ReactNode }) {
  const session = useSession();
  const queryClient = useQueryClient();

  useEffect(() => {
    const onLoginRequired = () => {
      setStoredToken(null);
      queryClient.invalidateQueries({ queryKey: SESSION_QUERY_KEY });
    };
    window.addEventListener(LOGIN_REQUIRED_EVENT, onLoginRequired);
    return () => window.removeEventListener(LOGIN_REQUIRED_EVENT, onLoginRequired);
  }, [queryClient]);

  if (session.isLoading) {
    return <div className="content"><p className="muted">Checking session…</p></div>;
  }
  if (session.data && !session.data.authenticated) {
    return <LoginDialog session={session.data} />;
  }
  return <>{children}</>;
}

/** Sign-in form: username/password against the local store, or a Windshift PAT in crewConnected mode. */
export function LoginDialog({ session }: { session: SessionInfo }) {
  const queryClient = useQueryClient();
  const crew = session.edition === 'crewConnected';
  const [username, setUsername] = useState('');
  const [password, setPassword] = useState('');
  const [pat, setPat] = useState('');
  const [tenant, setTenant] = useState('');

  const login = useMutation({
    mutationFn: () =>
      crew
        ? signIn({ token: pat.trim() })
        : signIn({ username: username.trim(), password, tenant: tenant.trim() || undefined }),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: SESSION_QUERY_KEY });
    },
  });

  return (
    <div className="login-overlay">
      <form
        className="login-dialog"
        onSubmit={e => {
          e.preventDefault();
          login.mutate();
        }}
      >
        <h2>Agent Work Platform</h2>
        <p className="muted">
          {crew
            ? 'This deployment is crewConnected: sign in with a Windshift personal access token. Windshift remains the source of truth for identity and authorization.'
            : 'Sign in with your local platform account.'}
        </p>
        {crew ? (
          <div className="field">
            <label htmlFor="login-pat">Windshift personal access token</label>
            <input
              id="login-pat"
              type="password"
              value={pat}
              autoComplete="off"
              placeholder="crw_…"
              onChange={e => setPat(e.target.value)}
              required
            />
          </div>
        ) : (
          <>
            <div className="field">
              <label htmlFor="login-username">Username</label>
              <input
                id="login-username"
                value={username}
                autoComplete="username"
                onChange={e => setUsername(e.target.value)}
                required
              />
            </div>
            <div className="field">
              <label htmlFor="login-password">Password</label>
              <input
                id="login-password"
                type="password"
                value={password}
                autoComplete="current-password"
                onChange={e => setPassword(e.target.value)}
                required
              />
            </div>
            <div className="field">
              <label htmlFor="login-tenant">Tenant</label>
              <input
                id="login-tenant"
                value={tenant}
                autoComplete="off"
                placeholder="default"
                onChange={e => setTenant(e.target.value)}
              />
            </div>
          </>
        )}
        {login.error && (
          <p className="badge badge-error">
            {login.error instanceof ApiError ? login.error.detail || login.error.message : 'Sign-in failed.'}
          </p>
        )}
        <div className="form-actions">
          <button className="btn btn-primary" type="submit" disabled={login.isPending}>
            {login.isPending ? 'Signing in…' : 'Sign in'}
          </button>
        </div>
      </form>
    </div>
  );
}

/** Top-bar identity chip with the signed-in principal and a sign-out action. */
export function IdentityChip() {
  const session = useSession();
  const queryClient = useQueryClient();
  const info = session.data;
  const [busy, setBusy] = useState(false);

  if (!info?.authenticated) {
    return <span className="chip">not signed in</span>;
  }

  return (
    <>
      <span className="chip" title={`Roles: ${info.roles.join(', ') || 'none'}`}>
        {info.displayName || info.actor} · {info.source}
        {info.systemAdmin ? ' · system admin' : ''}
      </span>
      <button
        className="btn btn-sm"
        disabled={busy}
        onClick={async () => {
          setBusy(true);
          try {
            await signOut();
          } finally {
            setStoredToken(null);
            queryClient.invalidateQueries({ queryKey: SESSION_QUERY_KEY });
            setBusy(false);
          }
        }}
      >
        Sign out
      </button>
    </>
  );
}