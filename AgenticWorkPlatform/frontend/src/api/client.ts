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
  requiresApproval?: boolean;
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

export interface RunManifestItem {
  name: string;
  mediaType: string;
}

export interface RunStatus {
  outcome?: string;
  waitingFor?: string;
  detail?: string;
  manifest?: { items: RunManifestItem[] };
}

export interface OrchestrationStatus {
  workItem: WorkItemDto;
  run: RunStatus;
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

export async function orchestrateProject(id: string): Promise<OrchestrationStatus> {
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

export async function getRunStatus(id: string): Promise<OrchestrationStatus> {
  return request(`/work-items/${id}/orchestration`);
}

export async function acceptWorkItem(id: string, version: number): Promise<void> {
  await request(`/work-items/${id}/accept`, { method: 'POST', headers: { 'If-Match': `"${version}"` } });
}

export interface ApprovalSummary {
  id: string;
  type: string;
  actionType: string;
  targetResource: string;
  payloadHash: string;
  policyReason?: string | null;
  requesterId?: string;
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

/* Orchestrator gates: approvals raised by agent runs while a work item is suspended */
export interface OrchestrationGate {
  instanceId: string;
  etag: string;
  approval: ApprovalSummary;
}

export async function resumeOrchestration(instanceId: string): Promise<any> {
  return request(`/work-items/${instanceId}/orchestration/resume`, { method: 'POST' });
}

export async function listOrchestrationGates(): Promise<OrchestrationGate[]> {
  return request('/approvals/orchestration');
}

/* Autopilot grant: auto-resolves gated actions under the reserved autopilot identity */
export async function getAutopilot(): Promise<{ enabled: boolean }> {
  return request('/autopilot');
}

export async function setAutopilot(enabled: boolean): Promise<{ enabled: boolean }> {
  return request('/autopilot', { method: 'PUT', body: JSON.stringify({ enabled }) });
}

export function deliverableUrl(itemId: string, name: string): string {
  return `${BASE}/work-items/${itemId}/orchestration/deliverables/${encodeURIComponent(name)}`;
}

/* Work items across the tenant */
export async function listWorkItems(): Promise<WorkItemDto[]> {
  return request('/work-items');
}

/* Platform agent catalog */
export interface AgentCatalogEntry {
  id: string;
  name: string;
  description: string;
  version: string;
  owner: string;
  status: string;
  updatedAt: string;
}

export async function listAgents(): Promise<AgentCatalogEntry[]> {
  return request('/agents');
}

export async function setAgentStatus(id: string, status: string): Promise<void> {
  await request(`/agents/${id}/status`, { method: 'POST', body: JSON.stringify({ status }) });
}

/* Platform approvals */
export interface PlatformApproval {
  id: string;
  type: string;
  requesterId: string;
  actionType: string;
  targetResource: string;
  payloadHash: string;
  eligibleApprovers: string[];
  expiresAt: string;
  status: string;
  decision?: string | null;
  version: number;
}

export async function listApprovals(status?: string): Promise<PlatformApproval[]> {
  return request(`/approvals${status ? `?status=${encodeURIComponent(status)}` : ''}`);
}

export async function resolvePlatformApproval(
  id: string,
  decision: 'Approved' | 'Rejected',
  version: number,
  comment?: string
): Promise<void> {
  await request(`/approvals/${id}/resolve`, {
    method: 'POST',
    body: JSON.stringify({ decision, comment, version }),
  });
}

/* Evidence records */
export interface EvidenceSummary {
  id: string;
  type: string;
  sourceRef: string;
  contentHash: string;
  locator?: string | null;
  capturedAt: string;
  mediaType: string;
  artifactUri: string;
  length: number;
}

export async function listEvidence(): Promise<EvidenceSummary[]> {
  return request('/evidence');
}

export function evidenceUrl(id: string): string {
  return `${BASE}/evidence/${id}/content`;
}

/* StepFlow workflow engine, reached same-origin through the control-plane proxy (/stepflow/**) */
export interface StepFlowSummary {
  id: string;
  name: string;
  description?: string | null;
  createdAt?: string;
  updatedAt?: string;
}

export interface StepFlowExecution {
  executionId: string;
  stateMachineName: string;
  status: string;
  currentState?: string | null;
  startedAt: string;
  checkpointedAt: string;
}

const SF_BASE = '/stepflow';

async function sfRequest<T>(path: string, init?: RequestInit): Promise<T> {
  const request: RequestInit | undefined = init?.body
    ? { ...init, headers: { 'Content-Type': 'application/json', ...(init.headers as Record<string, string> | undefined) } }
    : init;
  const res = await fetch(`${SF_BASE}${path}`, request);
  if (!res.ok) {
    let detail = res.statusText;
    try {
      const body = await res.json();
      detail = body.error || body.title || detail;
    } catch {
      /* keep status text */
    }
    throw new Error(detail);
  }
  if (res.status === 204) return undefined as T;
  return res.json();
}

export async function listFlows(): Promise<StepFlowSummary[]> {
  return sfRequest('/api/flows');
}

export async function getFlowDefinition(id: string): Promise<unknown> {
  return sfRequest(`/api/flows/${encodeURIComponent(id)}/definition`);
}

export async function getFlowMermaid(id: string): Promise<string> {
  const result = await sfRequest<{ mermaid: string }>(`/api/flows/${encodeURIComponent(id)}/mermaid`);
  return result.mermaid;
}

export async function executeFlow(id: string): Promise<{ executionId: string; status: string }> {
  return sfRequest(`/api/flows/execute/${encodeURIComponent(id)}`, { method: 'POST', body: JSON.stringify({}) });
}

export async function listFlowExecutions(): Promise<StepFlowExecution[]> {
  return sfRequest('/api/flows/executions');
}

export async function stopFlowExecution(executionId: string): Promise<void> {
  await sfRequest(`/api/flows/executions/${encodeURIComponent(executionId)}/stop`, { method: 'POST' });
}