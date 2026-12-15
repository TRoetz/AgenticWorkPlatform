import { useEffect, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { createPlaybookFile, getPlaybook, getPlaybookFile, savePlaybookFile } from '../api/client';
import { Empty, ErrorNote, Loading, Panel } from '../ui';

const kb = (bytes: number) => (bytes >= 1024 ? `${(bytes / 1024).toFixed(1)} KB` : `${bytes} B`);

export default function PlaybookPage() {
  const queryClient = useQueryClient();
  const playbook = useQuery({ queryKey: ['playbook'], queryFn: getPlaybook });
  const [selected, setSelected] = useState<string | null>(null);
  const [newPath, setNewPath] = useState('');
  const [pathError, setPathError] = useState<string | null>(null);

  const create = useMutation({
    mutationFn: () => createPlaybookFile(newPath.trim(), `# ${newPath.trim().split('/').pop()?.replace(/\.md$/i, '') ?? 'New file'}\n\n`),
    onSuccess: result => {
      setNewPath('');
      setPathError(null);
      queryClient.invalidateQueries({ queryKey: ['playbook'] });
      setSelected(result.path);
    },
    onError: e => alert((e as Error).message),
  });

  const submitNewFile = () => {
    const path = newPath.trim();
    if (!path.endsWith('.md')) {
      setPathError('Path must end in .md, e.g. "Volume 2 - Application Engineering/9. Notes.md".');
      return;
    }
    setPathError(null);
    create.mutate();
  };

  return (
    <div className="split-layout">
      <Panel title="Playbook volumes" className="split-left">
        {playbook.isLoading ? (
          <Loading />
        ) : playbook.error ? (
          <ErrorNote error={playbook.error} />
        ) : !playbook.data?.volumes.length ? (
          <Empty>{playbook.data?.root ? 'The playbook package has no manifest volumes.' : 'No playbook package is configured. Set Playbook:Root or place playbook/ above the host directory.'}</Empty>
        ) : (
          playbook.data.volumes.map(volume => (
            <div key={volume.name} className="playbook-volume">
              <div className="section-title">{volume.name}</div>
              <ul className="playbook-files">
                {volume.files.map(file => (
                  <li key={file.path}>
                    <button
                      className={`playbook-file${selected === file.path ? ' selected' : ''}`}
                      onClick={() => setSelected(file.path)}
                      title={file.path}
                    >
                      <span>{file.title}</span>
                      <span className="muted">{kb(file.bytes)}</span>
                    </button>
                  </li>
                ))}
                {!volume.files.length && <li className="muted">No files.</li>}
              </ul>
            </div>
          ))
        )}
        {playbook.data?.root && (
          <>
          <div className="repeat-row" style={{ marginTop: '0.8rem' }}>
            <input
              placeholder="New file path, e.g. Volume 2 - Application Engineering/9. Notes.md"
              value={newPath}
              onChange={e => { setNewPath(e.target.value); setPathError(null); }}
            />
            <button className="btn btn-sm" onClick={submitNewFile} disabled={create.isPending}>
              New file
            </button>
          </div>
          {pathError && <div className="error-note" style={{ marginTop: '0.4rem' }}>{pathError}</div>}
          </>
        )}
      </Panel>
      <Panel title={selected ?? 'Playbook editor'} className="split-right">
        {selected ? <FileEditor path={selected} /> : <Empty>Select a file to read or edit it.</Empty>}
      </Panel>
    </div>
  );
}

function FileEditor({ path }: { path: string }) {
  const queryClient = useQueryClient();
  const file = useQuery({ queryKey: ['playbook-file', path], queryFn: () => getPlaybookFile(path) });
  const [draft, setDraft] = useState<string | null>(null);

  useEffect(() => {
    setDraft(null);
  }, [path]);

  const save = useMutation({
    mutationFn: () => savePlaybookFile(path, draft ?? ''),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ['playbook-file', path] });
      queryClient.invalidateQueries({ queryKey: ['playbook'] });
      setDraft(null);
    },
    onError: e => alert((e as Error).message),
  });

  if (file.isLoading) return <Loading />;
  if (file.error) return <ErrorNote error={file.error} />;
  if (!file.data) return <Loading />;
  const content = draft ?? file.data.content;
  const dirty = content !== file.data.content;

  return (
    <div>
      <textarea className="playbook-editor" value={content} onChange={e => setDraft(e.target.value)} spellCheck={false} />
      <div className="editor-footer">
        <span className="muted">{dirty ? 'Unsaved changes — save to publish to the agents.' : 'Saved.'}</span>
        <button className="btn btn-primary btn-sm" onClick={() => save.mutate()} disabled={save.isPending || !dirty}>
          Save
        </button>
      </div>
    </div>
  );
}