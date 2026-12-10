const BASE = '/api/v1';

export class ApiError extends Error {
  status: number;
  title: string;
  detail?: string;
  
  constructor(status: number, title: string, detail?: string) {
    super(detail || title);
    this.status = status;
    this.title = title;
    this.detail = detail;
  }
}

async function request<T>(path: string, init?: RequestInit): Promise<T> {
  const actorId = localStorage.getItem('awp.actorId') || 'portal-user';
  const tenantId = localStorage.getItem('awp.tenantId') || 'default';
  const token = localStorage.getItem('awp.token');

  const headers: Record<string, string> = {
    'Content-Type': 'application/json',
    'X-Actor-Id': actorId,
    'X-Tenant-Id': tenantId,
    ...(init?.headers as Record<string, string>),
  };

  if (token) {
    headers['Authorization'] = `Bearer ${token}`;
  }

  const res = await fetch(`${BASE}${path}`, { ...init, headers });

  if (!res.ok) {
    let title = res.statusText;
    let detail: string | undefined;
    try {
      const body = await res.json();
      title = body.title || title;
      detail = body.detail;
    } catch {}
    throw new ApiError(res.status, title, detail);
  }

  if (res.status === 204) return undefined as T;
  return res.json();
}

export interface ProjectAgentConfig {
  profileName: string;
  version: string;
  systemPrompt?: string;
}

export interface ProjectPackage {
  id: string;
  objective: string;
  agentProfile: string;
  dependsOn?: string[];
  acceptSkippedPredecessor?: boolean;
}

export interface ProjectPlanTemplate {
  packages: ProjectPackage[];
  maxParallelism: number;
  requiredDeliverables?: string[];
}

export interface ProjectDto {
  id: string;
  tenantId: string;
  name: string;
  description: string;
  agents: ProjectAgentConfig[];
  plan: ProjectPlanTemplate;
  maxTokens: number;
  maxCost: number;
  maxToolCalls: number;
  acceptanceCriteria: string[];
  createdAt: string;
  version: number;
}

export interface WorkItemDto {
  id: string;
  title: string;
  state: string;
  version: number;
  correlationId: string;
}

export interface RunStatus {
  state: string;
  outcome?: string;
  waitingFor?: string;
  detail?: string;
}

export interface ProjectDashboard {
  projectId: string;
  total: number;
  byState: Record<string, number>;
  workItems: WorkItemDto[];
}

export async function getProjectDashboard(projectId: string): Promise<ProjectDashboard> {
  return request(`/projects/${projectId}/dashboard`);
}

export async function listProjects(): Promise<ProjectDto[]> {
  return request('/projects');
}

export async function getProject(id: string): Promise<ProjectDto> {
  return request(`/projects/${id}`);
}

export async function createProject(body: Omit<ProjectDto, 'id' | 'createdAt' | 'version'>): Promise<ProjectDto> {
  return request('/projects', { method: 'POST', body: JSON.stringify(body) });
}

export async function updateProject(id: string, body: Omit<ProjectDto, 'id' | 'createdAt' | 'version'>, version: number): Promise<ProjectDto> {
  return request(`/projects/${id}`, {
    method: 'PUT',
    headers: { 'If-Match': `"${version}"` },
    body: JSON.stringify(body),
  });
}

export async function orchestrateProject(id: string): Promise<{ workItem: WorkItemDto; run: RunStatus }> {
  return request(`/projects/${id}/orchestrate`, { method: 'POST' });
}

export async function getWorkItem(id: string): Promise<WorkItemDto> {
  return request(`/work-items/${id}`);
}

export interface TimelineEntry {
  workItemId: string;
  from: string;
  to: string;
  trigger: string;
  actorId: string;
  at: string;
  reason?: string | null;
}

export async function getTimeline(id: string): Promise<TimelineEntry[]> {
  return request(`/work-items/${id}/timeline`);
}

export async function getRunStatus(id: string): Promise<RunStatus> {
  return request(`/work-items/${id}/orchestration`);
}

export interface ApprovalSummary {
  id: string;
  type: string;
  actionType: string;
  targetResource: string;
  payloadHash: string;
  policyReason?: string | null;
  eligibleApprovers: string[];
  expiresAt: string;
  status: string;
  version: number;
}

export async function getApproval(id: string): Promise<ApprovalSummary> {
  return request(`/work-items/${id}/orchestration/approval`);
}

export async function resolveApproval(
  id: string,
  decision: 'Approved' | 'Rejected',
  approvalVersion: number,
  comment?: string,
  etag?: string
): Promise<any> {
  const headers: Record<string, string> = {};
  if (etag) headers['If-Match'] = etag;
  return request(`/work-items/${id}/orchestration/approval/resolve`, {
    method: 'POST',
    headers,
    body: JSON.stringify({ decision, approvalVersion, comment }),
  });
}

export function deliverableUrl(itemId: string, name: string): string {
  return `${BASE}/work-items/${itemId}/orchestration/deliverables/${encodeURIComponent(name)}`;
}