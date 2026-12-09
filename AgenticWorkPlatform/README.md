# Agentic Work Platform — User Manual

This repository is a .NET 10 starter control plane for governed agent work. It combines work-item lifecycle rules, an agent runtime abstraction, policy-controlled tools, approvals, evidence, and a replay-safe orchestration library exposed through the Control Plane API.

> **Runtime boundary:** `POST /api/v1/work-items/{id}/orchestrate` runs the orchestration library synchronously for a submitted work item. Development uses a fake runtime; production must register a real `IPlatformAgentRuntime`. The API gives runs no tool permissions by default.

## Contents

- [Quick start](#quick-start)
- [How the platform works](#how-the-platform-works)
- [Using the portal](#using-the-portal)
- [Control Plane API](#control-plane-api)
- [Orchestrating agents](#orchestrating-agents)
- [Governed tools and approvals](#governed-tools-and-approvals)
- [Agent output, evidence, and acceptance](#agent-output-evidence-and-acceptance)
- [Configuration](#configuration)
- [Tests and operations](#tests-and-operations)
- [Current limitations](#current-limitations)

## Quick start

From the solution directory, use PowerShell:

```powershell
dotnet restore AgenticWorkPlatform.slnx
dotnet test AgenticWorkPlatform.slnx
$env:ASPNETCORE_ENVIRONMENT = "Development"
dotnet run --project src/Hosts/AgentPlatform.ControlPlane.Api --urls http://localhost:5080
```

Open `http://localhost:5080/` for the portal and `http://localhost:5080/openapi/v1.json` for the generated OpenAPI document. Development mode enables the `X-Actor-Id` header for local testing. The header auth path is disabled by default outside Development and must not be enabled in production.

## Agent team demo

Run the standalone demo to have a scripted planner, developer, and QA agent generate a small console task board, then build it and run its checks:

```powershell
dotnet run --project Demo/AgentTeamDemo/AgentTeamDemo.csproj --configuration Release
```

The generated project is written to `Demo/GeneratedTaskBoard`. See [`Demo/README.md`](Demo/README.md) for the team workflow, output, and how to run the generated app.

`Demo/AgentTeamDemo/appsettings.json` selects the runtime and AI provider. It defaults to offline scripted output; set `runtimeMode` to `Maf` and provide an `OPENAI_API_KEY` environment variable to use the configured OpenAI model. Provider details and OpenAI-compatible endpoint setup are in the demo README.

## How the platform works

```text
Requester
   │
   ▼
Control Plane API ── WorkItem domain state machine ── audit timeline
   │ POST /work-items/{id}/orchestrate
   ▼
WorkPlan ──► GuardedAgentRuntime ──► IPlatformAgentRuntime (fake in Development, host-configured elsewhere)
   │                    │
   │                    ├─ budget and result-envelope validation
   │                    └─ claims + evidence validation
   ▼
Proposed action ──► ToolGateway ──► policy + capability grant
                         │
                         ├─ read operation: invoke approved adapter
                         └─ write operation: approval + side-effect ledger
   ▼
Artifacts and DeliverableManifest ── AcceptancePipeline ──► run result
```

The main concepts are:

- **Work item:** a tenant-scoped request with an owner, objective, acceptance criteria, risk/classification, state, and row version.
- **Work plan:** a dependency graph of work packages. Each package identifies an objective and agent profile. Dependencies and a dispatch limit determine what is ready.
- **Agent runtime:** `IPlatformAgentRuntime` abstracts model/provider-specific code. `MafAgentRuntime` adapts Microsoft Agent Framework `IChatClient`; `FakeAgentRuntime` is for tests and local examples.
- **Budget envelope:** limits model tokens, estimated cost, and tool calls for a run. `GuardedAgentRuntime` validates output and permits one bounded repair attempt for schema/evidence problems.
- **Capability grant:** an expiring allow-list of tool names and resource prefixes plus a data-classification ceiling. The policy decision point fails closed if the grant is missing, expired, or out of scope.
- **Tool gateway:** the single path for tool invocations. It checks registration, policy, approvals, side-effect/idempotency state, and creates a tool receipt.
- **Evidence and acceptance:** agent outputs become content-addressed artifacts and a manifest. The acceptance pipeline checks artifact integrity, claim-to-evidence references, and required deliverable names.

## Using the portal

1. Start the API in Development using the quick-start command.
2. Enter a development actor ID (for example `alice`) and select **Connect**.
3. Use the tabs to:
   - create work items and submit Draft items;
   - inspect and resolve pending approval requests;
   - register agents as Draft and move them through allowed catalog lifecycle transitions;
   - capture and browse evidence;
   - enter a project ULID to view its work-item state counts.
4. Use **Export audit CSV** to download the current tenant-scoped transition timeline.
5. The **Accept** action appears for work items in `AwaitingAcceptance`; the domain rejects requester self-acceptance.

The portal does not yet include a plan editor or orchestration launch button; submit and resume runs through the Control Plane API examples below.

For Entra-protected environments, paste an access token into the portal’s token field. This starter portal does not implement interactive Entra sign-in or token refresh.

## Control Plane API

All API routes are under `/api/v1`. The portal uses these same endpoints.

| Method and route | Purpose |
|---|---|
| `POST /work-items` | Create a Draft work item. Supports `Idempotency-Key`; the response includes an `ETag`. |
| `GET /work-items?tenantId=...` | List work items in the authenticated tenant. |
| `GET /work-items/{id}` | Get an item and its current `ETag`. |
| `GET /work-items/{id}/timeline` | Read its transition audit timeline. |
| `POST /work-items/{id}/submit` | Submit a Draft item; requires `If-Match`. |
| `POST /work-items/{id}/cancel` | Cancel/request cancellation; requires `If-Match`. Optional JSON body: `{"reason":"..."}`. |
| `POST /work-items/{id}/accept` | Accept an item in `AwaitingAcceptance`; requires `If-Match` and an eligible role. |
| `POST /work-items/{id}/orchestrate` | Submit/approve a plan and run orchestration; requires `PlanApprover` and `If-Match`. |
| `GET /work-items/{id}/orchestration` | Read the latest orchestration result and deliverable links. |
| `GET /work-items/{id}/orchestration/deliverables/{name}` | Download an orchestration deliverable. |
| `GET /work-items/{id}/orchestration/approval` | Read the action approval for an approval-gated orchestration. |
| `POST /work-items/{id}/orchestration/approval/resolve` | Resolve an action approval; requires `ActionApprover` and `If-Match`. |
| `GET /approvals?status=Pending` | List tenant-scoped approvals. |
| `POST /approvals` | Create a frozen-payload approval request. |
| `POST /approvals/{id}/resolve` | Approve, reject, or request revision using the approval row version. |
| `GET /agents` | List the platform agent catalog. |
| `POST /agents` | Register a Draft catalog entry. |
| `POST /agents/{id}/status` | Advance or revise its lifecycle status. |
| `GET /projects/{projectId}/dashboard?tenantId=...` | Aggregate work-item counts by state for a project ULID. |
| `GET /evidence` | Browse evidence metadata in the current tenant. |
| `POST /evidence` | Capture base64 evidence content (maximum 5 MiB). |
| `GET /evidence/{id}/content` | Download captured content as an attachment. |
| `GET /audit/export?tenantId=...` | Download a tenant-scoped CSV of work-item transitions. |

### Example: create and submit work

Run in PowerShell while the API is listening at `http://localhost:5080`:

```powershell
$base = "http://localhost:5080"
$headers = @{ "X-Actor-Id" = "alice" }
$body = @{
  tenantId = "demo"
  title = "Review the service architecture"
  objective = "Identify reliability risks and propose mitigations"
  expectedOutcome = "A concise, evidence-backed review"
  acceptanceCriteria = @("Findings cite evidence", "Recommendations are actionable")
  risk = "low"
  classification = "internal"
} | ConvertTo-Json

$created = Invoke-RestMethod -Method Post -Uri "$base/api/v1/work-items" `
  -Headers ($headers + @{ "Idempotency-Key" = [guid]::NewGuid().ToString() }) `
  -ContentType "application/json" -Body $body

# Read the full item to obtain its current row version, then submit with If-Match.
$item = Invoke-RestMethod -Method Get -Uri "$base/api/v1/work-items/$($created.id)" -Headers $headers
$submitHeaders = $headers + @{ "If-Match" = "`"$($item.version)`"" }
$submitted = Invoke-RestMethod -Method Post -Uri "$base/api/v1/work-items/$($created.id)/submit" `
  -Headers $submitHeaders
```

Every state-changing request must use the current `If-Match` value. A stale version returns `412 Precondition Failed`; a missing value returns `428 Precondition Required`. Reuse the same `Idempotency-Key` when retrying a create after an uncertain network response.

### Start a run through the API

The orchestration endpoint accepts a plan and budget. A `PlanApprover` other than the original requester submits and approves the plan; the API records the intake, plan-review, and orchestration state transitions. Use the ETag returned by the submit request:

```powershell
$planApproverHeaders = @{
  "X-Actor-Id" = "bob"
  "If-Match" = "`"$($submitted.version)`""
}
$runRequest = @{
  packages = @(
    @{ id = "research"; objective = "Assess the architecture"; agentProfile = "research-agent" }
    @{ id = "recommendations"; objective = "Recommend mitigations"; agentProfile = "review-agent"; dependsOn = @("research") }
  )
  maxParallelism = 1
  maxTokens = 10000
  maxCost = 2
  maxToolCalls = 0
} | ConvertTo-Json -Depth 8

$run = Invoke-RestMethod -Method Post -Uri "$base/api/v1/work-items/$($created.id)/orchestrate" `
  -Headers $planApproverHeaders -ContentType "application/json" -Body $runRequest
$run.run.outcome
$run.workItem.state
$run.deliverables
```

In Development this uses `FakeAgentRuntime`, so it demonstrates the API and lifecycle without calling a model provider. A completed run moves the work item to `AwaitingAcceptance`; a failed run returns `422` and its work-item state reflects the failure or revision path. Suspended runs return `202`. When a configured runtime proposes a gated action, an eligible `ActionApprover` can resolve it and resume the same plan:

```powershell
$approval = Invoke-RestMethod -Method Get -Uri "$base/api/v1/work-items/$($created.id)/orchestration/approval" `
  -Headers @{ "X-Actor-Id" = "bob" }
$approvalHeaders = @{
  "X-Actor-Id" = "bob"
  "If-Match" = "`"$($run.workItem.version)`""
}
$decision = @{
  decision = "Approved"
  approvalVersion = $approval.version
  comment = "Reviewed"
} | ConvertTo-Json
$resolved = Invoke-RestMethod -Method Post `
  -Uri "$base/api/v1/work-items/$($created.id)/orchestration/approval/resolve" `
  -Headers $approvalHeaders -ContentType "application/json" -Body $decision

$planApproverHeaders["If-Match"] = "`"$($resolved.workItem.version)`""
$run = Invoke-RestMethod -Method Post -Uri "$base/api/v1/work-items/$($created.id)/orchestrate" `
  -Headers $planApproverHeaders -ContentType "application/json" -Body $runRequest
```

In production, assign `ActionApprover` to the eligible user and configure the same identity in `Orchestration:EligibleApprovers`. `FakeAgentRuntime` does not propose actions, so this path requires an `IPlatformAgentRuntime` that emits a `ProposedAction`.

The API rejects invalid or changed plans on resume, caps plans at 50 packages and budgets at 100,000 tokens, cost 100, and 100 tool calls. The default capability grant has no permissions and the tool registry is empty, so approvals alone cannot enable tool execution. Configure tools and narrowly scoped grants in trusted host code before enabling external actions.

The run response includes links to generated deliverables. `GET /work-items/{id}/orchestration` retrieves the latest run summary, and each deliverable URL downloads its content. These results and artifacts are currently in-memory and are lost when the API process restarts.

## Orchestrating agents

### Local orchestration example

The following example demonstrates the current library flow with a fake runtime; it makes no model-provider or external-tool calls. Put it in a host project that references the relevant projects in the solution:

```csharp
using AgentPlatform.AgentRuntime.Abstractions;
using AgentPlatform.Evidence.Domain;
using AgentPlatform.Governance.Domain;
using AgentPlatform.Integrations.Mcp;
using AgentPlatform.Orchestration.Durable;
using AgentPlatform.SharedKernel;
using AgentPlatform.ToolGateway;
using AgentPlatform.WorkManagement.Domain;

var clock = new SystemClock();
var item = WorkItem.Create(
    new WorkItemDraft(
        TenantId: "demo",
        Title: "Research a change",
        Objective: "Compare two approaches using supplied evidence",
        ExpectedOutcome: "A JSON report with traceable claims",
        AcceptanceCriteria: ["Report is present", "Claims reference evidence"],
        RequesterId: "alice"),
    clock).Value!;

var grant = new CapabilityGrant(
    ExecutionId: item.Id,
    Permissions: [], // No tools are permitted in this example.
    ClassificationCeiling: Classification.Internal,
    ExpiresAt: clock.UtcNow.AddHours(1));

var registry = new ToolRegistry();
var gateway = new AgentPlatform.ToolGateway.ToolGateway(
    registry,
    new DefaultPolicyDecisionPoint(),
    new NoToolsAdapter(),
    new SideEffectLedger(),
    clock);

var runtime = new GuardedAgentRuntime(new FakeAgentRuntime());
var artifacts = new InMemoryArtifactStore();
var journal = new InMemoryDurableJournal();
var approvals = new InMemoryApprovalStore();
var orchestrator = new WorkItemOrchestrator(runtime, gateway, artifacts, clock, journal, approvals);

var input = new OrchestrationInput(
    Item: item,
    Plan: new WorkPlan(
        [new WorkPackage("research", "Compare the approaches", "research-agent")],
        maxParallelism: 1),
    Grant: grant,
    Budget: new BudgetEnvelope(maxTokens: 10_000, maxCost: 2m, maxToolCalls: 0, maxRetries: 0),
    ApproverIds: ["bob"],
    RequiredDeliverables: ["research.json"]);

var result = await orchestrator.RunAsync(input, CancellationToken.None);
Console.WriteLine($"{result.Outcome}: {result.Detail}");

sealed class NoToolsAdapter : IToolAdapter
{
    public Task<string> InvokeAsync(string toolName, string normalizedArguments, string idempotencyKey, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("No tool adapter is configured.");
}
```

The fake runtime returns a successful, evidence-backed envelope, so the example creates a manifest containing `research.json`. Replace `FakeAgentRuntime` with a configured runtime only after setting up a model/provider and testing the output contract.

### Using a model provider

The runnable demo creates an OpenAI or OpenAI-compatible `IChatClient` from `Demo/AgentTeamDemo/appsettings.json` and supplies profile instructions from that file. See [`Demo/README.md`](Demo/README.md) for provider setup. At the library level, `MafAgentRuntime` accepts an `IChatClient`, a model alias, and a function that resolves an `AgentDefinitionRef` to its system instructions:

```csharp
var runtime = new MafAgentRuntime(
    configuredChatClient,            // IChatClient from your chosen provider
    modelAlias: "your-model-name",
    instructions: profile => LoadInstructions(profile.Name, profile.Version));
```

The demo includes config-driven OpenAI and OpenAI-compatible `IChatClient` construction in `Demo/AgentTeamDemo/appsettings.json`; it contains no credentials, and Azure-native authentication is not configured. The MAF adapter asks for a JSON envelope containing a summary, structured output, claims, and evidence. `GuardedAgentRuntime` checks that envelope and the budget before the orchestrator accepts it.

### Plan packages and dependencies

Each package has an ID, objective, agent-profile name, and optional predecessor IDs:

```csharp
var plan = new WorkPlan(
[
    new WorkPackage("research", "Collect evidence", "research-agent"),
    new WorkPackage("review", "Assess the evidence", "review-agent", dependsOn: ["research"]),
    new WorkPackage("report", "Write the report", "writer-agent", dependsOn: ["review"]),
],
maxParallelism: 1);
```

The plan rejects duplicate IDs, unknown dependencies, and cycles. `Dispatch()` returns currently eligible packages up to the plan's configured limit. **The current `WorkItemOrchestrator` processes each returned package sequentially**; the parallelism value is a planning bound, not concurrent agent execution in this implementation. A package failure stops the run. `BudgetEnvelope` tracks tokens, estimated cost, and tool calls.

### Run, suspend, approve, and resume

If a runtime returns a `ProposedAction`, the orchestrator:

1. creates or finds an `ApprovalRequest` bound to the exact action/resource/arguments;
2. raises an `InstanceSuspendedException` when no approval event exists, returning `RunOutcome.Suspended`;
3. after an eligible approver resolves it, resumes the instance, invokes the gateway, and records the result in the journal.

For a local library host, keep the same journal, approval store, artifact store, and orchestrator instance alive between calls:

```csharp
var first = await orchestrator.RunAsync(input, cancellationToken);
if (first.Outcome == RunOutcome.Suspended)
{
    var pending = orchestrator.GetApproval(item.Id.ToString())
        ?? throw new InvalidOperationException("Expected a pending approval.");
    Console.WriteLine($"Approval {pending.Id} is waiting for an eligible approver.");

    // In a real host, authenticate the approver and call this only after checking their identity/role.
    orchestrator.Resolve(item.Id.ToString(), "bob", approve: true, comment: "Reviewed");

    // Rebuild the WorkPlan from its definition: plan package state itself is not persisted.
    var resumedInput = input with
    {
        Plan = new WorkPlan(
            [new WorkPackage("research", "Compare the approaches", "research-agent")],
            maxParallelism: 1),
    };
    var resumed = await orchestrator.RunAsync(resumedInput, cancellationToken);
}
```

The API exposes this approval path through `GET /work-items/{id}/orchestration/approval` and `POST /work-items/{id}/orchestration/approval/resolve`; the approver must be in the configured eligible-approver list. Resolve with the approval's `version` and the work item's latest `ETag`, then call the orchestration endpoint again with the same plan and budget. The portal's general approval inbox remains separate from the orchestration `IApprovalStore`.

### Durable Task Scheduler

The solution includes `IDurableTaskSchedulerAdapter` for starting an orchestration and raising an event through the Durable Task Scheduler client. Register it in a worker host with:

```csharp
services.AddDurableTaskSchedulerAdapter(connectionString);
```

The scheduler requires a real task hub and a registered Durable Task worker/orchestrator. The current `WorkItemOrchestrator` still uses `IDurableJournal`; local restart tests use `InMemoryDurableJournal`. The scheduler adapter is not yet a production replacement for that journal or a complete worker host.

## Governed tools and approvals

Tools are registered by trusted host code. A tool must be approved in `ToolRegistry` before invocation. `DefaultPolicyDecisionPoint` allows scoped reads, requires approval for reversible/consequential writes, and denies destructive or credential/security actions by default.

Capabilities should be as narrow and short-lived as possible:

```csharp
var grant = new CapabilityGrant(
    item.Id,
    [new ToolScope("read_document", "docs/project-a/")],
    Classification.Internal,
    clock.UtcNow.AddMinutes(30));
```

The tool name and resource must both match. Resource checks reject path traversal and prefix confusion. Never grant a broad resource prefix merely to make a run succeed.

### MCP

`McpSdkToolAdapter` connects to an MCP server over stdio and implements `IToolAdapter`:

```csharp
await using var mcp = await McpSdkToolAdapter.ConnectStdioAsync(
    serverName: "approved-docs",
    command: "dotnet",
    arguments: ["run", "--project", "path-to-your-approved-mcp-server"],
    cancellationToken: cancellationToken);
```

Configure the command and arguments in trusted deployment configuration, not from agent/user input. Register approved MCP tools in `ToolRegistry`, then pass the adapter to `ToolGateway`. Tool failures are returned as failed gateway calls; only the gateway should be able to invoke adapters.

### GitHub, Azure DevOps, Microsoft Graph

The `AgentPlatform.Integrations.ExternalRead` project provides fixed-base-address, read-only adapters:

- GitHub repositories and pull requests;
- Azure DevOps projects and pull requests;
- Microsoft Graph current user and site search.

Compose them with `ExternalReadToolAdapter`, an `HttpClient` whose `BaseAddress` is configured by the host, and an access-token provider. These adapters do not create or modify pull requests. No provider tokens are included in the repository. Treat provider response content as untrusted input.

## Agent output, evidence, and acceptance

- The MAF response envelope contains `summary`, `structuredOutput`, `claims`, and `evidence`.
- Each material claim should cite one or more evidence IDs. `ClaimValidator` rejects missing or unknown references and high-confidence unverified claims.
- Artifacts are content-addressed and hashes are checked on read. The orchestration produces a `DeliverableManifest`.
- `AcceptancePipeline` checks artifact integrity, claim/evidence consistency, and required deliverable names.
- Human acceptance is a separate `AwaitingAcceptance → Completed` work-item transition. The requester cannot accept their own deliverable.
- The starter API evidence upload stores files and metadata in memory, caps content at 5 MiB, and serves content as an attachment. Do not rely on it for durable evidence.

## Configuration

### Authentication and roles

Set `Auth:Entra:Enabled=true`, `Auth:Entra:Authority`, and `Auth:Entra:Audience` to enable JWT bearer validation. Authenticated production requests also require a `platform_tenant` or `platform_tenant_id` claim for tenant-scoped routes.

Role names used by the API include:

| Role | Main permissions |
|---|---|
| `WorkRequester` | Create, list, read, submit, and cancel work |
| `PlanApprover` | Submit and approve an orchestration plan; must not be the work-item requester |
| `ActionApprover` | Review action approvals |
| `DeliverableAcceptor` | Accept deliverables and review/upload evidence |
| `Auditor` | Read timelines, evidence metadata, approvals, and audit exports |
| `ProjectManager` | View work and project dashboards |
| `AgentOperator` | Create approvals and capture evidence |
| `AgentCatalogManager` | Create and advance agent catalog entries |

In Development, any non-empty `X-Actor-Id` is accepted when `Auth:DevHeaders` is enabled; this bypasses role checks for local convenience. Never enable this setting in a production environment.

### Persistence

`Persistence:Provider` supports `InMemory` (default), `Sqlite`, or `SqlServer`. SQL Server requires `ConnectionStrings:Platform`. `Persistence:EnsureCreated` can create a local schema for development; production schema migrations are not authored in this starter.

Work items use EF Core when a SQL provider is selected. Approval inbox entries, catalog entries, evidence metadata/content, and the orchestration journal/approval/artifact stores remain in-memory.

### Telemetry

OpenTelemetry export is opt-in. Configure either:

- `OpenTelemetry:Otlp:Enabled=true` and `OpenTelemetry:Otlp:Endpoint`; or
- `OpenTelemetry:AzureMonitor:ConnectionString`.

The API configures trace instrumentation for ASP.NET Core and `HttpClient`, and exports traces, metrics, and logs. A collector/exporter must be running and reachable to see live telemetry.

## Tests and operations

```powershell
dotnet restore AgenticWorkPlatform.slnx --locked-mode
dotnet build AgenticWorkPlatform.slnx --configuration Release --no-restore
dotnet test AgenticWorkPlatform.slnx --configuration Release --no-build
dotnet run --configuration Release --project tests/PerformanceTests -- 10000
```

The performance harness measures in-memory work-item creation only; it has no machine-dependent pass threshold. See [`docs/performance.md`](docs/performance.md), [`docs/runbooks/operations.md`](docs/runbooks/operations.md), [`docs/implementation-plan.md`](docs/implementation-plan.md), and [`SECURITY.md`](SECURITY.md).

## Current limitations

- The orchestration endpoint is synchronous and uses in-memory journal, approval, and artifact stores in this starter; production should move execution to a durable worker and shared stores.
- No production agent runtime or approved tools are registered by default. Development selects `FakeAgentRuntime`; production hosts must register a real `IPlatformAgentRuntime` and explicitly configure any tool adapters and scoped grants.
- `MafAgentRuntime` returns structured results but currently does not parse proposed actions from the model response. Action/approval orchestration is usable with another `IPlatformAgentRuntime` that returns `AgentRunStatus.ProposedAction`.
- Orchestration uses an in-memory replay journal and in-memory approval/artifact stores in the current host setup. The Durable Task Scheduler client adapter is not yet integrated into a worker implementation.
- The general approval inbox and orchestration action approvals are separate stores; the orchestration-specific approval routes resume the in-memory orchestration journal.
- GitHub, Azure DevOps, and Graph adapters are read-only. Interactive portal sign-in, SQL migrations, durable evidence storage, a full evaluation corpus, service-backed load/chaos tests, and complete production infrastructure remain future work.
- The Bicep template expects pre-provisioned SQL and OTLP services. Follow [`docs/runbooks/operations.md`](docs/runbooks/operations.md) and review the deployment boundary before exposing the API.
