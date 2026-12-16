import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  getAiConnection,
  updateAiConnection,
  getEdition,
  updateEdition,
  listAuthUsers,
  createAuthUser,
  updateAuthUser,
  deleteAuthUser,
  listAuthGroups,
  createAuthGroup,
  deleteAuthGroup,
  updateAuthGroup,
  changeAuthPassword,
} from '../api/client';
import { useSession } from '../auth';
import { ErrorNote, Loading, Panel } from '../ui';

/**
 * Administration: the platform-wide default AI connection that every agent falls back to.
 * Individual agents override endpoint / model / key variable from their own Edit dialog on the
 * Agents page. API keys are never stored or shown here — only the environment variable that
 * holds them on the server.
 */
export default function AdministrationPage() {
  const settings = useQuery({ queryKey: ['ai-connection'], queryFn: getAiConnection });
  const edition = useQuery({ queryKey: ['edition'], queryFn: getEdition });
  const [editionDraft, setEditionDraft] = useState<'standalone' | 'crewConnected' | null>(null);
  const [wsUrl, setWsUrl] = useState<string | null>(null);
  const [wsTokenVar, setWsTokenVar] = useState<string | null>(null);
  const [wsTenant, setWsTenant] = useState<string | null>(null);
  const [crewApi, setCrewApi] = useState<string | null>(null);
  const [crewMcp, setCrewMcp] = useState<string | null>(null);
  const [crewKeyVar, setCrewKeyVar] = useState<string | null>(null);
  const queryClient = useQueryClient();
  const [endpoint, setEndpoint] = useState<string | null>(null);
  const [model, setModel] = useState<string | null>(null);
  const [keyVariable, setKeyVariable] = useState<string | null>(null);
  const [timeout, setTimeoutSeconds] = useState<string | null>(null);

  const current = settings.data;
  const values = {
    endpoint: endpoint ?? current?.endpoint ?? '',
    model: model ?? current?.model ?? '',
    keyVariable: keyVariable ?? current?.apiKeyEnvironmentVariable ?? '',
    timeout: timeout ?? current?.timeoutSeconds?.toString() ?? '',
  };

  const save = useMutation({
    mutationFn: () => updateAiConnection({
      endpoint: values.endpoint.trim() || null,
      model: values.model.trim() || null,
      apiKeyEnvironmentVariable: values.keyVariable.trim() || null,
      timeoutSeconds: values.timeout.trim() === '' ? null : Number(values.timeout),
    }),
    onSuccess: () => {
      setEndpoint(null);
      setModel(null);
      setKeyVariable(null);
      setTimeoutSeconds(null);
      queryClient.invalidateQueries({ queryKey: ['ai-connection'] });
    },
    onError: e => alert((e as Error).message),
  });

  const ed = edition.data;
  const editionValues = {
    edition: editionDraft ?? ed?.edition ?? 'standalone',
    wsUrl: wsUrl ?? ed?.windshiftBaseUrl ?? '',
    wsTokenVar: wsTokenVar ?? ed?.windshiftServiceTokenEnvironmentVariable ?? '',
    wsTenant: wsTenant ?? ed?.windshiftTenantId ?? '',
    crewApi: crewApi ?? ed?.crewApiBaseUrl ?? '',
    crewMcp: crewMcp ?? ed?.crewMcpUrl ?? '',
    crewKeyVar: crewKeyVar ?? ed?.crewApiKeyEnvironmentVariable ?? '',
  };
  // CrewAI is optional inside a crewConnected deployment: unset is informational (neutral),
  // half-configured is a misconfiguration (warning), complete is success.
  const crewPartial = !ed?.crewConfigured
    && !!(ed?.crewApiBaseUrl || ed?.crewMcpUrl || ed?.crewApiKeyConfigured);
  const crewBadge = ed?.crewConfigured
    ? { state: 'badge-success', label: 'Crew endpoints set' }
    : crewPartial
      ? { state: 'badge-warning', label: 'Crew endpoints incomplete' }
      : { state: '', label: 'Crew endpoints not set' };

  const saveEdition = useMutation({
    mutationFn: () => updateEdition({
      edition: editionValues.edition,
      windshiftBaseUrl: editionValues.wsUrl.trim() || null,
      windshiftServiceTokenEnvironmentVariable: editionValues.wsTokenVar.trim() || null,
      windshiftTenantId: editionValues.wsTenant.trim() || null,
      crewApiBaseUrl: editionValues.crewApi.trim() || null,
      crewMcpUrl: editionValues.crewMcp.trim() || null,
      crewApiKeyEnvironmentVariable: editionValues.crewKeyVar.trim() || null,
    }),
    onSuccess: () => {
      setEditionDraft(null);
      setWsUrl(null);
      setWsTokenVar(null);
      setWsTenant(null);
      setCrewApi(null);
      setCrewMcp(null);
      setCrewKeyVar(null);
      queryClient.invalidateQueries({ queryKey: ['edition'] });
    },
    onError: e => alert((e as Error).message),
  });

  return (
    <>
      <div className="page-head">
        <div>
          <h2>Administration</h2>
          <p className="muted">
            Switch the deployment edition and the platform-wide default AI connection that every agent falls
            back to. Each agent can override the AI connection from its Edit dialog on the Agents page.
            Keys are read from the environment variable named here on the server — they are never stored or shown in the portal.
          </p>
        </div>
      </div>
      <Panel title="Edition">
        {edition.isLoading ? (
          <Loading />
        ) : edition.error ? (
          <ErrorNote error={edition.error} />
        ) : (
          <>
            <div className="repeat-row" style={{ marginBottom: '0.9rem' }}>
              <label className={`edition-option${editionValues.edition === 'standalone' ? ' edition-option-active' : ''}`}>
                <input type="radio" name="edition" checked={editionValues.edition === 'standalone'}
                  onChange={() => setEditionDraft('standalone')} />
                <span>
                  <strong>Standalone Edition</strong>
                  <span className="muted">This control plane runs on its own; no Crew or Windshift connection.</span>
                </span>
              </label>
              <label className={`edition-option${editionValues.edition === 'crewConnected' ? ' edition-option-active' : ''}`}>
                <input type="radio" name="edition" checked={editionValues.edition === 'crewConnected'}
                  onChange={() => setEditionDraft('crewConnected')} />
                <span>
                  <strong>Crew Connected</strong>
                  <span className="muted">Integrates with a CrewAI deployment and a Windshift work-management instance.</span>
                </span>
              </label>
            </div>
            {editionValues.edition === 'crewConnected' && (
              <>
                <div className="form-row" style={{ marginBottom: '0.9rem' }}>
                  <span className={`badge ${ed?.windshiftConfigured ? 'badge-success' : 'badge-error'}`}>
                    {ed?.windshiftConfigured ? 'Windshift connected' : 'Windshift not configured'}
                  </span>
                  <span className={`badge ${ed?.identityBridgeActive ? 'badge-success' : ''}`}>
                    {ed?.identityBridgeActive ? 'Identity bridge active' : 'Identity bridge inactive'}
                  </span>
                  <span className={`badge ${crewBadge.state}`}>
                    {crewBadge.label}
                  </span>
                </div>
                <div className="field">
                  <label htmlFor="ws-url">Windshift base URL</label>
                  <input id="ws-url" value={editionValues.wsUrl} placeholder="https://windshift.internal"
                    onChange={e => setWsUrl(e.target.value)} />
                </div>
                <div className="repeat-row">
                  <div className="field" style={{ marginBottom: 0 }}>
                    <label htmlFor="ws-token-var">Service token environment variable</label>
                    <input id="ws-token-var" value={editionValues.wsTokenVar} placeholder="WINDSHIFT_SERVICE_TOKEN"
                      onChange={e => setWsTokenVar(e.target.value)} />
                  </div>
                  <div className="field" style={{ marginBottom: 0 }}>
                    <label htmlFor="ws-tenant">Tenant</label>
                    <input id="ws-tenant" value={editionValues.wsTenant} placeholder="default"
                      onChange={e => setWsTenant(e.target.value)} />
                  </div>
                </div>
                <div className="field">
                  <label htmlFor="crew-api">Crew API base URL</label>
                  <input id="crew-api" value={editionValues.crewApi} placeholder="https://crew.internal/api"
                    onChange={e => setCrewApi(e.target.value)} />
                </div>
                <div className="repeat-row">
                  <div className="field" style={{ marginBottom: 0 }}>
                    <label htmlFor="crew-mcp">Crew MCP URL</label>
                    <input id="crew-mcp" value={editionValues.crewMcp} placeholder="https://crew.internal/mcp"
                      onChange={e => setCrewMcp(e.target.value)} />
                  </div>
                  <div className="field" style={{ marginBottom: 0 }}>
                    <label htmlFor="crew-key-var">Crew API key environment variable</label>
                    <input id="crew-key-var" value={editionValues.crewKeyVar} placeholder="CREW_API_KEY"
                      onChange={e => setCrewKeyVar(e.target.value)} />
                  </div>
                </div>
              </>
            )}
            <div className="form-actions">
              <button className="btn btn-primary" onClick={() => saveEdition.mutate()} disabled={saveEdition.isPending}>
                {saveEdition.isPending ? 'Saving…' : 'Save edition'}
              </button>
            </div>
          </>
        )}
      </Panel>
      <AccessPanel />
      <Panel title="Default connection">
        {settings.isLoading ? (
          <Loading />
        ) : settings.error ? (
          <ErrorNote error={settings.error} />
        ) : (
          <>
            <div className="form-row" style={{ marginBottom: '0.9rem' }}>
              <span className={`badge ${current?.keyConfigured ? 'badge-success' : 'badge-error'}`}>
                {current?.keyConfigured ? 'API key configured' : 'API key missing'}
              </span>
              <span className="muted">
                {current?.keyConfigured
                  ? `The server environment provides ${current.apiKeyEnvironmentVariable}.`
                  : `Set ${current?.apiKeyEnvironmentVariable} in the server environment to enable live AI runs.`}
              </span>
            </div>
            <div className="field">
              <label htmlFor="ai-endpoint">Endpoint (OpenAI-compatible /v1 base)</label>
              <input id="ai-endpoint" value={values.endpoint} placeholder="http://localhost:8081/v1"
                onChange={e => setEndpoint(e.target.value)} />
            </div>
            <div className="field">
              <label htmlFor="ai-model">Model</label>
              <input id="ai-model" value={values.model} placeholder="model id as served by the endpoint"
                onChange={e => setModel(e.target.value)} />
            </div>
            <div className="repeat-row">
              <div className="field" style={{ marginBottom: 0 }}>
                <label htmlFor="ai-key-var">API key environment variable</label>
                <input id="ai-key-var" value={values.keyVariable} placeholder="OPENAI_API_KEY"
                  onChange={e => setKeyVariable(e.target.value)} />
              </div>
              <div className="field" style={{ marginBottom: 0 }}>
                <label htmlFor="ai-timeout">Request timeout (seconds)</label>
                <input id="ai-timeout" inputMode="numeric" value={values.timeout}
                  onChange={e => setTimeoutSeconds(e.target.value)} />
              </div>
            </div>
            <div className="form-actions">
              <button className="btn btn-primary" onClick={() => save.mutate()} disabled={save.isPending}>
                {save.isPending ? 'Saving…' : 'Save connection'}
              </button>
            </div>
          </>
        )}
      </Panel>
    </>
  );
}

/**
 * Access management for the standalone identity store: users belong to groups, groups carry the
 * Windshift-style scope/role keys that expand into platform roles. In crewConnected mode access
 * lives in Windshift, so the panel only explains where to manage it.
 */
function AccessPanel() {
  const session = useSession();
  const queryClient = useQueryClient();
  const canManage = !!session.data?.canManageAccess;
  const users = useQuery({ queryKey: ['auth-users'], queryFn: listAuthUsers, enabled: canManage });
  const groups = useQuery({ queryKey: ['auth-groups'], queryFn: listAuthGroups, enabled: canManage });

  const [newUsername, setNewUsername] = useState('');
  const [newDisplayName, setNewDisplayName] = useState('');
  const [newPassword, setNewPassword] = useState('');
  const [newUserGroups, setNewUserGroups] = useState<string[]>([]);
  const [newGroupName, setNewGroupName] = useState('');
  const [newGroupRoles, setNewGroupRoles] = useState('');
  const [resetPasswords, setResetPasswords] = useState<Record<number, string>>({});
  const [groupRoleDrafts, setGroupRoleDrafts] = useState<Record<string, string>>({});

  const refresh = () => {
    queryClient.invalidateQueries({ queryKey: ['auth-users'] });
    queryClient.invalidateQueries({ queryKey: ['auth-groups'] });
  };

  const toggleUser = useMutation({
    mutationFn: (v: { id: number; enabled: boolean }) => updateAuthUser(v.id, { enabled: v.enabled }),
    onSuccess: refresh,
  });
  const removeUser = useMutation({ mutationFn: (id: number) => deleteAuthUser(id), onSuccess: refresh });
  const createUser = useMutation({
    mutationFn: () => createAuthUser({
      username: newUsername.trim(),
      displayName: newDisplayName.trim() || newUsername.trim(),
      password: newPassword,
      groups: newUserGroups,
    }),
    onSuccess: () => {
      setNewUsername('');
      setNewDisplayName('');
      setNewPassword('');
      setNewUserGroups([]);
      refresh();
    },
  });
  const createGroup = useMutation({
    mutationFn: () => createAuthGroup({
      name: newGroupName.trim(),
      roles: newGroupRoles.split(',').map(r => r.trim()).filter(Boolean),
    }),
    onSuccess: () => {
      setNewGroupName('');
      setNewGroupRoles('');
      refresh();
    },
  });
  const removeGroup = useMutation({ mutationFn: (name: string) => deleteAuthGroup(name), onSuccess: refresh });
  const resetPassword = useMutation({
    mutationFn: (v: { id: number; password: string }) => updateAuthUser(v.id, { password: v.password }),
    onSuccess: () => {
      setResetPasswords({});
      refresh();
    },
  });
  const saveGroupRoles = useMutation({
    mutationFn: (v: { name: string; roles: string[] }) => updateAuthGroup(v.name, v.roles),
    onSuccess: refresh,
  });

  if (session.isLoading) {
    return <Panel title="Access"><Loading /></Panel>;
  }

  if (!canManage) {
    return (
      <Panel title="Access">
        <p className="muted">
          {session.data?.edition === 'crewConnected'
            ? 'Users and groups are managed in Windshift for the crewConnected edition. Sign in with your Windshift personal access token; platform roles are mapped from your Windshift permissions and groups.'
            : 'Sign in with a system administrator account to manage platform users and groups.'}
        </p>
        {session.data?.edition !== 'crewConnected' && <OwnPasswordForm />}
      </Panel>
    );
  }

  const mutationError = users.error ?? createUser.error ?? createGroup.error ?? toggleUser.error ?? removeUser.error ?? removeGroup.error ?? resetPassword.error ?? saveGroupRoles.error;

  return (
    <Panel title="Access">
      {mutationError && <p className="badge badge-error">{String((mutationError as Error).message)}</p>}
      <table>
        <thead>
          <tr><th>Username</th><th>Display name</th><th>Groups</th><th>Enabled</th><th>Reset password</th><th /></tr>
        </thead>
        <tbody>
          {users.data?.map(u => (
            <tr key={u.id}>
              <td>{u.username}</td>
              <td>{u.displayName}</td>
              <td>{u.groups.join(', ') || '—'}</td>
              <td>
                <label>
                  <input type="checkbox" checked={u.enabled} disabled={toggleUser.isPending}
                    onChange={e => toggleUser.mutate({ id: u.id, enabled: e.target.checked })} />{' '}
                  {u.enabled ? 'enabled' : 'disabled'}
                </label>
              </td>
              <td>
                <input type="password" placeholder="new password" value={resetPasswords[u.id] ?? ''}
                  onChange={e => setResetPasswords(prev => ({ ...prev, [u.id]: e.target.value }))} />{' '}
                <button className="btn btn-sm" disabled={resetPassword.isPending || !resetPasswords[u.id]}
                  onClick={() => resetPassword.mutate({ id: u.id, password: resetPasswords[u.id] })}>
                  Reset
                </button>
              </td>
              <td>
                <button className="btn btn-sm" disabled={removeUser.isPending} onClick={() => removeUser.mutate(u.id)}>
                  Delete
                </button>
              </td>
            </tr>
          ))}
        </tbody>
      </table>
      <div className="repeat-row" style={{ marginTop: '0.9rem' }}>
        <div className="field" style={{ marginBottom: 0 }}>
          <label htmlFor="new-username">New user</label>
          <input id="new-username" value={newUsername} onChange={e => setNewUsername(e.target.value)} />
        </div>
        <div className="field" style={{ marginBottom: 0 }}>
          <label htmlFor="new-display-name">Display name</label>
          <input id="new-display-name" value={newDisplayName} onChange={e => setNewDisplayName(e.target.value)} />
        </div>
        <div className="field" style={{ marginBottom: 0 }}>
          <label htmlFor="new-password">Password</label>
          <input id="new-password" type="password" value={newPassword} onChange={e => setNewPassword(e.target.value)} />
        </div>
      </div>
      <div className="field">
        <span className="muted">Groups</span>
        <div className="form-row">
          {groups.data?.map(g => (
            <label key={g.name}>
              <input type="checkbox" checked={newUserGroups.includes(g.name)}
                onChange={e => setNewUserGroups(prev => e.target.checked ? [...prev, g.name] : prev.filter(n => n !== g.name))} />{' '}
              {g.name}
            </label>
          ))}
        </div>
      </div>
      <div className="form-actions">
        <button className="btn btn-primary" disabled={createUser.isPending || !newUsername.trim() || !newPassword}
          onClick={() => createUser.mutate()}>
          {createUser.isPending ? 'Creating…' : 'Create user'}
        </button>
      </div>
      <h3>Groups</h3>
      <table>
        <thead>
          <tr><th>Group</th><th>Roles / scopes</th><th /></tr>
        </thead>
        <tbody>
          {groups.data?.map(g => (
            <tr key={g.name}>
              <td>{g.name}</td>
              <td>
                <input value={groupRoleDrafts[g.name] ?? g.roles.join(', ')}
                  onChange={e => setGroupRoleDrafts(prev => ({ ...prev, [g.name]: e.target.value }))} />
              </td>
              <td>
                <button className="btn btn-sm" disabled={saveGroupRoles.isPending}
                  onClick={() => saveGroupRoles.mutate({
                    name: g.name,
                    roles: (groupRoleDrafts[g.name] ?? g.roles.join(', ')).split(',').map(r => r.trim()).filter(Boolean),
                  })}>
                  Save
                </button>{' '}
                <button className="btn btn-sm" disabled={removeGroup.isPending} onClick={() => removeGroup.mutate(g.name)}>
                  Delete
                </button>
              </td>
            </tr>
          ))}
        </tbody>
      </table>
      <div className="repeat-row" style={{ marginTop: '0.9rem' }}>
        <div className="field" style={{ marginBottom: 0 }}>
          <label htmlFor="new-group">New group</label>
          <input id="new-group" value={newGroupName} onChange={e => setNewGroupName(e.target.value)} />
        </div>
        <div className="field" style={{ marginBottom: 0 }}>
          <label htmlFor="new-group-roles">Roles / scopes (comma separated)</label>
          <input id="new-group-roles" value={newGroupRoles} placeholder="e.g. system.admin, support-supervisors"
            onChange={e => setNewGroupRoles(e.target.value)} />
        </div>
      </div>
      <div className="form-actions">
        <button className="btn btn-primary" disabled={createGroup.isPending || !newGroupName.trim()}
          onClick={() => createGroup.mutate()}>
          {createGroup.isPending ? 'Creating…' : 'Create group'}
        </button>
      </div>
      <OwnPasswordForm />
    </Panel>
  );
}

/** Self-service password change for the standalone store; mirrors Windshift's change-password form. */
function OwnPasswordForm() {
  const [current, setCurrent] = useState('');
  const [next, setNext] = useState('');
  const change = useMutation({
    mutationFn: () => changeAuthPassword({ currentPassword: current, newPassword: next }),
    onSuccess: () => {
      setCurrent('');
      setNext('');
    },
  });
  return (
    <div className="field" style={{ marginTop: '0.9rem' }}>
      <span className="muted">Change my password</span>
      <div className="repeat-row">
        <div className="field" style={{ marginBottom: 0 }}>
          <label htmlFor="own-current-password">Current password</label>
          <input id="own-current-password" type="password" value={current} onChange={e => setCurrent(e.target.value)} />
        </div>
        <div className="field" style={{ marginBottom: 0 }}>
          <label htmlFor="own-new-password">New password</label>
          <input id="own-new-password" type="password" value={next} onChange={e => setNext(e.target.value)} />
        </div>
        <div className="form-actions" style={{ marginBottom: 0 }}>
          <button className="btn" disabled={change.isPending || !current || !next} onClick={() => change.mutate()}>
            {change.isPending ? 'Saving…' : 'Change password'}
          </button>
        </div>
      </div>
      {change.error && <p className="badge badge-error">{String((change.error as Error).message)}</p>}
      {change.isSuccess && <p className="badge badge-success">Password changed.</p>}
    </div>
  );
}