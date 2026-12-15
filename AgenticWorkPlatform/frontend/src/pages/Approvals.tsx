import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  getAutopilot,
  listApprovals,
  listOrchestrationGates,
  resolveApproval,
  resolvePlatformApproval,
  resumeOrchestration,
  setAutopilot,
} from '../api/client';
import { Empty, ErrorNote, Loading, StatusBadge, timeAgo } from '../ui';

export default function ApprovalsPage() {
  const approvals = useQuery({ queryKey: ['approvals'], queryFn: () => listApprovals() });
  const gates = useQuery({ queryKey: ['orchestration-approvals'], queryFn: listOrchestrationGates });
  const autopilot = useQuery({ queryKey: ['autopilot'], queryFn: getAutopilot });
  const queryClient = useQueryClient();

  const resolve = useMutation({
    mutationFn: (args: { id: string; decision: 'Approved' | 'Rejected'; version: number }) =>
      resolvePlatformApproval(args.id, args.decision, args.version),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['approvals'] }),
  });

  const resolveGate = useMutation({
    mutationFn: (args: { instanceId: string; decision: 'Approved' | 'Rejected'; version: number; etag?: string }) =>
      resolveApproval(args.instanceId, args.decision, args.version, undefined, args.etag),
    onSuccess: async (_data, args) => {
      if (args.decision === 'Approved') {
        await resumeOrchestration(args.instanceId).catch(() => {});
      }
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: ['orchestration-approvals'] }),
        queryClient.invalidateQueries({ queryKey: ['work-items'] }),
        queryClient.invalidateQueries({ queryKey: ['approvals'] }),
        queryClient.invalidateQueries({ queryKey: ['projects'] }),
      ]);
    },
  });

  const toggleAutopilot = useMutation({
    mutationFn: (enabled: boolean) => setAutopilot(enabled),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['autopilot'] });
      queryClient.invalidateQueries({ queryKey: ['orchestration-approvals'] });
    },
  });

  const orderedGates = [...(gates.data ?? [])].sort(
    (a, b) => Number(b.approval.status !== 'Pending') - Number(a.approval.status !== 'Pending'),
  );
  const nothingLeft = !approvals.data?.length && !orderedGates.length;

  return (
    <div>
      <div className="page-head">
        <div>
          <h2>Approvals</h2>
          <p className="muted">Governed decisions from policy and from suspended agent runs.</p>
        </div>
        <label className="chk" title="When on, gated actions are auto-approved under the reserved autopilot identity">
          <input
            type="checkbox"
            checked={autopilot.data?.enabled ?? false}
            disabled={toggleAutopilot.isPending}
            onChange={e => toggleAutopilot.mutate(e.target.checked)}
          />
          Autopilot
        </label>
      </div>

      {autopilot.isLoading && <Loading />}
      {autopilot.error && <ErrorNote error={autopilot.error} />}

      <div className="section-title">Platform approvals</div>
      {approvals.isLoading && <Loading />}
      {approvals.error && <ErrorNote error={approvals.error} />}
      {!approvals.isLoading && !approvals.error && !approvals.data?.length && (
        <Empty>No platform approvals — governed actions resolve here when policy requires a decision.</Empty>
      )}
      <div className="card-grid">
        {approvals.data?.map(a => (
          <div className="card" key={a.id}>
            <div className="card-title" style={{ display: 'flex', alignItems: 'center', gap: '0.5rem' }}>
              {a.actionType}
              <StatusBadge state={a.status} />
            </div>
            <div className="card-desc mono">{a.targetResource}</div>
            <dl className="kv">
              <dt>Type</dt><dd>{a.type}</dd>
              <dt>Requester</dt><dd>{a.requesterId}</dd>
              <dt>Approvers</dt><dd>{a.eligibleApprovers.join(', ')}</dd>
              <dt>Expires</dt><dd>{timeAgo(a.expiresAt)}</dd>
              {a.decision && (<><dt>Decision</dt><dd>{a.decision}</dd></>)}
            </dl>
            {a.status === 'Pending' && (
              <div className="form-row">
                <button className="btn btn-success btn-sm" disabled={resolve.isPending} onClick={() => resolve.mutate({ id: a.id, decision: 'Approved', version: a.version })}>
                  Approve
                </button>
                <button className="btn btn-danger btn-sm" disabled={resolve.isPending} onClick={() => resolve.mutate({ id: a.id, decision: 'Rejected', version: a.version })}>
                  Reject
                </button>
              </div>
            )}
          </div>
        ))}
      </div>

      <div className="section-title">Agent gates</div>
      {gates.isLoading && <Loading />}
      {gates.error && <ErrorNote error={gates.error} />}
      {nothingLeft && !gates.isLoading && !gates.error && (
        <Empty>No gates yet — suspended agent runs appear here until a decision is made; resolved decisions stay listed below.</Empty>
      )}
      <div className="card-grid">
        {orderedGates.map(g => (
          <div className="card" key={g.approval.id}>
            <div className="card-title" style={{ display: 'flex', alignItems: 'center', gap: '0.5rem' }}>
              {g.approval.actionType}
              <StatusBadge state={g.approval.status} />
            </div>
            <div className="card-desc mono">{g.approval.targetResource}</div>
            <dl className="kv">
              <dt>Type</dt><dd>{g.approval.type}</dd>
              <dt>Work item</dt><dd className="mono">{g.instanceId}</dd>
              <dt>Requester</dt><dd>{g.approval.requesterId}</dd>
              <dt>Approvers</dt><dd>{g.approval.eligibleApprovers.join(', ')}</dd>
              <dt>Expires</dt><dd>{timeAgo(g.approval.expiresAt)}</dd>
              {g.approval.policyReason && (<><dt>Why</dt><dd>{g.approval.policyReason}</dd></>)}
              {g.approval.decision && (<>
                <dt>Decision</dt>
                <dd>{g.approval.decision.decision} by {g.approval.decision.approverId} · {timeAgo(g.approval.decision.at)}</dd>
                {g.approval.decision.comment && (<><dt>Comment</dt><dd>{g.approval.decision.comment}</dd></>)}
              </>)}
            </dl>
            {g.approval.status === 'Pending' && (
              <div className="form-row">
                <button className="btn btn-success btn-sm" disabled={resolveGate.isPending} onClick={() => resolveGate.mutate({ instanceId: g.instanceId, decision: 'Approved', version: g.approval.version, etag: g.etag })}>
                  Approve
                </button>
                <button className="btn btn-danger btn-sm" disabled={resolveGate.isPending} onClick={() => resolveGate.mutate({ instanceId: g.instanceId, decision: 'Rejected', version: g.approval.version, etag: g.etag })}>
                  Reject
                </button>
              </div>
            )}
          </div>
        ))}
      </div>
    </div>
  );
}