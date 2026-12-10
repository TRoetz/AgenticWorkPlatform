import { useQuery } from '@tanstack/react-query';
import { listAgents } from '../api/client';
import { Empty, ErrorNote, Loading, Panel, StatusBadge, timeAgo } from '../ui';

export default function AgentsPage() {
  const agents = useQuery({ queryKey: ['agents'], queryFn: listAgents });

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
            <tr><th>Name</th><th>Version</th><th>Owner</th><th>Status</th><th>Updated</th><th>Description</th></tr>
          </thead>
          <tbody>
            {agents.data.map(a => (
              <tr key={a.id}>
                <td><strong>{a.name}</strong></td>
                <td className="mono">v{a.version}</td>
                <td>{a.owner}</td>
                <td><StatusBadge state={a.status} /></td>
                <td>{timeAgo(a.updatedAt)}</td>
                <td className="muted">{a.description}</td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </Panel>
  );
}