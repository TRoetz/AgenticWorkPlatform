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

export const SESSION_QUERY_KEY = ['session'] as const;
export const LOGIN_REQUIRED_EVENT = 'awp:login-required';

export function getStoredToken(): string | null {
  return localStorage.getItem('awp.token');
}

export function setStoredToken(token: string | null): void {
  if (token) {
    localStorage.setItem('awp.token', token);
  } else {
    localStorage.removeItem('awp.token');
  }
}

export function setStoredTenant(tenant: string | null): void {
  if (tenant) {
    localStorage.setItem('awp.tenantId', tenant);
  } else {
    localStorage.removeItem('awp.tenantId');
  }
}

async function request<T>(path: string, init?: RequestInit): Promise<T> {
  const tenantId = localStorage.getItem('awp.tenantId') || 'default';
  const token = localStorage.getItem('awp.token');

  const headers: Record<string, string> = {
    'X-Tenant-Id': tenantId,
    ...(init?.headers as Record<string, string>),
  };
  if (!(init?.body instanceof FormData)) {
    headers['Content-Type'] = 'application/json';
  }

  if (token) {
    headers['Authorization'] = `Bearer ${token}`;
  }

  const res = await fetch(`${BASE}${path}`, { ...init, headers });

  if (!res.ok) {
    // Expired or rejected session: surface the login dialog instead of silent failures.
    if (res.status === 401 && !path.startsWith('/auth/')) {
      window.dispatchEvent(new Event(LOGIN_REQUIRED_EVENT));
    }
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
  maxTokens: number | null;
  maxCost: number | null;
  maxToolCalls: number | null;
  acceptanceCriteria: string[];
  autopilot: boolean;
  createdAt: string;
  version: number;
}

export interface WorkItemDto {
  id: string;
  title: string;
  state: string;
  version: number;
  correlationId: string;
  projectId: string | null;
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

export interface ProjectGoalDto {
  id: string;
  projectId: string;
  title: string;
  description: string;
  successCriteria: string[];
  status: string;
  workItemIds: string[];
  progress: string | null;
  createdAt: string;
  updatedAt: string;
}

export async function listGoals(projectId: string): Promise<ProjectGoalDto[]> {
  return request(`/projects/${projectId}/goals`);
}

export async function createGoal(projectId: string, body: { title: string; description?: string; successCriteria?: string[] }): Promise<ProjectGoalDto> {
  return request(`/projects/${projectId}/goals`, { method: 'POST', body: JSON.stringify(body) });
}

export async function updateGoal(goalId: string, body: { title?: string; description?: string; successCriteria?: string[]; status?: string }): Promise<ProjectGoalDto> {
  return request(`/goals/${goalId}`, { method: 'PUT', body: JSON.stringify(body) });
}

export async function deleteGoal(goalId: string): Promise<void> {
  return request(`/goals/${goalId}`, { method: 'DELETE' });
}

export async function runGoal(projectId: string, goalId: string): Promise<ProjectGoalDto> {
  return request(`/projects/${projectId}/goals/${goalId}/run`, { method: 'POST' });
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
  decision?: {
    approverId: string;
    decision: string;
    comment?: string | null;
    at: string;
    policyVersion: string;
  } | null;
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
  key: string;
  name: string;
  description: string;
  systemPrompt: string;
  source: string;
  maxTokens: number | null;
  maxToolCalls: number | null;
  maxCost: number | null;
  updatedAt: string;
  playbookVolumes: string[] | null;
  aiEndpoint: string | null;
  aiModel: string | null;
  apiKeyEnvironmentVariable: string | null;
}

export interface AgentCatalogUpsert {
  name: string;
  description?: string;
  systemPrompt: string;
  source?: string;
  maxTokens?: number | null;
  maxToolCalls?: number | null;
  maxCost?: number | null;
  playbookVolumes?: string[] | null;
  aiEndpoint?: string | null;
  aiModel?: string | null;
  apiKeyEnvironmentVariable?: string | null;
}

/* Administration: platform-wide default AI connection shared by all agents */
export interface AiConnectionSettings {
  endpoint: string | null;
  model: string | null;
  apiKeyEnvironmentVariable: string;
  apiKey: string | null;
  modelsFile: string | null;
  timeoutSeconds: number;
  keyConfigured: boolean;
}

export async function getAiConnection(): Promise<AiConnectionSettings> {
  return request('/admin/ai-connection');
}

export async function updateAiConnection(body: {
  endpoint?: string | null;
  model?: string | null;
  apiKeyEnvironmentVariable?: string | null;
  apiKey?: string | null;
  modelsFile?: string | null;
  timeoutSeconds?: number | null;
}): Promise<AiConnectionSettings> {
  return request('/admin/ai-connection', { method: 'PUT', body: JSON.stringify(body) });
}

/* Administration: platform edition and Crew/Windshift integration settings */
export interface EditionStatus {
  edition: 'standalone' | 'crewConnected';
  crewConnected: boolean;
  windshiftBaseUrl: string | null;
  windshiftServiceTokenEnvironmentVariable: string;
  windshiftServiceTokenConfigured: boolean;
  windshiftConfigured: boolean;
  windshiftTenantId: string;
  crewApiBaseUrl: string | null;
  crewMcpUrl: string | null;
  crewApiKeyEnvironmentVariable: string;
  crewApiKeyConfigured: boolean;
  crewConfigured: boolean;
  identityBridgeActive: boolean;
}

export async function getEdition(): Promise<EditionStatus> {
  return request('/admin/edition');
}

export async function updateEdition(body: {
  edition: 'standalone' | 'crewConnected';
  windshiftBaseUrl?: string | null;
  windshiftServiceTokenEnvironmentVariable?: string | null;
  windshiftTenantId?: string | null;
  crewApiBaseUrl?: string | null;
  crewMcpUrl?: string | null;
  crewApiKeyEnvironmentVariable?: string | null;
}): Promise<EditionStatus> {
  return request('/admin/edition', { method: 'PUT', body: JSON.stringify(body) });
}

export async function listAgents(): Promise<AgentCatalogEntry[]> {
  return request('/agents/definitions');
}

export async function upsertAgent(key: string, body: AgentCatalogUpsert): Promise<AgentCatalogEntry> {
  return request(`/agents/definitions/${encodeURIComponent(key)}`, { method: 'PUT', body: JSON.stringify(body) });
}

/* Playbook package */
export interface PlaybookFileEntry {
  path: string;
  title: string;
  bytes: number;
}

export interface PlaybookVolume {
  name: string;
  files: PlaybookFileEntry[];
}

export interface PlaybookListing {
  root: string | null;
  volumes: PlaybookVolume[];
}

export async function getPlaybook(): Promise<PlaybookListing> {
  return request('/playbook');
}

export async function getPlaybookFile(path: string): Promise<{ path: string; title: string; content: string }> {
  return request(`/playbook/file?path=${encodeURIComponent(path)}`);
}

export async function savePlaybookFile(path: string, content: string): Promise<{ path: string; bytes: number }> {
  return request('/playbook/file', { method: 'PUT', body: JSON.stringify({ path, content }) });
}

export async function createPlaybookFile(path: string, content: string): Promise<{ path: string; bytes: number }> {
  return request('/playbook/file', { method: 'POST', body: JSON.stringify({ path, content }) });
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
  const token = localStorage.getItem('awp.token');
  const headers: Record<string, string> = {
    'X-Tenant-Id': localStorage.getItem('awp.tenantId') || 'default',
    ...(init?.headers as Record<string, string> | undefined),
  };
  if (!(init?.body instanceof FormData)) {
    headers['Content-Type'] = 'application/json';
  }
  if (token) {
    headers['Authorization'] = `Bearer ${token}`;
  }
  const res = await fetch(`${SF_BASE}${path}`, { ...init, headers });
  if (!res.ok) {
    if (res.status === 401) {
      window.dispatchEvent(new Event(LOGIN_REQUIRED_EVENT));
    }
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

/* Planning discovery mode: solution/project planning sessions (PLANNING-CONTRACT.md) */
export type PlanningDetail = 'sketch' | 'standard' | 'deep';
export type PlanningItemKind = 'framing' | 'scenario' | 'constraint' | 'edge' | 'decision' | 'architecture' | 'plan';
export type PlanningItemStatus = 'proposed' | 'accepted' | 'revised';
export type PlanningSessionStatus = 'active' | 'awaitingUser' | 'complete' | 'finalized';
export type PlanningTurnOp = 'start' | 'propose' | 'accept' | 'revise' | 'explain' | 'back' | 'advance' | 'finalize';

export interface PlanningItem {
  id: string;
  stage: number;
  kind: PlanningItemKind;
  title: string;
  body: string;
  status: PlanningItemStatus;
}

export interface PlanningProposal {
  id: string;
  stage: number;
  items: PlanningItem[];
  questions: string[];
  recommendAdvance: boolean;
}

export interface PlanningTurn {
  id: string;
  actor: 'ai' | 'user';
  op: PlanningTurnOp;
  itemId?: string;
  text?: string;
  proposalId?: string;
  createdAt: string;
}

export interface PlanningAttachment {
  name: string;
  caption: string;
  size: number;
  mediaType: string;
}

export interface PlanningArtifact {
  name: string;
  mediaType: string;
}

export interface PlanningSession {
  id: string;
  title: string;
  detail: PlanningDetail;
  stage: number;
  stageName: string;
  status: PlanningSessionStatus;
  items: PlanningItem[];
  proposals: PlanningProposal[];
  turns: PlanningTurn[];
  attachments: PlanningAttachment[];
  artifacts: PlanningArtifact[];
  createdAt: string;
  updatedAt: string;
  projectId: string | null;
  projectSource: string | null;
}

export type PlanningSessionSummary = Pick<PlanningSession, 'id' | 'title' | 'detail' | 'stage' | 'status' | 'updatedAt' | 'projectId' | 'projectSource'>;

export interface PlanningTurnRequest {
  op: PlanningTurnOp;
  itemId?: string;
  text?: string;
  proposalId?: string;
}

export async function createPlanningSession(body: {
  title: string;
  detail: PlanningDetail;
  problemStatement: string;
  projectId?: string | null;
  projectSource?: string | null;
}): Promise<PlanningSession> {
  return request('/planning/sessions', { method: 'POST', body: JSON.stringify(body) });
}

export interface PlanningProjectOption {
  id: string;
  name: string;
  source: string;
}

export interface PlanningProjectOptions {
  edition: string;
  activeSource: string;
  windshiftConfigured: boolean;
  windshiftBaseUrl: string | null;
  items: PlanningProjectOption[];
}

export async function getPlanningProjectOptions(): Promise<PlanningProjectOptions> {
  return request('/planning/project-options');
}

export async function setPlanningSessionProject(
  id: string,
  body: { projectId: string | null; projectSource?: string | null },
): Promise<PlanningSession> {
  return request(`/planning/sessions/${encodeURIComponent(id)}/project`, { method: 'PUT', body: JSON.stringify(body) });
}

export async function listPlanningSessions(): Promise<PlanningSessionSummary[]> {
  return request('/planning/sessions');
}

export async function getPlanningSession(id: string): Promise<PlanningSession> {
  return request(`/planning/sessions/${encodeURIComponent(id)}`);
}

export async function planningTurn(id: string, body: PlanningTurnRequest): Promise<PlanningSession> {
  return request(`/planning/sessions/${encodeURIComponent(id)}/turn`, { method: 'POST', body: JSON.stringify(body) });
}

export async function uploadPlanningAttachment(id: string, file: File, caption: string): Promise<PlanningAttachment> {
  const form = new FormData();
  form.append('file', file);
  form.append('caption', caption);
  return request(`/planning/sessions/${encodeURIComponent(id)}/attachments`, { method: 'POST', body: form });
}

export function planningAttachmentUrl(id: string, name: string): string {
  return `${BASE}/planning/sessions/${encodeURIComponent(id)}/attachments/${encodeURIComponent(name)}`;
}

export async function finalizePlanningSession(id: string): Promise<PlanningSession> {
  return request(`/planning/sessions/${encodeURIComponent(id)}/finalize`, { method: 'POST' });
}

export async function listPlanningArtifacts(id: string): Promise<PlanningArtifact[]> {
  return request(`/planning/sessions/${encodeURIComponent(id)}/artifacts`);
}

export function planningArtifactUrl(id: string, name: string): string {
  return `${BASE}/planning/sessions/${encodeURIComponent(id)}/artifacts/${encodeURIComponent(name)}`;
}

/* Authentication and access management (standalone edition mirrors the Windshift user/group model;
   crewConnected edition delegates identity to Windshift via personal access tokens) */
export interface SessionInfo {
  authenticated: boolean;
  requiresLogin: boolean;
  actor: string | null;
  displayName: string | null;
  roles: string[];
  systemAdmin: boolean;
  source: string;
  edition: string;
  authMode: string;
  canManageAccess: boolean;
}

export interface LoginResult {
  token: string;
  actor: string;
  displayName: string;
  roles: string[];
  systemAdmin: boolean;
  source: string;
  tenant: string;
}

export interface AuthUserDto {
  id: number;
  username: string;
  displayName: string;
  enabled: boolean;
  groups: string[];
  createdAt: string;
}

export interface AuthGroupDto {
  name: string;
  roles: string[];
}

export async function getSession(): Promise<SessionInfo> {
  return request('/auth/session');
}

export async function signIn(body: { username?: string; password?: string; token?: string; tenant?: string }): Promise<LoginResult> {
  const result = await request<LoginResult>('/auth/login', { method: 'POST', body: JSON.stringify(body) });
  setStoredToken(result.token);
  // Keep the request tenant aligned with the session claim; TryGetTenant rejects a mismatch.
  setStoredTenant(result.tenant || null);
  return result;
}

export async function signOut(): Promise<void> {
  try {
    await request('/auth/logout', { method: 'POST' });
  } finally {
    setStoredToken(null);
  }
}

export async function listAuthUsers(): Promise<AuthUserDto[]> {
  return request('/auth/users');
}

export async function createAuthUser(body: { username: string; displayName?: string; password: string; groups?: string[] }): Promise<AuthUserDto> {
  return request('/auth/users', { method: 'POST', body: JSON.stringify(body) });
}

export async function updateAuthUser(id: number, body: { displayName?: string; enabled?: boolean; groups?: string[]; password?: string }): Promise<AuthUserDto> {
  return request(`/auth/users/${id}`, { method: 'PUT', body: JSON.stringify(body) });
}

export async function deleteAuthUser(id: number): Promise<void> {
  return request(`/auth/users/${id}`, { method: 'DELETE' });
}

export async function listAuthGroups(): Promise<AuthGroupDto[]> {
  return request('/auth/groups');
}

export async function createAuthGroup(body: { name: string; roles?: string[] }): Promise<AuthGroupDto> {
  return request('/auth/groups', { method: 'POST', body: JSON.stringify(body) });
}

export async function deleteAuthGroup(name: string): Promise<void> {
  return request(`/auth/groups/${encodeURIComponent(name)}`, { method: 'DELETE' });
}

export async function updateAuthGroup(name: string, roles: string[]): Promise<AuthGroupDto> {
  return request(`/auth/groups/${encodeURIComponent(name)}`, { method: 'PUT', body: JSON.stringify({ roles }) });
}

export async function changeAuthPassword(body: { currentPassword: string; newPassword: string }): Promise<void> {
  await request('/auth/change-password', { method: 'POST', body: JSON.stringify(body) });
}