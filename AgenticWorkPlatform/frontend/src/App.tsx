import { useState } from 'react';
import { BrowserRouter, Routes, Route, Link, useParams, useNavigate } from 'react-router-dom';
import { QueryClient, QueryClientProvider, useQuery } from '@tanstack/react-query';
import { listProjects, getProject, createProject, updateProject, orchestrateProject, getWorkItem, getTimeline, getRunStatus, getApproval, resolveApproval, getProjectDashboard, deliverableUrl, type ProjectDto, type WorkItemDto, type RunStatus } from './api/client';
import './App.css';

const queryClient = new QueryClient({
  defaultOptions: { queries: { staleTime: 2000, refetchInterval: 2000 } },
});

function IdentityBar() {
  const [actorId, setActorId] = useState(localStorage.getItem('awp.actorId') || 'portal-user');
  const [tenantId, setTenantId] = useState(localStorage.getItem('awp.tenantId') || 'default');

  const save = () => {
    localStorage.setItem('awp.actorId', actorId);
    localStorage.setItem('awp.tenantId', tenantId);
    window.location.reload();
  };

  return (
    <div className="identity-bar">
      <label>
        Actor ID: <input value={actorId} onChange={e => setActorId(e.target.value)} />
      </label>
      <label>
        Tenant ID: <input value={tenantId} onChange={e => setTenantId(e.target.value)} />
      </label>
      <button onClick={save}>Save</button>
      <span className="hint">Dev headers only work when Auth:DevHeaders is enabled.</span>
    </div>
  );
}

function ProjectsPage() {
  const { data: projects, isLoading, error } = useQuery({ queryKey: ['projects'], queryFn: listProjects });
  const [showForm, setShowForm] = useState(false);

  if (isLoading) return <div>Loading...</div>;
  if (error) return <div>Error: {(error as Error).message}</div>;

  return (
    <div>
      <h1>Projects</h1>
      <button onClick={() => setShowForm(true)}>New Project</button>
      {showForm && <ProjectForm onClose={() => setShowForm(false)} />}
      <table>
        <thead>
          <tr><th>Name</th><th>Description</th><th>Agents</th><th>Created</th></tr>
        </thead>
        <tbody>
          {projects?.map((p: ProjectDto) => (
            <tr key={p.id} onClick={() => window.location.href = `/projects/${p.id}`} style={{ cursor: 'pointer' }}>
              <td>{p.name}</td>
              <td>{p.description}</td>
              <td>{p.agents.length}</td>
              <td>{new Date(p.createdAt).toLocaleDateString()}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

function ProjectForm({ onClose }: { onClose: () => void }) {
  const navigate = useNavigate();
  const [name, setName] = useState('');
  const [description, setDescription] = useState('');
  const [agents, setAgents] = useState([{ profileName: 'planner', version: '1.0', systemPrompt: '' }]);
  const [packages, setPackages] = useState([{ id: 'pkg1', objective: '', agentProfile: 'planner' }]);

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
      });
      onClose();
      navigate(`/projects/${project.id}`);
    } catch (e) {
      alert((e as Error).message);
    }
  };

  return (
    <div className="modal">
      <h2>New Project</h2>
      <label>Name: <input value={name} onChange={e => setName(e.target.value)} /></label>
      <label>Description: <textarea value={description} onChange={e => setDescription(e.target.value)} /></label>
      <h3>Agents</h3>
      {agents.map((a, i) => (
        <div key={i}>
          <input placeholder="Profile" value={a.profileName} onChange={e => { const n = [...agents]; n[i].profileName = e.target.value; setAgents(n); }} />
          <input placeholder="Version" value={a.version} onChange={e => { const n = [...agents]; n[i].version = e.target.value; setAgents(n); }} />
          <textarea placeholder="System prompt" value={a.systemPrompt} onChange={e => { const n = [...agents]; n[i].systemPrompt = e.target.value; setAgents(n); }} />
        </div>
      ))}
      <button onClick={() => setAgents([...agents, { profileName: '', version: '1.0', systemPrompt: '' }])}>Add Agent</button>
      <h3>Packages</h3>
      {packages.map((p, i) => (
        <div key={i}>
          <input placeholder="ID" value={p.id} onChange={e => { const n = [...packages]; n[i].id = e.target.value; setPackages(n); }} />
          <input placeholder="Objective" value={p.objective} onChange={e => { const n = [...packages]; n[i].objective = e.target.value; setPackages(n); }} />
          <select value={p.agentProfile} onChange={e => { const n = [...packages]; n[i].agentProfile = e.target.value; setPackages(n); }}>
            {agents.map(a => <option key={a.profileName} value={a.profileName}>{a.profileName}</option>)}
          </select>
        </div>
      ))}
      <button onClick={() => setPackages([...packages, { id: `pkg${packages.length + 1}`, objective: '', agentProfile: agents[0]?.profileName || '' }])}>Add Package</button>
      <div>
        <button onClick={submit}>Create</button>
        <button onClick={onClose}>Cancel</button>
      </div>
    </div>
  );
}

function ProjectDetailPage() {
  const { id } = useParams<{ id: string }>();
  const { data: project, isLoading, error, refetch } = useQuery({
    queryKey: ['project', id],
    queryFn: () => getProject(id!),
    enabled: !!id,
  });

  const [editing, setEditing] = useState(false);
  const [runResult, setRunResult] = useState<{ workItem: WorkItemDto; run: RunStatus } | null>(null);

  if (isLoading) return <div>Loading...</div>;
  if (error) return <div>Error: {(error as Error).message}</div>;
  if (!project) return <div>Project not found</div>;

  const handleRun = async () => {
    try {
      const result = await orchestrateProject(project.id);
      setRunResult(result);
      // Store the run request for resume fidelity
      localStorage.setItem(`awp.runRequests.${result.workItem.id}`, JSON.stringify({
        packages: project.plan.packages,
        maxParallelism: project.plan.maxParallelism,
        maxTokens: project.maxTokens,
        maxCost: project.maxCost,
        maxToolCalls: project.maxToolCalls,
        requiredDeliverables: project.plan.requiredDeliverables,
      }));
      refetch();
    } catch (e) {
      alert((e as Error).message);
    }
  };

  return (
    <div>
      <Link to="/projects">← Back to Projects</Link>
      <p>{project.description}</p>
      <button onClick={() => setEditing(!editing)}>{editing ? 'View' : 'Edit'}</button>
      <button onClick={handleRun}>Run</button>
      {runResult && (
        <div className="run-result">
          <h3>Run Started</h3>
          <p>Work Item: <Link to={`/work-items/${runResult.workItem.id}`}>{runResult.workItem.id}</Link></p>
          <p>State: {runResult.workItem.state}</p>
          <p>Outcome: {runResult.run.outcome || 'Running'}</p>
        </div>
      )}
      {editing ? (
        <ProjectEditForm project={project} onSaved={() => { setEditing(false); refetch(); }} />
      ) : (
        <ProjectView project={project} />
      )}
      <RunHistory projectId={project.id} />
    </div>
  );
}

function ProjectView({ project }: { project: ProjectDto }) {
  return (
    <div>
      <h2>Configuration</h2>
      <h3>Agents ({project.agents.length})</h3>
      <ul>
        {project.agents.map(a => (
          <li key={a.profileName}>
            <strong>{a.profileName}</strong> v{a.version}
            {a.systemPrompt && <div className="prompt">{a.systemPrompt}</div>}
          </li>
        ))}
      </ul>
      <h3>Packages ({project.plan.packages.length})</h3>
      <table>
        <thead><tr><th>ID</th><th>Objective</th><th>Agent</th><th>Depends On</th></tr></thead>
        <tbody>
          {project.plan.packages.map(p => (
            <tr key={p.id}>
              <td>{p.id}</td>
              <td>{p.objective}</td>
              <td>{p.agentProfile}</td>
              <td>{p.dependsOn?.join(', ') || '-'}</td>
            </tr>
          ))}
        </tbody>
      </table>
      <h3>Budget</h3>
      <p>Tokens: {project.maxTokens.toLocaleString()} | Cost: ${project.maxCost} | Tool Calls: {project.maxToolCalls}</p>
      <h3>Acceptance Criteria</h3>
      <ul>{project.acceptanceCriteria.map((c, i) => <li key={i}>{c}</li>)}</ul>
    </div>
  );
}

function ProjectEditForm({ project, onSaved }: { project: ProjectDto; onSaved: () => void }) {
  const [name, setName] = useState(project.name);
  const [description, setDescription] = useState(project.description);
  const [agents, setAgents] = useState(project.agents);
  const [packages, setPackages] = useState(project.plan.packages);

  const save = async () => {
    try {
      await updateProject(project.id, {
        tenantId: project.tenantId,
        name,
        description,
        agents,
        plan: { packages, maxParallelism: project.plan.maxParallelism },
        maxTokens: project.maxTokens,
        maxCost: project.maxCost,
        maxToolCalls: project.maxToolCalls,
        acceptanceCriteria: project.acceptanceCriteria,
      }, project.version);
      onSaved();
    } catch (e) {
      alert((e as Error).message);
    }
  };

  return (
    <div>
      <label>Name: <input value={name} onChange={e => setName(e.target.value)} /></label>
      <label>Description: <textarea value={description} onChange={e => setDescription(e.target.value)} /></label>
      <h3>Agents</h3>
      {agents.map((a, i) => (
        <div key={i}>
          <input value={a.profileName} onChange={e => { const n = [...agents]; n[i] = { ...n[i], profileName: e.target.value }; setAgents(n); }} />
          <input value={a.version} onChange={e => { const n = [...agents]; n[i] = { ...n[i], version: e.target.value }; setAgents(n); }} />
          <textarea value={a.systemPrompt || ''} onChange={e => { const n = [...agents]; n[i] = { ...n[i], systemPrompt: e.target.value }; setAgents(n); }} />
        </div>
      ))}
      <h3>Packages</h3>
      {packages.map((p, i) => (
        <div key={i}>
          <input value={p.id} onChange={e => { const n = [...packages]; n[i] = { ...n[i], id: e.target.value }; setPackages(n); }} />
          <input value={p.objective} onChange={e => { const n = [...packages]; n[i] = { ...n[i], objective: e.target.value }; setPackages(n); }} />
          <select value={p.agentProfile} onChange={e => { const n = [...packages]; n[i] = { ...n[i], agentProfile: e.target.value }; setPackages(n); }}>
            {agents.map(a => <option key={a.profileName} value={a.profileName}>{a.profileName}</option>)}
          </select>
        </div>
      ))}
      <button onClick={save}>Save</button>
    </div>
  );
}

function RunHistory({ projectId }: { projectId: string }) {
  const { data: dashboard } = useQuery({
    queryKey: ['dashboard', projectId],
    queryFn: () => getProjectDashboard(projectId),
  });

  if (!dashboard?.workItems?.length) return null;

  return (
    <div>
      <h2>Run History</h2>
      <table>
        <thead><tr><th>Title</th><th>State</th><th>Version</th></tr></thead>
        <tbody>
          {dashboard.workItems.map((item: WorkItemDto) => (
            <tr key={item.id}>
              <td><Link to={`/work-items/${item.id}`}>{item.title}</Link></td>
              <td><span className={`badge badge-${item.state.toLowerCase()}`}>{item.state}</span></td>
              <td>{item.version}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

function WorkItemDetailPage() {
  const { id } = useParams<{ id: string }>();
  const { data: item, isLoading } = useQuery({ queryKey: ['workitem', id], queryFn: () => getWorkItem(id!), enabled: !!id });
  const { data: timeline } = useQuery({ queryKey: ['timeline', id], queryFn: () => getTimeline(id!), enabled: !!id });
  const { data: runStatus } = useQuery({ queryKey: ['runstatus', id], queryFn: () => getRunStatus(id!), enabled: !!id });
  const { data: approval } = useQuery({
    queryKey: ['approval', id],
    queryFn: () => getApproval(id!),
    enabled: !!id && item?.state === 'AwaitingActionApproval',
  });

  if (isLoading) return <div>Loading...</div>;
  if (!item) return <div>Work item not found</div>;

  const handleApproval = async (decision: 'Approved' | 'Rejected') => {
    if (!approval) return;
    try {
      await resolveApproval(id!, decision, approval.version, undefined, `"${item.version}"`);
      alert(`Approval ${decision.toLowerCase()}`);
      window.location.reload();
    } catch (e) {
      alert((e as Error).message);
    }
  };

  return (
    <div>
      <Link to="/projects">← Back</Link>
      <h1>{item.title}</h1>
      <p>State: <span className={`badge badge-${item.state.toLowerCase()}`}>{item.state}</span></p>
      <p>Version: {item.version}</p>

      {runStatus && (
        <div>
          <h2>Run Status</h2>
          <p>Outcome: {runStatus.outcome || 'Running'}</p>
          {runStatus.detail && <p>{runStatus.detail}</p>}
        </div>
      )}

      {item.state === 'AwaitingActionApproval' && approval && (
        <div className="approval-panel">
          <h2>Pending Approval</h2>
          <p>Action: {approval.actionType}</p>
          <button onClick={() => handleApproval('Approved')}>Approve</button>
          <button onClick={() => handleApproval('Rejected')}>Reject</button>
        </div>
      )}

      {timeline && timeline.length > 0 && (
        <div>
          <h2>Timeline</h2>
          <ul>
            {timeline.map((e) => (
              <li key={`${e.at}-${e.trigger}`}>{new Date(e.at).toLocaleString()} — {e.from} → {e.to} ({e.actorId}){e.reason ? `: ${e.reason}` : ''}</li>
            ))}
          </ul>
        </div>
      )}

      {runStatus?.outcome === 'Completed' && (
        <div>
          <h2>Deliverables</h2>
          <ul>
            {['planner.json', 'developer.json'].map(name => (
              <li key={name}><a href={deliverableUrl(id!, name)} target="_blank">{name}</a></li>
            ))}
          </ul>
        </div>
      )}
    </div>
  );
}

function App() {
  return (
    <QueryClientProvider client={queryClient}>
      <BrowserRouter>
        <div className="app">
          <IdentityBar />
          <nav>
            <Link to="/projects">Projects</Link>
          </nav>
          <Routes>
            <Route path="/" element={<ProjectsPage />} />
            <Route path="/projects" element={<ProjectsPage />} />
            <Route path="/projects/:id" element={<ProjectDetailPage />} />
            <Route path="/work-items/:id" element={<WorkItemDetailPage />} />
          </Routes>
        </div>
      </BrowserRouter>
    </QueryClientProvider>
  );
}

export default App;