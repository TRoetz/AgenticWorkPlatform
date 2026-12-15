import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { getPlaybook, listAgents, upsertAgent, type AgentCatalogEntry } from '../api/client';
import { Empty, ErrorNote, Loading, Panel, timeAgo } from '../ui';

const UNLIMITED = 'Unlimited';

const fmt = (v: number | null | undefined, money = false) =>
  v == null ? UNLIMITED : money ? `$${v}` : v.toLocaleString();

export default function AgentsPage() {
  const agents = useQuery({ queryKey: ['agents'], queryFn: listAgents });
  const [editing, setEditing] = useState<AgentCatalogEntry | null>(null);

  return (
    <Panel title={`Agent catalog${agents.data ? ` (${agents.data.length})` : ''}`}>
      {agents.isLoading ? (
        <Loading />
      ) : agents.error ? (
        <ErrorNote error={agents.error} />
      ) : !agents.data?.length ? (
        <Empty>No agents registered.</Empty>
      ) : (
        <table>
          <thead>
            <tr><th>Key</th><th>Name</th><th>Source</th><th>Max tokens</th><th>Max tool calls</th><th>Max cost</th><th>Playbook</th><th>Updated</th><th /></tr>
          </thead>
          <tbody>
            {agents.data.map(a => (
              <tr key={a.key}>
                <td className="mono">{a.key}</td>
                <td><strong>{a.name}</strong><div className="muted">{a.description}</div></td>
                <td>{a.source}</td>
                <td>{fmt(a.maxTokens)}</td>
                <td>{fmt(a.maxToolCalls)}</td>
                <td>{fmt(a.maxCost, true)}</td>
                <td>{a.playbookVolumes?.length ? `${a.playbookVolumes.length} volumes` : '—'}</td>
                <td>{timeAgo(a.updatedAt)}</td>
                <td><button className="btn btn-sm" onClick={() => setEditing(a)}>Edit</button></td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
      {editing && <AgentEditor agent={editing} onClose={() => setEditing(null)} />}
    </Panel>
  );
}

function AgentEditor({ agent, onClose }: { agent: AgentCatalogEntry; onClose: () => void }) {
  const queryClient = useQueryClient();
  const [name, setName] = useState(agent.name);
  const [description, setDescription] = useState(agent.description);
  const [systemPrompt, setSystemPrompt] = useState(agent.systemPrompt);
  const [maxTokens, setMaxTokens] = useState(agent.maxTokens?.toString() ?? '');
  const [maxToolCalls, setMaxToolCalls] = useState(agent.maxToolCalls?.toString() ?? '');
  const [maxCost, setMaxCost] = useState(agent.maxCost?.toString() ?? '');
  const [volumes, setVolumes] = useState<string[]>(agent.playbookVolumes ?? []);
  const [aiEndpoint, setAiEndpoint] = useState(agent.aiEndpoint ?? '');
  const [aiModel, setAiModel] = useState(agent.aiModel ?? '');
  const [apiKeyEnvVar, setApiKeyEnvVar] = useState(agent.apiKeyEnvironmentVariable ?? '');
  const playbook = useQuery({ queryKey: ['playbook'], queryFn: getPlaybook });

  const save = useMutation({
    mutationFn: () => upsertAgent(agent.key, {
      name,
      description,
      systemPrompt,
      maxTokens: maxTokens.trim() === '' ? null : Number(maxTokens),
      maxToolCalls: maxToolCalls.trim() === '' ? null : Number(maxToolCalls),
      maxCost: maxCost.trim() === '' ? null : Number(maxCost),
      playbookVolumes: volumes,
      aiEndpoint: aiEndpoint.trim() || null,
      aiModel: aiModel.trim() || null,
      apiKeyEnvironmentVariable: apiKeyEnvVar.trim() || null,
    }),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['agents'] });
      onClose();
    },
    onError: e => alert((e as Error).message),
  });

  return (
    <div className="modal-backdrop" onClick={onClose}>
      <div className="modal" onClick={e => e.stopPropagation()}>
        <h2>Edit {agent.key}</h2>
        <div className="field">
          <label htmlFor={`agent-name-${agent.key}`}>Name</label>
          <input id={`agent-name-${agent.key}`} value={name} onChange={e => setName(e.target.value)} />
        </div>
        <div className="field">
          <label htmlFor={`agent-desc-${agent.key}`}>Description</label>
          <input id={`agent-desc-${agent.key}`} value={description} onChange={e => setDescription(e.target.value)} />
        </div>
        <div className="field">
          <label htmlFor={`agent-prompt-${agent.key}`}>System prompt</label>
          <textarea id={`agent-prompt-${agent.key}`} value={systemPrompt} onChange={e => setSystemPrompt(e.target.value)} />
        </div>
        <div className="section-title">Budget caps (blank = unlimited)</div>
        <div className="repeat-row">
          <input placeholder="Max tokens" inputMode="numeric" value={maxTokens} onChange={e => setMaxTokens(e.target.value)} />
          <input placeholder="Max tool calls" inputMode="numeric" value={maxToolCalls} onChange={e => setMaxToolCalls(e.target.value)} />
          <input placeholder="Max cost" inputMode="decimal" value={maxCost} onChange={e => setMaxCost(e.target.value)} />
        </div>
        <div className="section-title">AI connection (blank = platform default from Administration)</div>
        <div className="repeat-row">
          <input className="full" placeholder="Endpoint (OpenAI-compatible /v1 base)" value={aiEndpoint} onChange={e => setAiEndpoint(e.target.value)} />
          <input placeholder="Model" value={aiModel} onChange={e => setAiModel(e.target.value)} />
          <input placeholder="API key environment variable" value={apiKeyEnvVar} onChange={e => setApiKeyEnvVar(e.target.value)} />
        </div>
        <div className="section-title">Playbook volumes</div>
        {playbook.isLoading ? (
          <Loading />
        ) : !playbook.data?.volumes.length ? (
          <div className="muted">No playbook package configured.</div>
        ) : (
          <div className="volume-checks">
            {playbook.data.volumes.flatMap(volume =>
              volume.files.length === 0 ? [] : [
                <label key={volume.name}>
                  <input
                    type="checkbox"
                    checked={volumes.includes(volume.name)}
                    onChange={e =>
                      setVolumes(prev => (e.target.checked ? [...prev, volume.name] : prev.filter(v => v !== volume.name)))
                    }
                  />
                  {volume.name}
                </label>,
              ],
            )}
          </div>
        )}
        <div className="form-actions">
          <button className="btn btn-primary" onClick={() => save.mutate()} disabled={save.isPending}>
            {save.isPending ? 'Saving…' : 'Save'}
          </button>
          <button className="btn" onClick={onClose}>Cancel</button>
        </div>
      </div>
    </div>
  );
}