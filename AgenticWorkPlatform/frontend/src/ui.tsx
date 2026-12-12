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
  const s = Math.max(1, Math.round((Date.now() - t) / 1000));
  if (s < 60) return `${s}s ago`;
  const m = Math.round(s / 60);
  if (m < 60) return `${m}m ago`;
  const h = Math.round(m / 60);
  if (h < 24) return `${h}h ago`;
  return `${Math.round(h / 24)}d ago`;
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