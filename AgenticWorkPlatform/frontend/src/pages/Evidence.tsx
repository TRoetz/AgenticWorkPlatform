import { useQuery } from '@tanstack/react-query';
import { evidenceUrl, listEvidence } from '../api/client';
import { Empty, ErrorNote, Loading, Panel, timeAgo } from '../ui';

export default function EvidencePage() {
  const evidence = useQuery({ queryKey: ['evidence'], queryFn: listEvidence });

  return (
    <Panel title={`Evidence records${evidence.data ? ` (${evidence.data.length})` : ''}`}>
      {evidence.isLoading ? (
        <Loading />
      ) : evidence.error ? (
        <ErrorNote error={evidence.error} />
      ) : !evidence.data?.length ? (
        <Empty>No evidence captured yet.</Empty>
      ) : (
        <table>
          <thead>
            <tr><th>Type</th><th>Source</th><th>Media</th><th>Size</th><th>Captured</th><th>Hash</th><th>Content</th></tr>
          </thead>
          <tbody>
            {evidence.data.map(e => (
              <tr key={e.id}>
                <td>{e.type}</td>
                <td className="mono">{e.sourceRef}</td>
                <td>{e.mediaType || '—'}</td>
                <td>{e.length ? `${e.length.toLocaleString()} B` : '—'}</td>
                <td>{timeAgo(e.capturedAt)}</td>
                <td className="mono" title={e.contentHash}>{e.contentHash.slice(0, 10)}…</td>
                <td>{e.length ? <a href={evidenceUrl(e.id)} target="_blank" rel="noreferrer">Download</a> : '—'}</td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </Panel>
  );
}