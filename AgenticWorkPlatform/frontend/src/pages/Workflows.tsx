import { useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  executeFlow,
  getFlowDefinition,
  getFlowMermaid,
  listFlowExecutions,
  listFlows,
  stopFlowExecution,
  type StepFlowSummary,
} from '../api/client';
import { Empty, ErrorNote, Loading, Panel, StatusBadge, timeAgo } from '../ui';

const BUILDER_URL = 'http://localhost:5001';

export default function WorkflowsPage() {
  const flows = useQuery({ queryKey: ['stepflow-flows'], queryFn: listFlows, retry: false, refetchInterval: 5000 });
  const executions = useQuery({ queryKey: ['stepflow-executions'], queryFn: listFlowExecutions, retry: false, refetchInterval: 3000 });
  const queryClient = useQueryClient();

  const [selected, setSelected] = useState<StepFlowSummary | null>(null);
  const [definition, setDefinition] = useState<string | null>(null);
  const [mermaid, setMermaid] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);

  const run = useMutation({
    mutationFn: (id: string) => executeFlow(id),
    onSuccess: result => {
      setNotice(`Started execution ${result.executionId} (${result.status}).`);
      queryClient.invalidateQueries({ queryKey: ['stepflow-executions'] });
    },
    onError: e => setNotice(`Run failed: ${(e as Error).message}`),
  });
  const stop = useMutation({
    mutationFn: (executionId: string) => stopFlowExecution(executionId),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['stepflow-executions'] }),
  });

  const openDetail = async (flow: StepFlowSummary) => {
    setSelected(flow);
    setDefinition(null);
    setMermaid(null);
    try {
      const def = await getFlowDefinition(flow.id);
      setDefinition(JSON.stringify(def, null, 2));
      setMermaid(await getFlowMermaid(flow.id));
    } catch (e) {
      setNotice(`Could not load definition: ${(e as Error).message}`);
    }
  };

  if (flows.error) {
    return (
      <Panel title="StepFlow engine">
        <ErrorNote error={flows.error} />
        <p className="muted">
          The workflow engine is not reachable. Start StepFlow Builder from <code>C:\source\stepflow-builder</code> and reload this page.
        </p>
        <p>
          <a href={BUILDER_URL} target="_blank" rel="noreferrer">Open StepFlow Builder ↗</a>
        </p>
      </Panel>
    );
  }

  return (
    <div className="stack">
      <div className="page-head" style={{ margin: 0 }}>
        <p className="muted" style={{ margin: 0 }}>Amazon States Language flows served by the StepFlow engine.</p>
        <a className="btn btn-sm" href={BUILDER_URL} target="_blank" rel="noreferrer">Open builder ↗</a>
      </div>

      {notice && <div className="banner">{notice}</div>}

      {flows.isLoading ? (
        <Loading />
      ) : !flows.data?.length ? (
        <Empty>No flows registered in the engine yet.</Empty>
      ) : (
        <div className="card-grid">
          {flows.data.map(f => (
            <div className="card" key={f.id}>
              <div className="card-title">{f.name}</div>
              <div className="card-desc">{f.description || 'No description.'}</div>
              <div className="card-meta">
                <span className="chip mono">{f.id}</span>
                {f.updatedAt && <span className="chip">{timeAgo(f.updatedAt)}</span>}
              </div>
              <div className="form-row">
                <button className="btn btn-primary btn-sm" disabled={run.isPending} onClick={() => run.mutate(f.id)}>Run</button>
                <button className="btn btn-sm" onClick={() => openDetail(f)}>Details</button>
              </div>
            </div>
          ))}
        </div>
      )}

      {selected && (
        <Panel
          title={`Flow: ${selected.name}`}
          actions={<button className="btn btn-sm" onClick={() => setSelected(null)}>Close</button>}
        >
          {mermaid && (
            <>
              <div className="section-title">Mermaid</div>
              <pre>{mermaid}</pre>
            </>
          )}
          {definition && (
            <>
              <div className="section-title">Definition</div>
              <pre>{definition}</pre>
            </>
          )}
        </Panel>
      )}

      <Panel title={`Executions${executions.data ? ` (${executions.data.length})` : ''}`}>
        {executions.isLoading ? (
          <Loading />
        ) : executions.error ? (
          <ErrorNote error={executions.error} />
        ) : !executions.data?.length ? (
          <Empty>No executions yet.</Empty>
        ) : (
          <table>
            <thead>
              <tr><th>Execution</th><th>Flow</th><th>Status</th><th>Current state</th><th>Started</th><th /></tr>
            </thead>
            <tbody>
              {executions.data.map(x => (
                <tr key={x.executionId}>
                  <td className="mono">{x.executionId.slice(0, 12)}…</td>
                  <td>{x.stateMachineName}</td>
                  <td><StatusBadge state={x.status} /></td>
                  <td>{x.currentState || '-'}</td>
                  <td>{timeAgo(x.startedAt)}</td>
                  <td>
                    {(x.status === 'Running' || x.status === 'InFlight' || x.status === 'Started') && (
                      <button className="btn btn-danger btn-sm" disabled={stop.isPending} onClick={() => stop.mutate(x.executionId)}>
                        Stop
                      </button>
                    )}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </Panel>
    </div>
  );
}