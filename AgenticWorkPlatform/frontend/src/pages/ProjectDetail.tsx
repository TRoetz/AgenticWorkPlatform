import { useState } from 'react';
import { Link, useParams } from 'react-router-dom';
import { useQuery } from '@tanstack/react-query';
import {
  getProject,
  getProjectDashboard,
  orchestrateProject,
  updateProject,
  type ProjectAgentConfig,
  type ProjectDto,
  type ProjectPackage,
  type WorkItemDto,
} from '../api/client';
import { Empty, ErrorNote, Loading, Panel, StatusBadge } from '../ui';

export default function ProjectDetailPage() {
  const { id } = useParams<{ id: string }>();
  const { data: project, isLoading, error, refetch } = useQuery({
    queryKey: ['project', id],
    queryFn: () => getProject(id!),
    enabled: !!id,
  });

  const [editing, setEditing] = useState(false);
  const [runResult, setRunResult] = useState<{ workItem: WorkItemDto; run: { outcome?: string } } | null>(null);

  if (isLoading) return <Loading />;
  if (error) return <ErrorNote error={error} />;
  if (!project) return <Empty>Project not found.</Empty>;

  const handleRun = async () => {
    try {
      const result = await orchestrateProject(project.id);
      setRunResult(result);
      localStorage.setItem(
        `awp.runRequests.${result.workItem.id}`,
        JSON.stringify({
          packages: project.plan.packages,
          maxParallelism: project.plan.maxParallelism,
          maxTokens: project.maxTokens,
          maxCost: project.maxCost,
          maxToolCalls: project.maxToolCalls,
          requiredDeliverables: project.plan.requiredDeliverables,
        })
      );
      refetch();
    } catch (e) {
      alert((e as Error).message);
    }
  };

  return (
    <div>
      <div className="page-head">
        <div>
          <h2>{project.name}</h2>
          <p className="muted" style={{ margin: '0.15rem 0 0' }}>{project.description || 'No description.'}</p>
        </div>
        <div className="form-row">
          <button className="btn" onClick={() => setEditing(!editing)}>{editing ? 'View' : 'Edit'}</button>
          <button className="btn btn-primary" onClick={handleRun}>Run</button>
        </div>
      </div>

      {runResult && (
        <div className="banner">
          Run started — work item <Link to={`/work-items/${runResult.workItem.id}`}>{runResult.workItem.id}</Link> ·{' '}
          <StatusBadge state={runResult.workItem.state} /> · outcome {runResult.run.outcome || 'Running'}
        </div>
      )}

      {editing ? (
        <ProjectEditForm project={project} onSaved={() => { setEditing(false); refetch(); }} />
      ) : (
        <div className="detail-grid">
          <div className="stack">
            <Panel title={`Work packages (${project.plan.packages.length})`}>
              {project.plan.packages.length ? (
                <table>
                  <thead>
                    <tr><th>ID</th><th>Objective</th><th>Agent</th><th>Depends on</th></tr>
                  </thead>
                  <tbody>
                    {project.plan.packages.map(p => (
                      <tr key={p.id}>
                        <td className="mono">{p.id}</td>
                        <td>{p.objective}</td>
                        <td>{p.agentProfile}</td>
                        <td>{p.dependsOn?.join(', ') || '-'}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              ) : (
                <Empty>No packages in the plan.</Empty>
              )}
            </Panel>
            <Panel title="Acceptance criteria">
              <ul style={{ margin: 0, paddingLeft: '1.1rem' }}>
                {project.acceptanceCriteria.map((c, i) => <li key={i}>{c}</li>)}
              </ul>
            </Panel>
          </div>
          <div className="stack">
            <Panel title={`Agents (${project.agents.length})`}>
              {project.agents.map(a => (
                <div key={a.profileName} style={{ marginBottom: '0.6rem' }}>
                  <strong>{a.profileName}</strong> <span className="chip">v{a.version}</span>
                  {a.systemPrompt && <pre>{a.systemPrompt}</pre>}
                </div>
              ))}
            </Panel>
            <Panel title="Budget">
              <dl className="kv">
                <dt>Tokens</dt><dd>{project.maxTokens.toLocaleString()}</dd>
                <dt>Cost</dt><dd>${project.maxCost}</dd>
                <dt>Tool calls</dt><dd>{project.maxToolCalls}</dd>
                <dt>Parallelism</dt><dd>{project.plan.maxParallelism}</dd>
              </dl>
            </Panel>
          </div>
        </div>
      )}

      <div style={{ marginTop: '1rem' }}>
        <RunHistory projectId={project.id} />
      </div>
    </div>
  );
}

function ProjectEditForm({ project, onSaved }: { project: ProjectDto; onSaved: () => void }) {
  const [name, setName] = useState(project.name);
  const [description, setDescription] = useState(project.description);
  const [agents, setAgents] = useState(project.agents);
  const [packages, setPackages] = useState(project.plan.packages);

  const updateAgent = (i: number, patch: Partial<ProjectAgentConfig>) =>
    setAgents(agents.map((a, idx) => (idx === i ? { ...a, ...patch } : a)));
  const updatePackage = (i: number, patch: Partial<ProjectPackage>) =>
    setPackages(packages.map((p, idx) => (idx === i ? { ...p, ...patch } : p)));

  const save = async () => {
    try {
      await updateProject(
        project.id,
        {
          tenantId: project.tenantId,
          name,
          description,
          agents,
          plan: { packages, maxParallelism: project.plan.maxParallelism, requiredDeliverables: project.plan.requiredDeliverables },
          maxTokens: project.maxTokens,
          maxCost: project.maxCost,
          maxToolCalls: project.maxToolCalls,
          acceptanceCriteria: project.acceptanceCriteria,
        },
        project.version
      );
      onSaved();
    } catch (e) {
      alert((e as Error).message);
    }
  };

  return (
    <Panel title="Edit project" actions={<button className="btn btn-primary btn-sm" onClick={save}>Save</button>}>
      <div className="field">
        <label htmlFor="edit-name">Name</label>
        <input id="edit-name" value={name} onChange={e => setName(e.target.value)} />
      </div>
      <div className="field">
        <label htmlFor="edit-desc">Description</label>
        <textarea id="edit-desc" value={description} onChange={e => setDescription(e.target.value)} />
      </div>
      <div className="section-title">Agents</div>
      {agents.map((a, i) => (
        <div className="repeat-row" key={i}>
          <input placeholder="Profile" value={a.profileName} onChange={e => updateAgent(i, { profileName: e.target.value })} />
          <input placeholder="Version" value={a.version} onChange={e => updateAgent(i, { version: e.target.value })} />
          <textarea className="full" placeholder="System prompt" value={a.systemPrompt ?? ''} onChange={e => updateAgent(i, { systemPrompt: e.target.value })} />
        </div>
      ))}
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
    </Panel>
  );
}

function RunHistory({ projectId }: { projectId: string }) {
  const { data: dashboard } = useQuery({
    queryKey: ['dashboard', projectId],
    queryFn: () => getProjectDashboard(projectId),
  });

  if (!dashboard?.workItems?.length) return null;

  return (
    <Panel title={`Run history (${dashboard.workItems.length})`}>
      <table>
        <thead>
          <tr><th>Title</th><th>State</th><th>Version</th></tr>
        </thead>
        <tbody>
          {dashboard.workItems.map((item: WorkItemDto) => (
            <tr key={item.id}>
              <td><Link to={`/work-items/${item.id}`}>{item.title}</Link></td>
              <td><StatusBadge state={item.state} /></td>
              <td>{item.version}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </Panel>
  );
}