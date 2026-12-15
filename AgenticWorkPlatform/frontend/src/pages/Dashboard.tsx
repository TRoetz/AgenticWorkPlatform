import { Link } from 'react-router-dom';
import { useQueries, useQuery } from '@tanstack/react-query';
import { getTimeline, listAgents, listApprovals, listOrchestrationGates, listProjects, listWorkItems } from '../api/client';
import { Empty, ErrorNote, Panel, StatusBadge, badgeClass, timeAgo } from '../ui';

export default function DashboardPage() {
  const projects = useQuery({ queryKey: ['projects'], queryFn: listProjects });
  const items = useQuery({ queryKey: ['work-items'], queryFn: listWorkItems });
  const approvals = useQuery({ queryKey: ['approvals', 'Pending'], queryFn: () => listApprovals('Pending') });
  const gates = useQuery({ queryKey: ['orchestration-approvals'], queryFn: listOrchestrationGates });
  const agents = useQuery({ queryKey: ['agents'], queryFn: listAgents });

  // The list is ULID-ascending (creation order); the newest items drive the activity feed.
  const recent = (items.data ?? []).slice(-6);
  const timelines = useQueries({
    queries: recent.map(item => ({
      queryKey: ['timeline', item.id],
      queryFn: () => getTimeline(item.id),
    })),
  });

  const events = recent
    .flatMap((item, idx) => (timelines[idx].data ?? []).map(entry => ({ entry, item })))
    .sort((a, b) => new Date(b.entry.at).getTime() - new Date(a.entry.at).getTime())
    .slice(0, 10);

  const running = (items.data ?? []).filter(i => i.state === 'Running').length;
  const completed = (items.data ?? []).filter(i => i.state === 'Completed' || i.state === 'Accepted').length;
  const pending = (approvals.data?.length ?? 0) + (gates.data?.filter(g => g.approval.status === 'Pending').length ?? 0);

  if (items.error || projects.error) return <ErrorNote error={items.error ?? projects.error} />;

  return (
    <div>
      <div className="stat-grid">
        <div className="stat-card">
          <div className="stat-label">Projects</div>
          <div className="stat-value">{projects.data?.length ?? '—'}</div>
        </div>
        <div className="stat-card">
          <div className="stat-label">Work items</div>
          <div className="stat-value">{items.data?.length ?? '—'}</div>
        </div>
        <div className="stat-card">
          <div className="stat-label">Running</div>
          <div className="stat-value stat-info">{running}</div>
        </div>
        <div className="stat-card">
          <div className="stat-label">Completed</div>
          <div className="stat-value stat-success">{completed}</div>
        </div>
        <div className="stat-card">
          <div className="stat-label">Pending approvals</div>
          <div className="stat-value stat-warning">{pending}</div>
        </div>
        <div className="stat-card">
          <div className="stat-label">Agents</div>
          <div className="stat-value">{agents.data?.length ?? '—'}</div>
        </div>
      </div>
      <div className="dash-grid">
        <Panel title="Recent agent activity">
          {events.length ? (
            <ul className="timeline">
              {events.map(({ entry, item }, i) => (
                <li key={`${entry.workItemId}-${entry.at}-${i}`} className={`t-${badgeClass(entry.to).replace('badge-', '')}`}>
                  <div className="t-head">
                    <Link to={`/work-items/${item.id}`}>{item.title}</Link>
                    <StatusBadge state={entry.to} />
                  </div>
                  <div className="t-sub">
                    {entry.from} → {entry.to} · {entry.trigger} · {entry.actorId}
                    {entry.reason ? ` · ${entry.reason}` : ''}
                  </div>
                  <div className="t-time" title={new Date(entry.at).toLocaleString()}>{timeAgo(entry.at)}</div>
                </li>
              ))}
            </ul>
          ) : (
            <Empty>No activity yet — orchestrate a project to watch agents at work.</Empty>
          )}
        </Panel>
        <div className="dash-side">
          <Panel title="Projects">
            {projects.data?.length ? (
              <ul className="timeline">
                {projects.data.map(p => {
                  const attached = (items.data ?? []).filter(i => i.projectId === p.id).length;
                  return (
                    <li key={p.id}>
                      <div className="t-head">
                        <Link to={`/projects/${p.id}`}>{p.name}</Link>
                        <span className="count">{attached}</span>
                      </div>
                      <div className="t-sub">{attached} attached work item{attached === 1 ? '' : 's'}</div>
                    </li>
                  );
                })}
              </ul>
            ) : (
              <Empty>No projects yet — create one to group work items.</Empty>
            )}
          </Panel>
          <Panel title="Quick actions">
            <div className="action-list">
              <Link className="action-card" to="/projects?new=1">
                <div><strong>New project</strong><span className="action-desc">Define agents, packages, and budget</span></div>
                <span className="btn btn-sm">Create</span>
              </Link>
              <Link className="action-card" to="/agents">
                <div><strong>Agent catalog</strong><span className="action-desc">Inspect registered agents</span></div>
                <span className="btn btn-sm">View</span>
              </Link>
              <Link className="action-card" to="/approvals">
                <div><strong>Approvals</strong><span className="action-desc">Decide pending governed actions</span></div>
                <span className="btn btn-sm">View</span>
              </Link>
              <Link className="action-card" to="/workflows">
                <div><strong>Workflows</strong><span className="action-desc">Operate the StepFlow engine</span></div>
                <span className="btn btn-sm">Open</span>
              </Link>
            </div>
          </Panel>
          {pending > 0 && (
            <div className="callout">
              <strong>{pending} approval{pending > 1 ? 's' : ''} pending.</strong> Governed actions are waiting on a decision.{' '}
              <Link to="/approvals">Review now</Link>
            </div>
          )}
        </div>
      </div>
    </div>
  );
}