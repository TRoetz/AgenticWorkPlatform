import { useState } from 'react';
import { BrowserRouter, NavLink, Route, Routes, useLocation } from 'react-router-dom';
import { QueryClient, QueryClientProvider, useQuery } from '@tanstack/react-query';
import { listProjects } from './api/client';
import AgentsPage from './pages/Agents';
import PlaybookPage from './pages/Playbook';
import ApprovalsPage from './pages/Approvals';
import DashboardPage from './pages/Dashboard';
import EvidencePage from './pages/Evidence';
import PlanningPage from './pages/Planning';
import PlanningSessionPage from './pages/PlanningSession';
import ProjectDetailPage from './pages/ProjectDetail';
import ProjectsPage from './pages/Projects';
import WorkItemPage from './pages/WorkItem';
import WorkflowsPage from './pages/Workflows';
import AdministrationPage from './pages/Administration';
import './App.css';

const queryClient = new QueryClient({
  defaultOptions: { queries: { staleTime: 2000, refetchInterval: 2000, retry: 1 } },
});

const ICONS: Record<string, string> = {
  dashboard: 'M3 3h7v7H3z M14 3h7v7h-7z M3 14h7v7H3z M14 14h7v7h-7z',
  folder: 'M22 19a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h5l2 3h9a2 2 0 0 1 2 2z',
  agents: 'M16 21v-2a4 4 0 0 0-4-4H6a4 4 0 0 0-4 4v2 M9 11a4 4 0 1 0 0-8 4 4 0 0 0 0 8 M22 21v-2a4 4 0 0 0-3-3.87 M16 3.13a4 4 0 0 1 0 7.75',
  approvals: 'M12 22s8-4 8-10V5l-8-3-8 3v7c0 6 8 10 8 10z M9 12l2 2 4-4',
  evidence: 'M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8z M14 2v6h6 M16 13H8 M16 17H8',
  workflows: 'M3 3h6v6H3z M15 15h6v6h-6z M9 6h6a3 3 0 0 1 3 3v6',
  planning: 'M9 5H7a2 2 0 0 0-2 2v12a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V7a2 2 0 0 0-2-2h-2M9 5a2 2 0 0 0 2 2h2a2 2 0 0 0 2-2M9 5a2 2 0 0 1 2-2h2a2 2 0 0 1 2 2M9 13h6M9 17h4',
  playbook: 'M4 19.5A2.5 2.5 0 0 1 6.5 17H20 M6.5 2H20v20H6.5A2.5 2.5 0 0 1 4 19.5v-15A2.5 2.5 0 0 1 6.5 2z',
  administration: 'M12 15a3 3 0 1 0 0-6 3 3 0 0 0 0 6z M19.4 15a1.65 1.65 0 0 0 .33 1.82l.06.06a2 2 0 0 1 0 2.83 2 2 0 0 1-2.83 0l-.06-.06a1.65 1.65 0 0 0-1.82-.33 1.65 1.65 0 0 0-1 1.51V21a2 2 0 0 1-2 2 2 2 0 0 1-2-2v-.09A1.65 1.65 0 0 0 9 19.4a1.65 1.65 0 0 0-1.82.33l-.06.06a2 2 0 0 1-2.83 0 2 2 0 0 1 0-2.83l.06-.06a1.65 1.65 0 0 0 .33-1.82 1.65 1.65 0 0 0-1.51-1H3a2 2 0 0 1-2-2 2 2 0 0 1 2-2h.09A1.65 1.65 0 0 0 4.6 9a1.65 1.65 0 0 0-.33-1.82l-.06-.06a2 2 0 0 1 0-2.83 2 2 0 0 1 2.83 0l.06.06a1.65 1.65 0 0 0 1.82.33H9a1.65 1.65 0 0 0 1-1.51V3a2 2 0 0 1 2-2 2 2 0 0 1 2 2v.09a1.65 1.65 0 0 0 1 1.51 1.65 1.65 0 0 0 1.82-.33l.06-.06a2 2 0 0 1 2.83 0 2 2 0 0 1 0 2.83l-.06.06a1.65 1.65 0 0 0-.33 1.82V9a1.65 1.65 0 0 0 1.51 1H21a2 2 0 0 1 2 2 2 2 0 0 1-2 2h-.09a1.65 1.65 0 0 0-1.51 1z',
};

function Icon({ name }: { name: string }) {
  return (
    <svg viewBox="0 0 24 24" width="16" height="16" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
      <path d={ICONS[name]} />
    </svg>
  );
}

function Sidebar() {
  const { data: projects } = useQuery({ queryKey: ['projects'], queryFn: listProjects });
  return (
    <aside className="sidebar">
      <div className="brand">
        <div className="brand-logo">
          <svg viewBox="0 0 24 24" width="16" height="16" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinejoin="round" aria-hidden="true">
            <path d="M12 2l8 4.5v9L12 20l-8-4.5v-9z M12 11l8-4.5 M12 11v9 M12 11L4 6.5" />
          </svg>
        </div>
        <div>
          <div className="brand-name">Agent Work Platform</div>
          <div className="brand-sub">governed agent operations</div>
        </div>
      </div>
      <nav className="nav">
        <NavLink to="/" end><Icon name="dashboard" /> Dashboard</NavLink>
        <NavLink to="/projects"><Icon name="folder" /> Projects</NavLink>
        <NavLink to="/planning"><Icon name="planning" /> Planning</NavLink>
        <NavLink to="/agents"><Icon name="agents" /> Agents</NavLink>
        <NavLink to="/playbook"><Icon name="playbook" /> Playbook</NavLink>
        <NavLink to="/approvals"><Icon name="approvals" /> Approvals</NavLink>
        <NavLink to="/evidence"><Icon name="evidence" /> Evidence</NavLink>
        <NavLink to="/workflows"><Icon name="workflows" /> Workflows</NavLink>
        <NavLink to="/administration"><Icon name="administration" /> Administration</NavLink>
      </nav>
      <div className="sidebar-section">
        <h4>Projects {projects?.length ? <span className="count">{projects.length}</span> : null}</h4>
        {projects?.map(p => (
          <NavLink key={p.id} to={`/projects/${p.id}`} className="project-link" title={p.description}>
            {p.name}
          </NavLink>
        ))}
        {!projects?.length && <div className="sidebar-empty">No projects yet.</div>}
      </div>
      <IdentityFooter />
    </aside>
  );
}

function IdentityFooter() {
  const [actorId, setActorId] = useState(localStorage.getItem('awp.actorId') || 'portal-user');
  const [tenantId, setTenantId] = useState(localStorage.getItem('awp.tenantId') || 'default');
  const save = () => {
    localStorage.setItem('awp.actorId', actorId);
    localStorage.setItem('awp.tenantId', tenantId);
    window.location.reload();
  };
  return (
    <div className="sidebar-footer">
      <div className="identity-row">
        <label htmlFor="actor-id">Actor</label>
        <input id="actor-id" value={actorId} onChange={e => setActorId(e.target.value)} />
      </div>
      <div className="identity-row">
        <label htmlFor="tenant-id">Tenant</label>
        <input id="tenant-id" value={tenantId} onChange={e => setTenantId(e.target.value)} />
      </div>
      <button className="btn btn-sm" onClick={save}>Save identity</button>
    </div>
  );
}

const TITLES: Array<[RegExp, string]> = [
  [/^\/$/, 'Dashboard'],
  [/^\/projects\/[^/]+$/, 'Project'],
  [/^\/projects/, 'Projects'],
  [/^\/planning\/[^/]+$/, 'Planning session'],
  [/^\/planning/, 'Planning'],
  [/^\/work-items\//, 'Work item'],
  [/^\/agents/, 'Agents'],
  [/^\/playbook/, 'Playbook'],
  [/^\/approvals/, 'Approvals'],
  [/^\/evidence/, 'Evidence'],
  [/^\/workflows/, 'Workflows'],
  [/^\/administration/, 'Administration'],
];

function TopBar() {
  const { pathname } = useLocation();
  const title = TITLES.find(([re]) => re.test(pathname))?.[1] ?? 'Agent Work Platform';
  const actor = localStorage.getItem('awp.actorId') || 'portal-user';
  return (
    <header className="topbar">
      <h1>{title}</h1>
      <div className="topbar-right">
        <span className="chip" title="Actor identity sent with API calls">actor: {actor}</span>
      </div>
    </header>
  );
}

function Shell() {
  return (
    <div className="shell">
      <Sidebar />
      <div className="main">
        <TopBar />
        <main className="content">
          <Routes>
            <Route path="/" element={<DashboardPage />} />
            <Route path="/projects" element={<ProjectsPage />} />
            <Route path="/projects/:id" element={<ProjectDetailPage />} />
            <Route path="/planning" element={<PlanningPage />} />
            <Route path="/planning/:id" element={<PlanningSessionPage />} />
            <Route path="/work-items/:id" element={<WorkItemPage />} />
            <Route path="/agents" element={<AgentsPage />} />
            <Route path="/playbook" element={<PlaybookPage />} />
            <Route path="/approvals" element={<ApprovalsPage />} />
            <Route path="/evidence" element={<EvidencePage />} />
            <Route path="/workflows" element={<WorkflowsPage />} />
            <Route path="/administration" element={<AdministrationPage />} />
          </Routes>
        </main>
      </div>
    </div>
  );
}

export default function App() {
  return (
    <QueryClientProvider client={queryClient}>
      <BrowserRouter>
        <Shell />
      </BrowserRouter>
    </QueryClientProvider>
  );
}