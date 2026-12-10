import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { listApprovals, resolvePlatformApproval } from '../api/client';
import { Empty, ErrorNote, Loading, StatusBadge, timeAgo } from '../ui';

export default function ApprovalsPage() {
  const approvals = useQuery({ queryKey: ['approvals'], queryFn: () => listApprovals() });
  const queryClient = useQueryClient();
  const resolve = useMutation({
    mutationFn: (args: { id: string; decision: 'Approved' | 'Rejected'; version: number }) =>
      resolvePlatformApproval(args.id, args.decision, args.version),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['approvals'] }),
  });

  return (
    <div>
      {approvals.isLoading && <Loading />}
      {approvals.error && <ErrorNote error={approvals.error} />}
      {!approvals.isLoading && !approvals.error && !approvals.data?.length && (
        <Empty>No approvals — governed actions resolve here when policy requires a decision.</Empty>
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
    </div>
  );
}