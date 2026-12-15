import { useState } from 'react';
import { Link, useNavigate, useSearchParams } from 'react-router-dom';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import {
  createPlanningSession,
  getPlanningProjectOptions,
  listPlanningSessions,
  uploadPlanningAttachment,
  type PlanningDetail,
} from '../api/client';
import { Empty, ErrorNote, Loading, StatusBadge, timeAgo } from '../ui';

const DETAILS: PlanningDetail[] = ['sketch', 'standard', 'deep'];
const IMAGE_TYPES = 'image/png,image/jpeg,image/jpg,image/webp,image/gif';

interface AttachmentDraft {
  file: File | null;
  caption: string;
}

export default function PlanningPage() {
  const [params, setParams] = useSearchParams();
  const showForm = params.get('new') === '1';
  const sessions = useQuery({ queryKey: ['planning-sessions'], queryFn: listPlanningSessions });
  const options = useQuery({ queryKey: ['planning-project-options'], queryFn: getPlanningProjectOptions });

  return (
    <div>
      <div className="page-head">
        <p className="muted">Discovery sessions: a rough idea becomes a verified Gherkin contract and build plan.</p>
        <button className="btn btn-primary" onClick={() => setParams({ new: '1' })}>+ New planning session</button>
      </div>
      {sessions.isLoading ? (
        <Loading />
      ) : sessions.error ? (
        <ErrorNote error={sessions.error} />
      ) : !sessions.data?.length ? (
        <Empty>No planning sessions yet. Start one to work an idea through the five-stage discovery loop.</Empty>
      ) : (
        <table>
          <thead>
            <tr>
              <th>Title</th>
              <th>Project</th>
              <th>Detail</th>
              <th>Stage</th>
              <th>Status</th>
              <th>Updated</th>
            </tr>
          </thead>
          <tbody>
            {sessions.data.map(s => (
              <tr key={s.id}>
                <td><Link to={`/planning/${s.id}`}>{s.title}</Link></td>
                <td className="muted">{options.data?.items.find(o => o.id === s.projectId)?.name ?? (s.projectId ? `${s.projectSource ?? 'project'}:${s.projectId}` : '—')}</td>
                <td>{s.detail}</td>
                <td>{s.stage}</td>
                <td><StatusBadge state={s.status} /></td>
                <td className="muted">{timeAgo(s.updatedAt)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
      {showForm && <PlanningForm onClose={() => setParams({})} />}
    </div>
  );
}

function PlanningForm({ onClose }: { onClose: () => void }) {
  const navigate = useNavigate();
  const queryClient = useQueryClient();
  const [title, setTitle] = useState('');
  const [detail, setDetail] = useState<PlanningDetail>('standard');
  const [problemStatement, setProblemStatement] = useState('');
  const [params] = useSearchParams();
  const [projectId, setProjectId] = useState(params.get('project') ?? '');
  const options = useQuery({ queryKey: ['planning-project-options'], queryFn: getPlanningProjectOptions });
  const [attachments, setAttachments] = useState<AttachmentDraft[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  const updateDraft = (i: number, patch: Partial<AttachmentDraft>) =>
    setAttachments(attachments.map((a, idx) => (idx === i ? { ...a, ...patch } : a)));

  const submit = async () => {
    if (attachments.some(a => !a.file)) {
      setError('Every attachment row needs an image file, or remove the row.');
      return;
    }
    setBusy(true);
    setError(null);
    try {
      const selected = options.data?.items.find(o => o.id === projectId);
      const session = await createPlanningSession({
        title,
        detail,
        problemStatement,
        projectId: projectId || null,
        projectSource: selected?.source ?? null,
      });
      for (const a of attachments) {
        await uploadPlanningAttachment(session.id, a.file!, a.caption);
      }
      queryClient.invalidateQueries({ queryKey: ['planning-sessions'] });
      onClose();
      navigate(`/planning/${session.id}`);
    } catch (e) {
      setError((e as Error).message);
    } finally {
      setBusy(false);
    }
  };

  return (
    <div className="modal-backdrop" onClick={onClose}>
      <div className="modal" onClick={e => e.stopPropagation()}>
        <h2>New planning session</h2>
        <div className="field">
          <label htmlFor="planning-title">Title</label>
          <input id="planning-title" value={title} onChange={e => setTitle(e.target.value)} />
        </div>
        <div className="field">
          <label htmlFor="planning-detail">Detail</label>
          <select id="planning-detail" value={detail} onChange={e => setDetail(e.target.value as PlanningDetail)}>
            {DETAILS.map(d => <option key={d} value={d}>{d}</option>)}
          </select>
        </div>
        <div className="field">
          <label htmlFor="planning-project">Project</label>
          <select id="planning-project" value={projectId} onChange={e => setProjectId(e.target.value)}>
            <option value="">No project</option>
            {options.data?.items.map(o => <option key={o.id} value={o.id}>{o.name}</option>)}
          </select>
          <p className="muted" style={{ margin: '0.3rem 0 0' }}>
            {options.data?.activeSource === 'windshift'
              ? 'Projects are Windshift workspaces (crew-connected edition).'
              : options.data && options.data.edition === 'crewConnected' && !options.data.windshiftConfigured
                ? 'Windshift is not configured yet - listing AWP projects.'
                : 'Projects are owned by this platform (standalone edition).'}
          </p>
        </div>
        <div className="field">
          <label htmlFor="planning-problem">Problem statement</label>
          <textarea id="planning-problem" value={problemStatement} onChange={e => setProblemStatement(e.target.value)} />
        </div>
        <div className="section-title">Image attachments</div>
        {attachments.map((a, i) => (
          <div className="repeat-row" key={i}>
            <input type="file" accept={IMAGE_TYPES} onChange={e => updateDraft(i, { file: e.target.files?.[0] ?? null })} />
            <input placeholder="Caption" value={a.caption} onChange={e => updateDraft(i, { caption: e.target.value })} />
            <button className="btn btn-sm" onClick={() => setAttachments(attachments.filter((_, idx) => idx !== i))}>Remove</button>
          </div>
        ))}
        <button className="btn btn-sm" onClick={() => setAttachments([...attachments, { file: null, caption: '' }])}>
          + Add image
        </button>
        {error && <div className="error-note" style={{ marginTop: '0.8rem' }}>{error}</div>}
        <div className="form-actions">
          <button className="btn btn-primary" onClick={submit} disabled={!title || busy}>
            {busy ? 'Creating…' : 'Create session'}
          </button>
          <button className="btn" onClick={onClose} disabled={busy}>Cancel</button>
        </div>
      </div>
    </div>
  );
}