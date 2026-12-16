import { useState } from 'react';
import { Link, useParams } from 'react-router-dom';
import { useQuery } from '@tanstack/react-query';
import {
  createGoal,
  deleteGoal,
  getProject,
  getProjectDashboard,
  listGoals,
  listPlanningSessions,
  orchestrateProject,
  runGoal,
  updateProject,
  type ProjectAgentConfig,
  type ProjectDto,
  type ProjectGoalDto,
  type ProjectPackage,
  type WorkItemDto,
} from '../api/client';
import { Empty, ErrorNote, Loading, Panel, StatusBadge, timeAgo } from '../ui';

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
                <dt>Tokens</dt><dd>{project.maxTokens == null ? 'Unlimited' : project.maxTokens.toLocaleString()}</dd>
                <dt>Cost</dt><dd>{project.maxCost == null ? 'Unlimited' : `$${project.maxCost}`}</dd>
                <dt>Tool calls</dt><dd>{project.maxToolCalls == null ? 'Unlimited' : project.maxToolCalls.toLocaleString()}</dd>
                <dt>Parallelism</dt><dd>{project.plan.maxParallelism}</dd>
              </dl>
            </Panel>
          </div>
        </div>
      )}

      <div style={{ marginTop: '1rem' }}>
        <GoalsPanel projectId={project.id} />
      </div>

      <div style={{ marginTop: '1rem' }}>
        <PlanningScopePanel projectId={project.id} />
      </div>

      <div style={{ marginTop: '1rem' }}>
        <RunHistory projectId={project.id} />
      </div>
    </div>
  );
}

function PlanningScopePanel({ projectId }: { projectId: string }) {
  const sessions = useQuery({ queryKey: ['planning-sessions'], queryFn: listPlanningSessions });
  const tagged = (sessions.data ?? []).filter(s => s.projectId === projectId);
  return (
    <Panel
      title={`Planning scope (${tagged.length})`}
      actions={<Link className="btn btn-sm" to={`/planning?new=1&project=${projectId}`}>+ New planning session</Link>}
    >
      {sessions.isLoading ? (
        <Loading />
      ) : sessions.error ? (
        <ErrorNote error={sessions.error} />
      ) : !tagged.length ? (
        <Empty>No planning sessions tagged under this project yet - the discovery scope worked here feeds the goals.</Empty>
      ) : (
        <table>
          <thead>
            <tr>
              <th>Session</th>
              <th>Stage</th>
              <th>Status</th>
              <th>Updated</th>
            </tr>
          </thead>
          <tbody>
            {tagged.map(s => (
              <tr key={s.id}>
                <td><Link to={`/planning/${s.id}`}>{s.title}</Link></td>
                <td>{s.stage}</td>
                <td><StatusBadge state={s.status} /></td>
                <td className="muted">{timeAgo(s.updatedAt)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </Panel>
  );
}

function ProjectEditForm({ project, onSaved }: { project: ProjectDto; onSaved: () => void }) {
  const [name, setName] = useState(project.name);
  const [description, setDescription] = useState(project.description);
  const [agents, setAgents] = useState(project.agents);
  const [packages, setPackages] = useState(project.plan.packages);
  const [maxTokens, setMaxTokens] = useState(project.maxTokens?.toString() ?? '');
  const [maxCost, setMaxCost] = useState(project.maxCost?.toString() ?? '');
  const [maxToolCalls, setMaxToolCalls] = useState(project.maxToolCalls?.toString() ?? '');
  const [autopilot, setAutopilot] = useState(project.autopilot);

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
          maxTokens: maxTokens.trim() === '' ? null : Number(maxTokens),
          maxCost: maxCost.trim() === '' ? null : Number(maxCost),
          maxToolCalls: maxToolCalls.trim() === '' ? null : Number(maxToolCalls),
          acceptanceCriteria: project.acceptanceCriteria,
          autopilot,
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
      <label className="chk" title="When on, gated actions in this project's runs auto-resolve under the autopilot identity">
        <input type="checkbox" checked={autopilot} onChange={e => setAutopilot(e.target.checked)} />
        Autopilot
      </label>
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
      <div className="section-title">Budgets (blank = unlimited; per-persona caps live in the Agents page)</div>
      <div className="repeat-row">
        <input placeholder="Max tokens" inputMode="numeric" value={maxTokens} onChange={e => setMaxTokens(e.target.value)} />
        <input placeholder="Max tool calls" inputMode="numeric" value={maxToolCalls} onChange={e => setMaxToolCalls(e.target.value)} />
        <input placeholder="Max cost" inputMode="decimal" value={maxCost} onChange={e => setMaxCost(e.target.value)} />
      </div>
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

function GoalsPanel({ projectId }: { projectId: string }) {
  const { data: goals, isLoading, refetch } = useQuery({
    queryKey: ['goals', projectId],
    queryFn: () => listGoals(projectId),
  });
  const [title, setTitle] = useState('');
  const [description, setDescription] = useState('');
  const [criteria, setCriteria] = useState('');
  const [busy, setBusy] = useState(false);

  const act = async (fn: () => Promise<unknown>) => {
    setBusy(true);
    try {
      await fn();
      refetch();
    } catch (e) {
      alert((e as Error).message);
    } finally {
      setBusy(false);
    }
  };

  const add = () =>
    act(async () => {
      await createGoal(projectId, {
        title: title.trim(),
        description: description.trim() || undefined,
        successCriteria: criteria.split('\n').map(c => c.trim()).filter(Boolean),
      });
      setTitle('');
      setDescription('');
      setCriteria('');
    });

  return (
    <Panel title={`Goals (${goals?.length ?? 0})`}>
      {isLoading ? (
        <Loading />
      ) : (goals?.length ?? 0) === 0 ? (
        <Empty>No goals yet — add one below. With autopilot on, the goal driver turns open goals into governed work: a package per success criterion, a test package and an approval-gated review.</Empty>
      ) : (
        <table>
          <thead>
            <tr><th>Goal</th><th>Status</th><th>Success criteria</th><th>Progress</th><th /></tr>
          </thead>
          <tbody>
            {goals!.map((g: ProjectGoalDto) => (
              <tr key={g.id}>
                <td>
                  <strong>{g.title}</strong>
                  {g.description && <div className="muted">{g.description}</div>}
                </td>
                <td><StatusBadge state={g.status.toLowerCase() === 'done' ? 'Completed' : g.status} /></td>
                <td>
                  <ul style={{ margin: 0, paddingLeft: '1.1rem' }}>
                    {g.successCriteria.map((c, i) => <li key={i}>{c}</li>)}
                  </ul>
                </td>
                <td>
                  {g.progress ?? 'Not run yet'}
                  {g.workItemIds.length > 0 && (
                    <div><Link to={`/work-items/${g.workItemIds[0]}`}>{g.workItemIds[0]}</Link></div>
                  )}
                </td>
                <td>
                  <div className="form-row">
                    <button className="btn btn-sm" disabled={busy} onClick={() => act(() => runGoal(projectId, g.id))}>Run</button>
                    <button className="btn btn-sm" disabled={busy} onClick={() => act(() => deleteGoal(g.id))}>Delete</button>
                  </div>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
      <div className="section-title">New goal</div>
      <div className="field">
        <label htmlFor="goal-title">Title</label>
        <input id="goal-title" value={title} onChange={e => setTitle(e.target.value)} placeholder="e.g. Customers can book a tank cleaning online" />
      </div>
      <div className="field">
        <label htmlFor="goal-desc">Description</label>
        <textarea id="goal-desc" value={description} onChange={e => setDescription(e.target.value)} />
      </div>
      <div className="field">
        <label htmlFor="goal-criteria">Success criteria (one per line)</label>
        <textarea id="goal-criteria" value={criteria} onChange={e => setCriteria(e.target.value)} />
      </div>
      <button className="btn btn-primary btn-sm" disabled={busy || !title.trim()} onClick={add}>Add goal</button>
    </Panel>
  );
}