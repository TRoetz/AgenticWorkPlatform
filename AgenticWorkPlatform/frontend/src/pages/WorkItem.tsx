import { useMemo, useState } from 'react';
import { useParams } from 'react-router-dom';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { acceptWorkItem, deliverableUrl, getApproval, getRunStatus, getTimeline, getWorkItem, resolveApproval } from '../api/client';
import { Empty, ErrorNote, Loading, Panel, StatusBadge, badgeClass, timeAgo } from '../ui';

export default function WorkItemPage() {
  const { id } = useParams<{ id: string }>();
  const queryClient = useQueryClient();
  const item = useQuery({ queryKey: ['workitem', id], queryFn: () => getWorkItem(id!), enabled: !!id });
  const timeline = useQuery({ queryKey: ['timeline', id], queryFn: () => getTimeline(id!), enabled: !!id });
  const runStatus = useQuery({ queryKey: ['runstatus', id], queryFn: () => getRunStatus(id!), enabled: !!id });
  const approval = useQuery({
    queryKey: ['approval', id],
    queryFn: () => getApproval(id!),
    enabled: !!id && item.data?.state === 'AwaitingActionApproval',
  });

  const [accepting, setAccepting] = useState(false);
  const deliverables = useMemo(
    () => runStatus.data?.run.manifest?.items.map(i => i.name) ?? [],
    [runStatus.data]
  );

  if (item.error) return <ErrorNote error={item.error} />;
  if (item.isLoading || !item.data) return <Loading />;
  const work = item.data;

  const handleApproval = async (decision: 'Approved' | 'Rejected') => {
    if (!approval.data) return;
    try {
      await resolveApproval(id!, decision, approval.data.version, undefined, `"${work.version}"`);
      alert(`Approval ${decision.toLowerCase()}`);
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: ['workitem', id] }),
        queryClient.invalidateQueries({ queryKey: ['timeline', id] }),
        queryClient.invalidateQueries({ queryKey: ['runstatus', id] }),
        queryClient.invalidateQueries({ queryKey: ['approval', id] }),
      ]);
    } catch (e) {
      alert((e as Error).message);
    }
  };

  const handleAccept = async () => {
    setAccepting(true);
    try {
      await acceptWorkItem(id!, work.version);
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: ['workitem', id] }),
        queryClient.invalidateQueries({ queryKey: ['timeline', id] }),
        queryClient.invalidateQueries({ queryKey: ['runstatus', id] }),
        queryClient.invalidateQueries({ queryKey: ['approval', id] }),
      ]);
    } catch (e) {
      alert((e as Error).message);
      setAccepting(false);
    }
  };

  return (
    <div>
      <div className="page-head">
        <div>
          <h2>{work.title}</h2>
          <p className="muted mono" style={{ margin: '0.2rem 0 0' }}>{work.id}</p>
        </div>
        <div className="form-row">
          <StatusBadge state={work.state} />
          <span className="chip">v{work.version}</span>
        </div>
      </div>

      <div className="detail-grid">
        <Panel title="Agent timeline">
          {timeline.data?.length ? (
            <ul className="timeline">
              {timeline.data.map((e, i) => (
                <li key={`${e.at}-${i}`} className={`t-${badgeClass(e.to).replace('badge-', '')}`}>
                  <div className="t-head">
                    <strong>{e.from} → {e.to}</strong>
                    <span className="chip">{e.trigger}</span>
                  </div>
                  <div className="t-sub">
                    actor {e.actorId}
                    {e.reason ? ` · ${e.reason}` : ''}
                  </div>
                  <div className="t-time" title={new Date(e.at).toLocaleString()}>{timeAgo(e.at)}</div>
                </li>
              ))}
            </ul>
          ) : (
            <Empty>No timeline entries yet.</Empty>
          )}
        </Panel>

        <div className="detail-side">
          <Panel title="Run status">
            <dl className="kv">
              <dt>State</dt><dd>{work.state}</dd>
              <dt>Outcome</dt><dd>{runStatus.data?.run.outcome || 'Running'}</dd>
              {runStatus.data?.run.waitingFor && (<><dt>Waiting for</dt><dd>{runStatus.data.run.waitingFor}</dd></>)}
              {runStatus.data?.run.detail && (<><dt>Detail</dt><dd>{runStatus.data.run.detail}</dd></>)}
            </dl>
          </Panel>

          {work.state === 'AwaitingActionApproval' && approval.data && (
            <Panel title="Pending approval">
              <dl className="kv">
                <dt>Action</dt><dd>{approval.data.actionType}</dd>
                <dt>Target</dt><dd className="mono">{approval.data.targetResource}</dd>
                {approval.data.policyReason && (<><dt>Policy</dt><dd>{approval.data.policyReason}</dd></>)}
                <dt>Approvers</dt><dd>{approval.data.eligibleApprovers.join(', ')}</dd>
                <dt>Expires</dt><dd>{new Date(approval.data.expiresAt).toLocaleString()}</dd>
              </dl>
              <div className="form-row" style={{ marginTop: '0.8rem' }}>
                <button className="btn btn-success btn-sm" onClick={() => handleApproval('Approved')}>Approve</button>
                <button className="btn btn-danger btn-sm" onClick={() => handleApproval('Rejected')}>Reject</button>
              </div>
            </Panel>
          )}
          {work.state === 'AwaitingAcceptance' && (
            <Panel title="Acceptance">
              <p className="muted" style={{ margin: '0 0 0.8rem' }}>
                Validation passed. Accepting completes the work item and archives its deliverables.
              </p>
              <button className="btn btn-success btn-sm" onClick={handleAccept} disabled={accepting}>
                Accept deliverables
              </button>
            </Panel>
          )}

          {deliverables.length > 0 && (
            <Panel title="Deliverables">
              <ul style={{ margin: 0, paddingLeft: '1.1rem' }}>
                {deliverables.map(name => (
                  <li key={name}>
                    <a href={deliverableUrl(id!, name)} target="_blank" rel="noreferrer">{name}</a>
                  </li>
                ))}
              </ul>
            </Panel>
          )}
        </div>
      </div>
    </div>
  );
}