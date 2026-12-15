import type { ReactNode } from 'react';

export function badgeClass(state: string): string {
  switch (state) {
    case 'Completed':
    case 'Accepted':
    case 'accepted':
    case 'Approved':
    case 'Succeeded':
    case 'complete':
    case 'finalized':
      return 'badge-success';
    case 'Failed':
    case 'Rejected':
    case 'Faulted':
    case 'Aborted':
      return 'badge-error';
    case 'Running':
    case 'Active':
    case 'active':
      return 'badge-running';
    case 'Cancelled':
    case 'Retired':
    case 'Deprecated':
    case 'Skipped':
      return 'badge-muted';
    default:
      return 'badge-warning';
  }
}

export function StatusBadge({ state }: { state: string }) {
  return <span className={`badge ${badgeClass(state)}`}>{state}</span>;
}

export function timeAgo(iso: string): string {
  const t = new Date(iso).getTime();
  if (Number.isNaN(t)) return iso;
  const delta = Date.now() - t;
  const future = delta < 0;
  const s = Math.max(1, Math.round(Math.abs(delta) / 1000));
  const m = Math.round(s / 60);
  const h = Math.round(m / 60);
  const d = Math.round(h / 24);
  const fmt = (v: number, unit: string) => (future ? `in ${v}${unit}` : `${v}${unit} ago`);
  if (s < 60) return fmt(s, 's');
  if (m < 60) return fmt(m, 'm');
  if (h < 24) return fmt(h, 'h');
  return fmt(d, 'd');
}

export function Panel({
  title,
  actions,
  children,
  className,
}: {
  title?: ReactNode;
  actions?: ReactNode;
  children: ReactNode;
  className?: string;
}) {
  return (
    <section className={`panel ${className ?? ''}`}>
      {(title || actions) && (
        <header className="panel-header">
          <h2>{title}</h2>
          {actions && <div className="panel-actions">{actions}</div>}
        </header>
      )}
      <div className="panel-body">{children}</div>
    </section>
  );
}

export function Empty({ children }: { children: ReactNode }) {
  return <div className="empty">{children}</div>;
}

export function ErrorNote({ error }: { error: unknown }) {
  return <div className="error-note">{error instanceof Error ? error.message : String(error)}</div>;
}

export function Loading({ label = 'Loading…' }: { label?: string }) {
  return <div className="empty">{label}</div>;
}