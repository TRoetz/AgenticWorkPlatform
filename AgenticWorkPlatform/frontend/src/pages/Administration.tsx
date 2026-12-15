import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { getAiConnection, updateAiConnection, getEdition, updateEdition } from '../api/client';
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