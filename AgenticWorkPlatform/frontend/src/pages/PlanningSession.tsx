import { useState } from 'react';
import { Link, useParams } from 'react-router-dom';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  finalizePlanningSession,
  getPlanningProjectOptions,
  getPlanningSession,
  planningArtifactUrl,
  planningAttachmentUrl,
  planningTurn,
  setPlanningSessionProject,
  uploadPlanningAttachment,
  type PlanningItem,
  type PlanningProposal,
  type PlanningTurnRequest,
} from '../api/client';
import { Empty, ErrorNote, Loading, Panel, StatusBadge, timeAgo } from '../ui';

const STAGE_NAMES = [
  'Problem & success criteria',
  'Constraints & tech boundaries',
  'Core flows & edge cases',
  'Architecture & build plan',
  'Gherkin synthesis',
];

const IMAGE_TYPES = 'image/png,image/jpeg,image/jpg,image/webp,image/gif';

export default function PlanningSessionPage() {
  const { id } = useParams<{ id: string }>();
  const queryClient = useQueryClient();
  const session = useQuery({ queryKey: ['planning-session', id], queryFn: () => getPlanningSession(id!), enabled: !!id });
  const [notice, setNotice] = useState<string | null>(null);

  const invalidate = () => {
    queryClient.invalidateQueries({ queryKey: ['planning-session', id] });
    queryClient.invalidateQueries({ queryKey: ['planning-sessions'] });
  };

  const options = useQuery({ queryKey: ['planning-project-options'], queryFn: getPlanningProjectOptions });
  const tagProject = useMutation({
    mutationFn: (vars: { projectId: string | null; projectSource: string | null }) => setPlanningSessionProject(id!, vars),
    onMutate: () => setNotice(null),
    onSuccess: invalidate,
    onError: e => setNotice((e as Error).message),
  });

  const turn = useMutation({
    mutationFn: (body: PlanningTurnRequest) => planningTurn(id!, body),
    onMutate: () => setNotice(null),
    onSuccess: invalidate,
    onError: e => setNotice((e as Error).message),
  });
  const finalize = useMutation({
    mutationFn: () => finalizePlanningSession(id!),
    onMutate: () => setNotice(null),
    onSuccess: invalidate,
    onError: e => setNotice((e as Error).message),
  });
  const upload = useMutation({
    mutationFn: (vars: { file: File; caption: string }) => uploadPlanningAttachment(id!, vars.file, vars.caption),
    onMutate: () => setNotice(null),
    onSuccess: invalidate,
    onError: e => setNotice((e as Error).message),
  });

  if (session.error) return <ErrorNote error={session.error} />;
  if (session.isLoading || !session.data) return <Loading />;
  const s = session.data;
  const frozen = s.status === 'finalized';

  return (
    <div>
      <div className="page-head">
        <div>
          <h2>{s.title}</h2>
          <p className="muted mono" style={{ margin: '0.2rem 0 0' }}>
            <Link to="/planning">← planning</Link> · {s.id}
          </p>
        </div>
        <div className="form-row">
          <StatusBadge state={s.status} />
          <span className="chip">detail: {s.detail}</span>
          <select
            aria-label="Project"
            value={s.projectId ?? ''}
            disabled={tagProject.isPending}
            onChange={e => {
              const selected = options.data?.items.find(o => o.id === e.target.value);
              tagProject.mutate({ projectId: e.target.value || null, projectSource: selected?.source ?? null });
            }}
          >
            <option value="">No project</option>
            {options.data?.items.map(o => <option key={o.id} value={o.id}>{o.name}</option>)}
          </select>
          <button
            className="btn btn-primary btn-sm"
            onClick={() => finalize.mutate()}
            disabled={finalize.isPending || frozen}
          >
            Finalize
          </button>
        </div>
      </div>

      {notice && <div className="error-note" style={{ marginBottom: '1rem' }}>{notice}</div>}

      <ol className="stage-rail">
        {STAGE_NAMES.map((name, i) => {
          const n = i + 1;
          const done = frozen || n < s.stage;
          const current = !frozen && n === s.stage;
          return (
            <li key={n} className={`stage-step${done ? ' done' : ''}${current ? ' current' : ''}`}>
              <span className="stage-num">{n}</span>
              <span>{name}</span>
            </li>
          );
        })}
      </ol>

      <div className="detail-grid">
        <div className="stack">
          <Panel title="Proposals">
            {s.proposals.length ? (
              s.proposals.map(p => (
                <ProposalCard
                  key={p.id}
                  proposal={p}
                  disabled={frozen}
                  busy={turn.isPending}
                  onTurn={body => turn.mutate(body)}
                />
              ))
            ) : s.turns.length === 0 && s.status === 'active' ? (
              <Empty>
                Session not started yet.{' '}
                <button className="btn btn-primary btn-sm" onClick={() => turn.mutate({ op: 'start' })} disabled={turn.isPending}>
                  Start
                </button>
              </Empty>
            ) : (
              <Empty>No proposals yet.</Empty>
            )}
          </Panel>

          <Panel title="Transcript">
            {s.turns.length ? (
              <ul className="timeline">
                {s.turns.map(t => (
                  <li key={t.id} className={t.actor === 'ai' ? 't-running' : 't-success'}>
                    <div className="t-head">
                      <strong>{t.actor === 'ai' ? 'AI' : 'You'} · {t.op}</strong>
                      {t.itemId && <span className="chip">item {t.itemId}</span>}
                    </div>
                    {t.text && <div className="t-sub">{t.text}</div>}
                    <div className="t-time" title={new Date(t.createdAt).toLocaleString()}>{timeAgo(t.createdAt)}</div>
                  </li>
                ))}
              </ul>
            ) : (
              <Empty>No turns yet.</Empty>
            )}
          </Panel>
        </div>

        <div className="detail-side">
          <Panel title="Session">
            <dl className="kv">
              <dt>Detail</dt><dd>{s.detail}</dd>
              <dt>Stage</dt><dd>{s.stage} — {s.stageName}</dd>
              <dt>Status</dt><dd>{s.status}</dd>
              <dt>Created</dt><dd>{new Date(s.createdAt).toLocaleString()}</dd>
              <dt>Updated</dt><dd>{timeAgo(s.updatedAt)}</dd>
            </dl>
          </Panel>

          <Panel title="Attachments">
            {s.attachments.length ? (
              <ul className="attach-list">
                {s.attachments.map(a => (
                  <li key={a.name}>
                    <a href={planningAttachmentUrl(s.id, a.name)} target="_blank" rel="noreferrer">{a.name}</a>
                    {a.caption && <span className="muted"> — {a.caption}</span>}
                    <span className="muted"> · {(a.size / 1024).toFixed(0)} KiB</span>
                  </li>
                ))}
              </ul>
            ) : (
              <Empty>No attachments.</Empty>
            )}
            <AttachmentUpload busy={upload.isPending} onUpload={(file, caption) => upload.mutate({ file, caption })} />
          </Panel>

          <Panel title="Artifacts">
            {s.artifacts.length ? (
              <ul className="attach-list">
                {s.artifacts.map(a => (
                  <li key={a.name}>
                    <a href={planningArtifactUrl(s.id, a.name)} target="_blank" rel="noreferrer">{a.name}</a>
                    <span className="muted"> · {a.mediaType}</span>
                  </li>
                ))}
              </ul>
            ) : (
              <Empty>Artifacts (feature file + architecture plan) appear after finalize.</Empty>
            )}
          </Panel>
        </div>
      </div>
    </div>
  );
}

function ProposalCard({
  proposal,
  disabled,
  busy,
  onTurn,
}: {
  proposal: PlanningProposal;
  disabled: boolean;
  busy: boolean;
  onTurn: (body: PlanningTurnRequest) => void;
}) {
  const [mode, setMode] = useState<'none' | 'revise' | 'explain'>('none');
  const [reviseItemId, setReviseItemId] = useState<string | null>(null);
  const [text, setText] = useState('');

  const openRevise = (itemId: string | null) => {
    setMode('revise');
    setReviseItemId(itemId ?? proposal.items[0]?.id ?? null);
    setText('');
  };
  const openExplain = () => {
    setMode('explain');
    setText('');
  };
  const closeCompose = () => {
    setMode('none');
    setReviseItemId(null);
    setText('');
  };
  const submitCompose = () => {
    if (mode === 'revise' && reviseItemId) {
      onTurn({ op: 'revise', itemId: reviseItemId, text });
    } else if (mode === 'explain') {
      onTurn({ op: 'explain', text, proposalId: proposal.id });
    }
    closeCompose();
  };

  return (
    <div className="proposal-card">
      <div className="proposal-head">
        <span className="chip">stage {proposal.stage}</span>
        {proposal.recommendAdvance && <span className="chip">recommends advance</span>}
        <div className="form-row">
          <button
            className="btn btn-success btn-sm"
            disabled={disabled || busy}
            onClick={() => onTurn({ op: 'accept', proposalId: proposal.id })}
          >
            Accept
          </button>
          <button className="btn btn-sm" disabled={disabled || busy} onClick={() => openRevise(null)}>Revise</button>
          <button className="btn btn-sm" disabled={disabled || busy} onClick={openExplain}>Explain</button>
          <button className="btn btn-sm" disabled={disabled || busy} onClick={() => onTurn({ op: 'back' })}>Back</button>
        </div>
      </div>

      {proposal.items.map(item => (
        <ProposalItemRow
          key={item.id}
          item={item}
          disabled={disabled || busy}
          onRevise={() => openRevise(item.id)}
          onBack={() => onTurn({ op: 'back', itemId: item.id })}
        />
      ))}

      {proposal.questions.length > 0 && (
        <div className="proposal-questions">
          <strong>Questions</strong>
          <ul>
            {proposal.questions.map((q, i) => <li key={i}>{q}</li>)}
          </ul>
        </div>
      )}

      {mode !== 'none' && (
        <div className="proposal-compose">
          <label htmlFor={`compose-${proposal.id}`}>
            {mode === 'revise' ? 'Revised body' : 'Guidance for the AI (it re-proposes after reading this)'}
          </label>
          {mode === 'revise' && proposal.items.length > 1 && (
            <select
              id={`compose-${proposal.id}`}
              value={reviseItemId ?? ''}
              onChange={e => setReviseItemId(e.target.value || null)}
            >
              {proposal.items.map(it => (
                <option key={it.id} value={it.id}>{it.title}</option>
              ))}
            </select>
          )}
          <textarea
            value={text}
            onChange={e => setText(e.target.value)}
            aria-label={mode === 'revise' ? 'Revised body' : 'Guidance for the AI'}
          />
          <div className="form-actions">
            <button className="btn btn-primary btn-sm" disabled={busy || !text.trim()} onClick={submitCompose}>
              {mode === 'revise' ? 'Send revision' : 'Send explanation'}
            </button>
            <button className="btn btn-sm" onClick={closeCompose} disabled={busy}>Cancel</button>
          </div>
        </div>
      )}
    </div>
  );
}

function ProposalItemRow({
  item,
  disabled,
  onRevise,
  onBack,
}: {
  item: PlanningItem;
  disabled: boolean;
  onRevise: () => void;
  onBack: () => void;
}) {
  return (
    <div className="proposal-item">
      <div className="proposal-item-head">
        <span className="chip">{item.kind}</span>
        <strong>{item.title}</strong>
        <StatusBadge state={item.status} />
        <div className="form-row">
          <button className="btn btn-sm" disabled={disabled} onClick={onRevise}>Revise</button>
          <button className="btn btn-sm" disabled={disabled} onClick={onBack}>Back</button>
        </div>
      </div>
      <pre className="item-body">{item.body}</pre>
    </div>
  );
}

function AttachmentUpload({
  busy,
  onUpload,
}: {
  busy: boolean;
  onUpload: (file: File, caption: string) => void;
}) {
  const [file, setFile] = useState<File | null>(null);
  const [caption, setCaption] = useState('');
  const [resetKey, setResetKey] = useState(0);

  return (
    <div className="attach-upload">
      <input
        key={resetKey}
        type="file"
        accept={IMAGE_TYPES}
        onChange={e => setFile(e.target.files?.[0] ?? null)}
      />
      <input placeholder="Caption" value={caption} onChange={e => setCaption(e.target.value)} />
      <button
        className="btn btn-sm"
        disabled={busy || !file}
        onClick={() => {
          if (!file) return;
          onUpload(file, caption);
          setFile(null);
          setCaption('');
          setResetKey(k => k + 1);
        }}
      >
        Upload
      </button>
    </div>
  );
}