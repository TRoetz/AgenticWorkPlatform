import { useState } from 'react';
import { Link, useNavigate, useSearchParams } from 'react-router-dom';
import { useQuery } from '@tanstack/react-query';
import { createProject, listAgents, listProjects, type ProjectAgentConfig, type ProjectPackage } from '../api/client';
import { Empty, ErrorNote, Loading } from '../ui';
import { useSession } from '../auth';

export default function ProjectsPage() {
  const [params, setParams] = useSearchParams();
  const showForm = params.get('new') === '1';
  const { data: projects, isLoading, error } = useQuery({ queryKey: ['projects'], queryFn: listProjects });

  return (
    <div>
      <div className="page-head">
        <p className="muted" style={{ margin: 0 }}>Agent teams, work plans, and budgets.</p>
        <button className="btn btn-primary" onClick={() => setParams({ new: '1' })}>+ New project</button>
      </div>
      {isLoading ? (
        <Loading />
      ) : error ? (
        <ErrorNote error={error} />
      ) : !projects?.length ? (
        <Empty>No projects yet. Create one to orchestrate an agent team.</Empty>
      ) : (
        <div className="card-grid">
          {projects.map(p => (
            <Link key={p.id} to={`/projects/${p.id}`} className="card">
              <div className="card-title">{p.name}</div>
              <div className="card-desc">{p.description || 'No description.'}</div>
              <div className="card-meta">
                <span className="chip">{p.agents.length} agents</span>
                <span className="chip">{p.plan.packages.length} packages</span>
                <span className="chip">{p.maxTokens == null ? 'Unlimited tokens' : `${p.maxTokens.toLocaleString()} tokens`}</span>
              </div>
            </Link>
          ))}
        </div>
      )}
      {showForm && <ProjectForm onClose={() => setParams({})} />}
    </div>
  );
}

function ProjectForm({ onClose }: { onClose: () => void }) {
  const navigate = useNavigate();
  const [name, setName] = useState('');
  const [description, setDescription] = useState('');
  const [autopilot, setAutopilot] = useState(false);
  const [agents, setAgents] = useState<ProjectAgentConfig[]>([]);
  const [packages, setPackages] = useState<ProjectPackage[]>([]);
  const { data: session } = useSession();
  const { data: catalog } = useQuery({ queryKey: ['agents'], queryFn: listAgents });

  // Standalone picks from the platform catalog; crewConnected picks from the crew-synced subset.
  const crew = session?.edition === 'crewConnected';
  const catalogAgents = (catalog ?? []).filter(a => (crew ? a.source === 'crew' : true));

  const updateAgent = (i: number, patch: Partial<ProjectAgentConfig>) =>
    setAgents(agents.map((a, idx) => (idx === i ? { ...a, ...patch } : a)));
  const updatePackage = (i: number, patch: Partial<ProjectPackage>) =>
    setPackages(packages.map((p, idx) => (idx === i ? { ...p, ...patch } : p)));

  const selectAgent = (i: number, key: string) => {
    const entry = catalogAgents.find(c => c.key === key);
    updateAgent(i, { profileName: key, systemPrompt: entry?.systemPrompt ?? '' });
  };

  const submit = async () => {
    try {
      const project = await createProject({
        tenantId: localStorage.getItem('awp.tenantId') || 'default',
        name,
        description,
        agents,
        plan: { packages, maxParallelism: 1 },
        maxTokens: 10000,
        maxCost: 2,
        maxToolCalls: 0,
        acceptanceCriteria: ['All deliverables produced'],
        autopilot,
      });
      onClose();
      navigate(`/projects/${project.id}`);
    } catch (e) {
      alert((e as Error).message);
    }
  };

  return (
    <div className="modal-backdrop" onClick={onClose}>
      <div className="modal" onClick={e => e.stopPropagation()}>
        <h2>New project</h2>
        <div className="field">
          <label htmlFor="project-name">Name</label>
          <input id="project-name" value={name} onChange={e => setName(e.target.value)} />
        </div>
        <div className="field">
          <label htmlFor="project-desc">Description</label>
          <textarea id="project-desc" value={description} onChange={e => setDescription(e.target.value)} />
        </div>
        <label className="chk" title="When on, gated actions in this project's runs auto-resolve under the autopilot identity">
          <input type="checkbox" checked={autopilot} onChange={e => setAutopilot(e.target.checked)} />
          Autopilot
        </label>
        <div className="section-title">Agents</div>
        {agents.map((a, i) => (
          <div className="repeat-row" key={i}>
            <select value={a.profileName} onChange={e => selectAgent(i, e.target.value)}>
              <option value="">Select agent…</option>
              {catalogAgents.map(c => (
                <option key={c.key} value={c.key}>{c.name}</option>
              ))}
            </select>
            <input placeholder="Version" value={a.version} onChange={e => updateAgent(i, { version: e.target.value })} />
            <textarea className="full" placeholder="System prompt" value={a.systemPrompt ?? ''} onChange={e => updateAgent(i, { systemPrompt: e.target.value })} />
          </div>
        ))}
        {catalogAgents.length === 0 && (
          <p className="muted" style={{ margin: '4px 0' }}>
            {crew
              ? 'No crew agents synced yet — the crew sync populates this catalog.'
              : 'No agents in the catalog yet — add them on the Agents page.'}
          </p>
        )}
        <button className="btn btn-sm" onClick={() => setAgents([...agents, { profileName: '', version: '1.0', systemPrompt: '' }])}>
          + Add agent
        </button>
        <div className="section-title">Packages</div>
        {packages.map((p, i) => (
          <div className="repeat-row" key={i}>
            <input placeholder="ID" value={p.id} onChange={e => updatePackage(i, { id: e.target.value })} />
            <select value={p.agentProfile} onChange={e => updatePackage(i, { agentProfile: e.target.value })}>
              {agents.map(a => (
                <option key={a.profileName} value={a.profileName}>{a.profileName}</option>
              ))}
            </select>
            <input className="full" placeholder="Objective" value={p.objective} onChange={e => updatePackage(i, { objective: e.target.value })} />
            <label className="chk" title="Suspend the run on an approval gate before this package executes">
              <input type="checkbox" checked={p.requiresApproval ?? false} onChange={e => updatePackage(i, { requiresApproval: e.target.checked })} />
              Requires approval
            </label>
          </div>
        ))}
        <button
          className="btn btn-sm"
          onClick={() => setPackages([...packages, { id: `pkg${packages.length + 1}`, objective: '', agentProfile: agents[0]?.profileName ?? '' }])}
        >
          + Add package
        </button>
        <div className="form-actions">
          <button className="btn btn-primary" onClick={submit} disabled={!name}>Create</button>
          <button className="btn" onClick={onClose}>Cancel</button>
        </div>
      </div>
    </div>
  );
}
