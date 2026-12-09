# Microsoft Agent Framework .NET Agentic Work Platform — Build Specification

**Build-ready solution specification**  
**Document status:** Rebuilt implementation baseline  
**Version:** 2.0  
**Date:** 9 December 2026  
**Primary implementation language:** C# / .NET 10 LTS  
**Intended implementation method:** GitHub Copilot coding agent or equivalent Copilot-assisted delivery

---

## 1. Executive summary

This specification defines a centrally governed platform for initiating, coordinating, executing, reviewing, and auditing agentic work. The platform uses:

- an **ASP.NET Core control plane** as the authoritative system of record;
- **Durable Task** for recoverable, long-running execution;
- **Microsoft Agent Framework** for agents, tools, workflows, sessions, and multi-agent patterns;
- a governed **tool and integration gateway**, including Model Context Protocol (MCP);
- explicit **permissions, policy decisions, and human approvals**;
- immutable **evidence, audit, and deliverable manifests**;
- deterministic lifecycle control around probabilistic agent execution.

The central design rule is:

> The control plane decides what work is authorised, which constraints apply, when work can progress, and whether it is complete. Agents decide how to perform an assigned task only within those constraints.

Microsoft Agent Framework is therefore the agent runtime, **not** the authoritative business orchestration or governance system. The platform must not allow an agent to create uncontrolled work, expand its own permissions, approve its own actions, or declare authoritative completion.

### 1.1 Required outcome

The completed platform must let an authorised user or system:

1. register an objective as a work item;
2. decompose it into a controlled project and work-package graph;
3. select approved agents, models, prompts, tools, and data sources;
4. execute sequential, parallel, conditional, handoff, and human-in-the-loop work durably;
5. pause safely for hours or weeks without holding compute;
6. resume after worker, process, network, or deployment failures;
7. enforce least privilege and approval policies for consequential actions;
8. capture claim-level evidence and complete provenance;
9. produce versioned deliverables with machine-verifiable acceptance results;
10. provide a complete operational and audit history.

### 1.2 Initial delivery boundary

The first production release must support:

- single work items and multi-work-package projects;
- Research, Architecture, Development, Test, Review, and Documentation agent profiles;
- read-only enterprise retrieval through approved MCP/API adapters;
- GitHub and/or Azure DevOps repository operations behind approval gates;
- Markdown, JSON, CSV, source-code, test-report, and packaged-repository deliverables;
- human plan approval, action approval, exception approval, and deliverable acceptance;
- Azure-hosted operation with a self-hosted/containerised worker option;
- Microsoft Entra ID authentication and managed workload identities;
- OpenTelemetry-based logging, metrics, and traces;
- deterministic replay-safe orchestration and idempotent external writes.

The first release does not include unrestricted browser automation, unattended production deployment, arbitrary shell execution, self-modifying policies, or agents issuing credentials to other agents.

### 1.3 Verified framework basis

This specification is based on the current official Microsoft documentation and public .NET samples listed in section 28. The implementation assumptions that matter most are:

- Microsoft Agent Framework provides agents, tools/MCP integration, sessions and context, middleware, workflows, and multi-agent orchestration.
- Workflow capabilities include explicit graph execution, sequential and concurrent patterns, handoffs, group collaboration, checkpoints, observability, and human-in-the-loop request/response handling.
- The Durable Extension supports persistent sessions, recoverable agent and graph execution, long waits, distributed stateless workers, Azure Functions hosting, and bring-your-own-compute hosting backed by Durable Task Scheduler.
- Durable replay prevents completed orchestration steps from being lost, but it does **not** make downstream writes transactional or exactly-once. All mutating integrations therefore require idempotency or reconciliation.
- The .NET Agent Framework can use the official MCP C# SDK. MCP servers and discovered tools remain untrusted until registered, reviewed, and policy-authorised.
- Framework and extension packages may be prerelease. Exact package versions must be resolved in the compatibility spike, pinned centrally, and verified against installed APIs before Copilot generates production code.

---

## 2. Goals, non-goals, and design principles

### 2.1 Goals

| ID | Goal |
|---|---|
| G-01 | Provide one authoritative control plane for all agentic work. |
| G-02 | Make long-running work durable, observable, resumable, and cancellable. |
| G-03 | Separate deterministic process control from probabilistic agent decisions. |
| G-04 | Support both individual tasks and coordinated multi-agent projects. |
| G-05 | Enforce permissions at work-item, agent, tool, resource, and action levels. |
| G-06 | Require human approval where policy or risk requires it. |
| G-07 | Preserve evidence and provenance sufficient to review every material claim and action. |
| G-08 | Produce deliverables that can be independently verified against acceptance criteria. |
| G-09 | Permit model, tool, hosting, and integration changes without redesigning the domain model. |
| G-10 | Enable Copilot-assisted implementation using explicit contracts, repository boundaries, and testable acceptance criteria. |

### 2.2 Non-goals

- Replacing enterprise systems of record.
- Giving agents broad human-equivalent access to Microsoft 365, GitHub, Azure, or internal systems.
- Recording or exposing private chain-of-thought.
- Treating an LLM response as evidence without a source reference or verification record.
- Guaranteeing exactly-once effects across third-party systems; the platform instead requires idempotency and reconciliation.
- Building a general-purpose BPM suite in release 1.
- Allowing arbitrary agents to dynamically install tools or connect to unknown MCP servers.

### 2.3 Design principles

1. **Deterministic shell, agentic core.** State transitions, budgets, approvals, retries, and completion are deterministic. Agent planning and content generation occur inside this shell.
2. **Control plane is authoritative.** Agent sessions, workflow checkpoints, and chat history are execution state, not the business system of record.
3. **Least privilege by construction.** Every run receives an explicit capability grant with expiry, scope, and constraints.
4. **Read first; mutate deliberately.** Retrieval is separated from consequential writes. Mutating tools are denied unless the action is explicitly allowed and, where required, approved.
5. **Evidence before acceptance.** Outputs must state what evidence supports them and how they were validated.
6. **No self-approval.** The requesting or executing agent cannot approve its own plan, elevated capability, exception, or deliverable.
7. **Bounded autonomy.** Every project has limits for cost, tokens, time, rounds, retries, parallelism, tool calls, and scope growth.
8. **Replay safety.** Durable orchestration code is deterministic; side effects occur only through idempotent activities or tools.
9. **Version everything that affects behaviour.** Agent definitions, prompts, schemas, policies, tool catalogs, model settings, evaluation sets, and workflow definitions are immutable versions.
10. **Portable integration.** Agents depend on platform tool contracts, not vendor-specific APIs directly.
11. **Observable without leaking secrets.** Telemetry uses correlation IDs and redacted summaries; sensitive prompts, credentials, and raw content are protected.
12. **Fail closed.** Unknown tools, expired grants, missing evidence, policy uncertainty, or approval mismatches block progression.

---

## 3. Technology decisions

### 3.1 Baseline stack

| Concern | Decision |
|---|---|
| Runtime | .NET 10 LTS, C#, nullable enabled, implicit usings enabled |
| Web/API | ASP.NET Core minimal APIs or controllers with OpenAPI |
| Agent runtime | Microsoft Agent Framework for .NET |
| Durable execution | Microsoft Agent Framework Durable Extension backed by Durable Task Scheduler |
| Control-plane persistence | Azure SQL via EF Core; PostgreSQL is an acceptable substitution if adopted organisation-wide |
| Event integration | Azure Service Bus topics/queues with transactional outbox |
| Artifacts/evidence | Azure Blob Storage with versioning, immutability where required, hashes, and retention policies |
| Identity | Microsoft Entra ID for users; managed identities/workload identity for services |
| Secrets | Azure Key Vault; no credentials in prompts, code, workflow state, or configuration files |
| Policy | Versioned policy service in .NET; external policy engine may be added behind `IPolicyDecisionPoint` |
| Telemetry | OpenTelemetry, Azure Monitor/Application Insights, structured `ILogger` logging |
| Portal | ASP.NET Core Blazor Web App or React/TypeScript SPA; API contract remains UI-independent |
| Deployment | Azure Container Apps or AKS for API and worker; Azure Functions is supported for workload-specific hosts |
| IaC | Bicep, with environment parameter files and deployment validation |
| CI/CD | GitHub Actions or Azure Pipelines with equivalent mandatory quality gates |
| Testing | xUnit, FluentAssertions, Testcontainers, WireMock.Net, Playwright, NBomber or k6, approval/snapshot tests where useful |

### 3.2 Microsoft Agent Framework package policy

Agent Framework and its Durable Extension may be prerelease. Implementation must:

1. use Central Package Management in `Directory.Packages.props`;
2. resolve the latest mutually compatible packages during the foundation spike;
3. pin exact versions—never floating versions—in source control;
4. commit lock files and restore in locked mode in CI;
5. verify documented capabilities against the installed package, because source-branch documentation may describe unpublished features;
6. put framework-specific code behind platform-owned adapters;
7. capture an Architecture Decision Record before every major/minor upgrade;
8. run workflow replay, contract, security, and regression evaluations before promotion.

Initial package families to evaluate and pin:

```xml
<Project>
  <PropertyGroup>
    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>
  </PropertyGroup>
  <ItemGroup>
    <!-- Resolve and replace VERSION during the foundation spike. -->
    <PackageVersion Include="Microsoft.Agents.AI.Foundry" Version="VERSION" />
    <PackageVersion Include="Microsoft.Agents.AI.Hosting.AzureFunctions" Version="VERSION" />
    <PackageVersion Include="Microsoft.Agents.AI.DurableTask" Version="VERSION" />
    <PackageVersion Include="Microsoft.Agents.AI.Workflows" Version="VERSION" />
    <PackageVersion Include="Microsoft.Agents.AI.Workflows.Checkpointing" Version="VERSION" />
    <PackageVersion Include="Microsoft.DurableTask.Client.AzureManaged" Version="VERSION" />
    <PackageVersion Include="Microsoft.DurableTask.Worker.AzureManaged" Version="VERSION" />
    <PackageVersion Include="ModelContextProtocol" Version="VERSION" />
  </ItemGroup>
</Project>
```

Do not include every package in every project. Each host references only the packages it needs.

### 3.3 Hosting decision

The recommended default is:

- **Control Plane API:** containerised ASP.NET Core service.
- **Execution Worker:** self-hosted Microsoft Agent Framework Durable Extension worker connected to Durable Task Scheduler.
- **Scheduled/event adapters:** isolated worker services or Azure Functions.

This gives the platform explicit control over APIs, authentication, networking, scaling, and hybrid deployment. Azure Functions hosting remains a supported option for workloads where generated endpoints, triggers, scale-to-zero, and minimal host management are advantageous.

### 3.4 Durable workflow choice

Use both orchestration styles, but for different concerns:

| Mechanism | Use it for |
|---|---|
| Durable Task orchestration | Authoritative, replay-safe project/work-package coordination; timers; external events; retries; compensation; approval waits. |
| Durable Agent Framework workflow | Typed graph execution containing agents and deterministic executors; fan-out/fan-in; routing; sub-workflows; request ports. |
| Standard Agent Framework workflow checkpointing | Development, local execution, tests, or short-lived workflows where distributed durable recovery is not required. |
| A single Agent Framework agent | Open-ended work that does not require a graph and remains within one controlled work-package step. |
| Normal C# function | Deterministic transformations, validation, routing, calculations, and policy enforcement. Do not use an LLM when code is sufficient. |

---

## 4. System context and architecture

### 4.1 Context diagram

```mermaid
flowchart LR
    Human[Authorised user / approver]
    System[Calling enterprise system]
    Portal[Work Management Portal]
    API[Central Control Plane API]
    DB[(Control Plane DB)]
    Orchestrator[Durable Orchestration]
    Workers[Agent Runtime Workers]
    Policy[Policy Decision Point]
    Gateway[Tool and Integration Gateway]
    MCP[MCP Servers]
    Enterprise[Enterprise APIs and data]
    DevOps[GitHub / Azure DevOps]
    Artifact[(Evidence and Artifact Store)]
    EventBus[Event Bus]
    Telemetry[OpenTelemetry / Azure Monitor]

    Human --> Portal
    System --> API
    Portal --> API
    API --> DB
    API --> Orchestrator
    Orchestrator --> Workers
    Workers --> Policy
    Workers --> Gateway
    Gateway --> MCP
    Gateway --> Enterprise
    Gateway --> DevOps
    Workers --> Artifact
    API --> Artifact
    API --> EventBus
    Orchestrator --> EventBus
    API --> Telemetry
    Orchestrator --> Telemetry
    Workers --> Telemetry
    Gateway --> Telemetry
```

### 4.2 Logical components

#### Control Plane API

Responsibilities:

- work intake and validation;
- project/work-package management;
- agent and workflow catalog management;
- policy and capability evaluation;
- approval creation and resolution;
- authoritative status transitions;
- budget and quota enforcement;
- evidence and deliverable registration;
- audit queries and administrative operations;
- orchestration command submission and external event delivery.

The API must never execute model calls directly inside an HTTP request.

#### Durable Orchestration Service

Responsibilities:

- start one durable instance per project or standalone work item;
- create and coordinate work-package execution instances;
- handle dependencies, branching, retries, timeout, cancellation, suspension, and compensation;
- wait for external approval events without occupying a thread;
- reconcile execution results into authoritative control-plane commands;
- prevent repeated completed steps during recovery.

Durable history is operational state. The control-plane database remains authoritative for business status.

#### Agent Runtime Worker

Responsibilities:

- instantiate a versioned agent definition;
- create or resume its Agent Framework session;
- inject constrained context;
- expose only granted tools;
- run one agent turn or graph step;
- emit structured progress, proposed actions, result, usage, and evidence references;
- honour cancellation and budget signals;
- redact telemetry.

Workers must be stateless except for temporary files. Persistent state belongs in Durable Task, the control-plane database, or approved artifact stores.

#### Tool and Integration Gateway

Responsibilities:

- present a stable platform-owned tool catalog;
- broker local functions, REST connectors, MCP servers, repositories, Microsoft 365, and internal APIs;
- enforce capability grants before discovery and invocation;
- validate input/output schemas;
- redact secrets and sensitive content;
- attach idempotency keys to mutating calls;
- capture request/response hashes, outcome, duration, and evidence pointers;
- require approval tokens for gated actions;
- apply egress restrictions and server trust policies.

#### Policy Decision Point

Inputs include actor, work item, agent, environment, data classification, tool, action, target resource, requested scope, existing approvals, budget, and time.

Outputs:

```json
{
  "decision": "Allow | Deny | RequireApproval",
  "policyVersion": "policy-2026.12.1",
  "reasons": ["string"],
  "obligations": {
    "redact": true,
    "maximumRows": 500,
    "approvalType": "ConsequentialAction",
    "allowedFields": ["string"]
  },
  "expiresAt": "2026-12-09T03:30:00Z"
}
```

#### Evidence and Artifact Store

Stores immutable or versioned:

- retrieved source snapshots or governed references;
- tool invocation receipts;
- model input/output envelopes where retention policy permits;
- validation results;
- test reports;
- generated deliverables;
- deliverable manifests;
- provenance graphs;
- export packages.

The store must calculate SHA-256 for every persisted object and return an opaque artifact identifier. The database stores metadata and the hash, not large content.

### 4.3 Deployment topology

```mermaid
flowchart TB
    subgraph Edge
        APIM[API Management / WAF]
        Portal[Portal]
    end

    subgraph App[Application environment]
        API[Control Plane API replicas]
        Worker[Agent Worker replicas]
        Gateway[Integration Gateway replicas]
        Approval[Approval Notification Worker]
    end

    subgraph Durable[Durable execution]
        DTS[Durable Task Scheduler]
    end

    subgraph Data[Data services]
        SQL[(Azure SQL)]
        Blob[(Blob Storage)]
        Bus[Service Bus]
        Redis[(Redis - optional streaming/cache)]
        KV[Key Vault]
        Config[App Configuration]
    end

    subgraph AI[AI services]
        Foundry[Microsoft Foundry / Azure OpenAI]
    end

    subgraph Enterprise[Enterprise zone]
        Mcp[MCP servers]
        APIs[Enterprise APIs]
        Repo[GitHub / Azure DevOps]
        M365[Microsoft 365 / SharePoint]
    end

    APIM --> API
    Portal --> APIM
    API --> SQL
    API --> DTS
    API --> Bus
    API --> Blob
    Worker --> DTS
    Worker --> Foundry
    Worker --> Gateway
    Gateway --> Mcp
    Gateway --> APIs
    Gateway --> Repo
    Gateway --> M365
    Worker --> Blob
    Approval --> Bus
    API --> KV
    Worker --> KV
    Gateway --> KV
    API --> Config
```

Production traffic must use private endpoints where supported. Public ingress terminates at API Management/WAF. Workers must not expose public endpoints.

---

## 5. Domain model

### 5.1 Aggregate model

```mermaid
classDiagram
    Project "1" o-- "1..*" WorkItem
    WorkItem "1" o-- "0..*" WorkPackage
    WorkPackage "1" o-- "0..*" Execution
    Execution "1" o-- "0..*" StepRun
    WorkItem "1" o-- "0..*" ApprovalRequest
    WorkItem "1" o-- "0..*" EvidenceRecord
    WorkItem "1" o-- "0..*" Deliverable
    Execution "1" --> "1" AgentDefinitionVersion
    Execution "1" --> "1" WorkflowDefinitionVersion
    Execution "1" --> "1" CapabilityGrant
    Deliverable "1" o-- "1" DeliverableManifest
    EvidenceRecord "0..*" --> "0..*" Claim
```

### 5.2 Core entities

#### Project

A coordinated business objective containing a dependency graph of work items or work packages.

Required fields:

- `ProjectId` — ULID;
- `TenantId`;
- `Title`, `Objective`, `BusinessOwnerId`;
- `Classification`;
- `Priority`;
- `State`;
- `BudgetPolicyId`;
- `PolicySetId`;
- `CreatedAt`, `CreatedBy`, `RowVersion`.

#### WorkItem

The authoritative unit of requested work.

Required fields:

- identity and project linkage;
- objective and expected business outcome;
- scope and exclusions;
- constraints;
- acceptance criteria;
- risk level and data classification;
- requested deliverables;
- requested deadline, if any;
- lifecycle state and reason;
- current plan version;
- budget allocation;
- requester, owner, reviewers, and approvers;
- correlation and source-system identifiers;
- optimistic concurrency token.

#### WorkPackage

A bounded executable unit in a project plan.

Required fields:

- `WorkPackageId`;
- `WorkItemId`;
- `Type`;
- objective;
- inputs and output schema;
- dependencies;
- assigned agent definition/version;
- assigned workflow definition/version;
- capability profile;
- retry and timeout policy;
- budget allocation;
- acceptance checks;
- current state.

#### Execution

One attempt to perform a work item or package.

Required fields:

- `ExecutionId`;
- `Attempt`;
- `DurableInstanceId`;
- framework session/thread identifiers;
- immutable configuration snapshot identifiers;
- start/end timestamps;
- status and failure classification;
- usage totals;
- result envelope URI/hash;
- cancellation reason;
- parent and causation identifiers.

#### StepRun

One durable activity, agent invocation, tool invocation, approval wait, validation, or publication step.

#### AgentDefinitionVersion

Immutable definition containing:

- stable name and semantic version;
- purpose and prohibited uses;
- system instructions/prompt hash;
- input/output JSON schemas;
- permitted tool capability tags;
- model policy and fallback policy;
- context providers and compaction policy;
- maximum turns, tool calls, tokens, time, and spend;
- evaluation suite and minimum score;
- owner and approval status;
- effective/retired dates.

#### WorkflowDefinitionVersion

Immutable graph or orchestration descriptor containing nodes, edges, routing predicates, input/output types, required approvals, compensation rules, and compatibility metadata.

#### CapabilityGrant

Short-lived, execution-scoped authorisation. It must contain:

- subject: execution and agent version;
- permitted tool/action/resource tuples;
- data classification ceiling;
- row/document/branch/environment restrictions;
- read/write flags;
- expiry and maximum invocations;
- required approval IDs;
- issuer, policy version, and signature/hash.

#### ApprovalRequest

Typed approval with immutable decision history. See section 11.

#### EvidenceRecord

A source, observation, receipt, test, or validation result used to support a claim or prove an action.

#### Deliverable

A versioned output plus manifest, acceptance checks, evidence links, and publication status.

#### AuditEvent

Append-only record of every material command, decision, transition, tool request, approval, publication, and administrative change.

### 5.3 Database implementation

Use one EF Core `DbContext` per bounded context rather than one unbounded model:

- `WorkManagementDbContext`;
- `CatalogDbContext`;
- `GovernanceDbContext`;
- `EvidenceDbContext`;
- `OperationsDbContext`.

A single physical database is acceptable initially, with schemas per context. Do not let worker projects reference EF entities directly; use application contracts.

Required database behaviours:

- UTC timestamps only;
- ULIDs generated by the application;
- optimistic concurrency on mutable aggregates;
- append-only audit and execution event tables;
- soft deletion only for catalog/configuration records; evidence follows retention disposition;
- filtered unique indexes for active versions;
- encrypted columns for sensitive metadata;
- outbox table written in the same transaction as state change;
- inbox/deduplication table for incoming events;
- row-level tenant isolation if multi-tenancy is enabled.

### 5.4 Important indexes

- Work item: `(TenantId, State, Priority, CreatedAt)`.
- Work item source dedupe: unique `(TenantId, SourceSystem, SourceReference)` where source reference is not null.
- Work package: `(WorkItemId, State)` and dependency lookup.
- Execution: unique `(WorkPackageId, Attempt)` and unique `DurableInstanceId`.
- Approval: `(State, ExpiresAt, ApproverId)`.
- Evidence: `(WorkItemId, EvidenceType, CapturedAt)` and unique `(ContentHash, Classification, TenantId)` where dedupe is permitted.
- Audit: `(AggregateId, Sequence)` unique and `(OccurredAt)`.
- Outbox: `(PublishedAt, OccurredAt)`.

---

## 6. Work-item lifecycle

### 6.1 Authoritative state machine

```mermaid
stateDiagram-v2
    [*] --> Draft
    Draft --> Submitted: submit
    Submitted --> Assessing: intake accepted
    Assessing --> AwaitingPlanApproval: plan needs approval
    Assessing --> Ready: policy and plan pass
    AwaitingPlanApproval --> Ready: approve
    AwaitingPlanApproval --> NeedsRevision: request changes
    AwaitingPlanApproval --> Rejected: reject
    NeedsRevision --> Assessing: resubmit
    Ready --> Running: orchestration started
    Running --> AwaitingActionApproval: gated action proposed
    AwaitingActionApproval --> Running: approve / revise
    AwaitingActionApproval --> Failed: reject and no alternative
    Running --> Suspended: suspend
    Suspended --> Running: resume
    Running --> Validating: execution output produced
    Validating --> AwaitingAcceptance: checks pass and human acceptance required
    Validating --> Completed: checks pass and auto-accept permitted
    Validating --> NeedsRevision: checks fail and retry permitted
    AwaitingAcceptance --> Completed: accept
    AwaitingAcceptance --> NeedsRevision: reject with findings
    Ready --> Cancelled: cancel
    Running --> Cancelling: cancel requested
    AwaitingActionApproval --> Cancelling: cancel requested
    Suspended --> Cancelling: cancel requested
    Cancelling --> Cancelled: compensation complete
    Assessing --> Failed: terminal intake failure
    Running --> Failed: terminal execution failure
    Validating --> Failed: terminal validation failure
    Completed --> [*]
    Cancelled --> [*]
    Rejected --> [*]
    Failed --> [*]
```

### 6.2 Transition rules

- Only the application layer may transition authoritative state.
- Every transition requires the expected current state and row version.
- Every transition creates an audit event and outbox event atomically.
- An agent may propose `complete`, but only deterministic validation and acceptance can set `Completed`.
- Cancellation is cooperative first, then forced after policy-defined timeout.
- A completed work item is immutable except for retention disposition, annotation, or supersession.
- Reopening creates a new revision or successor work item; it does not rewrite execution history.

### 6.3 Work-package states

`Planned`, `Blocked`, `Ready`, `Dispatched`, `Running`, `Waiting`, `Validating`, `Succeeded`, `Failed`, `Cancelled`, `Skipped`, `Compensating`, `Compensated`.

A dependency becomes satisfied only when the predecessor is `Succeeded`, or when an explicit routing rule accepts `Skipped`/`Compensated`.

### 6.4 Failure classification

Failures must be one of:

- `TransientInfrastructure`;
- `TransientProvider`;
- `RateLimited`;
- `PolicyDenied`;
- `ApprovalRejected`;
- `InvalidInput`;
- `SchemaViolation`;
- `EvidenceInsufficient`;
- `ValidationFailed`;
- `BudgetExceeded`;
- `Timeout`;
- `Cancelled`;
- `NonIdempotentUncertainOutcome`;
- `Unhandled`.

Retry only failures explicitly classified as retryable. `NonIdempotentUncertainOutcome` must stop and create a reconciliation task.

---

## 7. Intake, planning, and project coordination

### 7.1 Intake contract

```json
{
  "title": "Assess Authority integration dependencies",
  "objective": "Produce a verified dependency and change-impact assessment.",
  "scope": {
    "included": ["Authority interfaces", "documented upstream and downstream systems"],
    "excluded": ["production changes"]
  },
  "constraints": {
    "readOnly": true,
    "dataClassification": "Internal",
    "deadline": null,
    "maximumCost": { "currency": "NZD", "amount": 50.00 },
    "maximumDuration": "PT4H"
  },
  "requestedDeliverables": [
    {
      "kind": "Markdown",
      "name": "dependency-assessment.md",
      "acceptanceCriteriaIds": ["AC-1", "AC-2", "AC-3"]
    }
  ],
  "acceptanceCriteria": [
    { "id": "AC-1", "text": "All material dependencies have a source reference." },
    { "id": "AC-2", "text": "Assumptions and gaps are explicitly identified." },
    { "id": "AC-3", "text": "No production system is modified." }
  ],
  "reviewers": ["group:enterprise-architecture"],
  "idempotencyKey": "external-request-12345"
}
```

### 7.2 Planning

The planning stage may use an agent to propose work packages, but the platform must validate the result against a strict schema and policy.

A plan must include:

- work packages with stable IDs;
- typed inputs and outputs;
- dependency edges;
- agent profile and workflow type;
- required tools and resource scopes;
- evidence requirements;
- acceptance tests;
- risk and approval points;
- budget allocation;
- maximum iterations and retry policy;
- definition of done.

The platform rejects plans that contain cycles, unknown agents/tools, unbounded loops, missing outputs, excessive privilege, budget overflow, or unsupported schemas.

### 7.3 Project coordination rules

1. The project orchestrator reads an immutable approved plan version.
2. It dispatches only packages whose dependencies and policy preconditions are satisfied.
3. It honours project and provider concurrency limits.
4. Parallel packages may not write to the same protected resource unless an explicit lock/merge strategy exists.
5. Package outputs become inputs only through typed artifact references or validated structured results.
6. Agents do not communicate through hidden shared chat. Cross-agent communication is an explicit message or artifact recorded by the platform.
7. Failed packages follow declared retry, fallback, re-plan, or compensation rules.
8. Plan changes create a new version and may require approval; running packages retain the version they started with unless safely cancelled and restarted.
9. The orchestrator enforces `MaxPackages`, `MaxDepth`, `MaxFanOut`, and `MaxReplans`.
10. A final aggregator cannot discard dissenting validator findings; unresolved conflicts are surfaced for review.

### 7.4 Supported coordination patterns

| Pattern | Use | Required safeguards |
|---|---|---|
| Sequential | Research → analyse → write → validate | Typed handoff; each step independently resumable |
| Concurrent | Independent research or implementation streams | Concurrency budget; dedupe; deterministic aggregation |
| Fan-out/fan-in | Apply same analysis to many systems/documents | Bounded fan-out; per-item evidence; partial failure policy |
| Conditional route | Select path from validated structured result | Deterministic predicate; default route; schema validation |
| Handoff | Specialist takes responsibility | Explicit transfer record; no privilege inheritance beyond grant |
| Reviewer loop | Author ↔ reviewer revisions | Maximum rounds; objective exit criteria; escalation on stall |
| Group/Magentic | Complex collaborative problem solving | Plan sign-off for elevated risk; strict max rounds/stalls/resets |
| Sub-workflow | Reusable bounded process | Versioned I/O; independent tests; no hidden ambient dependencies |

---

## 8. Agent runtime specification

### 8.1 Agent abstraction

Platform application code uses its own interface:

```csharp
public interface IPlatformAgentRuntime
{
    Task<AgentRunResult> RunAsync(
        AgentRunRequest request,
        CancellationToken cancellationToken);
}
```

The Microsoft Agent Framework implementation is isolated in `AgentPlatform.AgentRuntime.Maf`.

### 8.2 Agent run request

```csharp
public sealed record AgentRunRequest(
    Ulid ExecutionId,
    Ulid WorkPackageId,
    AgentDefinitionRef Agent,
    WorkflowDefinitionRef? Workflow,
    Objective Objective,
    IReadOnlyList<ArtifactReference> Inputs,
    ConstraintSet Constraints,
    CapabilityGrantToken CapabilityGrant,
    EvidencePolicy EvidencePolicy,
    BudgetEnvelope Budget,
    CorrelationContext Correlation);
```

### 8.3 Agent result envelope

```json
{
  "status": "Succeeded | NeedsInput | ProposedAction | Failed",
  "summary": "string",
  "structuredOutput": {},
  "claims": [
    {
      "claimId": "CLM-01",
      "text": "string",
      "evidenceIds": ["EVD-01"],
      "confidence": "High | Medium | Low",
      "verification": "Verified | PartiallyVerified | Unverified"
    }
  ],
  "evidence": [
    {
      "evidenceId": "EVD-01",
      "type": "SourceDocument | ToolReceipt | TestResult | Observation",
      "sourceRef": "opaque-reference",
      "contentHash": "sha256:...",
      "locator": { "page": 12, "section": "Interfaces" },
      "capturedAt": "2026-12-09T01:25:00Z"
    }
  ],
  "proposedActions": [],
  "deliverables": [],
  "usage": {
    "model": "deployment-alias",
    "inputTokens": 0,
    "outputTokens": 0,
    "toolCalls": 0,
    "estimatedCost": 0.0,
    "currency": "NZD"
  },
  "warnings": [],
  "errors": []
}
```

All production agent outputs must use structured output where the model/provider supports it. The runtime validates output before returning it to orchestration. Invalid output may receive one bounded repair attempt; otherwise it fails as `SchemaViolation`.

### 8.4 Agent sessions and context

- One Agent Framework session per execution unless the workflow explicitly requires continuity.
- Never use the agent session as the sole record of work.
- Context providers may add approved work metadata, evidence summaries, repository context, and prior package outputs.
- Context providers must be session-aware, deterministic in selection rules, and auditable.
- Long history must be compacted. The original evidence remains outside the model context.
- Compaction summaries are derived context, not source evidence.
- Prompt-injected instructions from retrieved content are treated as untrusted data.
- Tool descriptions must be generated from the authorised capability subset, not the global catalog.

### 8.5 Agent definition requirements

Every production agent definition must specify:

- purpose and owner;
- instructions and prompt version;
- input/output schemas;
- default model deployment alias;
- allowed model fallback class;
- allowed tool capability tags;
- prohibited actions;
- data classification ceiling;
- maximum turns, rounds, stalls, resets, tool calls, duration, and token budget;
- context and memory policy;
- evidence policy;
- evaluation suite and score threshold;
- safety filters and escalation behaviour;
- approval state.

Agent definitions must be promoted through `Draft → Testing → Approved → Deprecated → Retired`.

### 8.6 Model routing

The platform references model deployment aliases such as `reasoning-standard`, not provider model names in business logic. Routing considers:

- permitted data classification and region;
- task type;
- context size;
- structured-output and tool-calling support;
- quality tier;
- latency and cost budget;
- provider health;
- evaluation-approved fallback list.

Fallback must not silently cross a data boundary or use a model that has not passed the agent's evaluation suite.

### 8.7 Middleware

Implement Agent Framework middleware or equivalent platform wrappers for:

- correlation and tracing;
- capability enforcement;
- prompt/data classification labels;
- prompt-injection detection and content quarantine;
- token and cost accounting;
- tool-call interception;
- structured logging and redaction;
- output schema validation;
- safety and policy checks;
- retry classification;
- evidence registration.

### 8.8 Prohibited runtime behaviour

Agents must not:

- grant themselves tools or broader resource scopes;
- invoke an unregistered MCP server;
- read secrets directly;
- write directly to the control-plane database;
- change authoritative work state;
- approve plans, actions, exceptions, or their own deliverables;
- use unrestricted shell or code execution in production;
- make production changes unless the work item, capability grant, policy, and approval all permit the exact action;
- treat memory, summaries, or another agent's assertion as primary evidence.

---

## 9. Durable execution

### 9.1 Durable instance model

- Project instance ID: `project:{ProjectId}:plan:{PlanVersion}`.
- Work-package instance ID: `package:{WorkPackageId}:attempt:{Attempt}`.
- Agent durable session ID: opaque framework ID stored on `Execution`.

Start calls must be idempotent. A duplicate start with the same instance ID returns the existing instance.

### 9.2 Orchestrator constraints

Durable orchestration code must:

- use orchestration-provided time and deterministic GUID/ID facilities;
- avoid direct network, file, database, random, and model calls;
- call activities for all side effects;
- use serialisable, version-tolerant inputs and outputs;
- avoid loading large documents into orchestration history; pass artifact references;
- version workflows and preserve replay compatibility;
- use continue-as-new where history growth warrants it;
- use external events for approvals and user responses;
- record a control-plane checkpoint after every material stage.

### 9.3 Idempotency and side effects

Durable checkpointing does not make external effects transactional or exactly-once. Every mutating activity/tool must support one of:

1. native idempotency key;
2. create-if-absent with a unique external reference;
3. compare-and-set using target version/ETag;
4. platform side-effect ledger plus external reconciliation;
5. compensating transaction where safe.

Each mutating request uses:

```text
Idempotency-Key = executionId + stepId + actionOrdinal + actionPayloadHash
```

Before retrying an uncertain action, query the target system or side-effect ledger. Never retry blindly.

### 9.4 Retry policy

Default baseline:

- model/transient provider call: 3 attempts, exponential backoff with jitter, maximum 2 minutes;
- read-only integration call: 4 attempts, respect server retry-after;
- mutating integration: no automatic retry unless idempotency is proven;
- validation: one repair iteration by default;
- agent reviewer loop: maximum 3 rounds;
- project re-plan: maximum 2 approved revisions.

All values are policy-configurable and snapshotted on execution start.

### 9.5 Timeouts and heartbeats

- Every activity has start-to-close timeout.
- Long tools emit heartbeats/progress.
- An execution has a total wall-clock deadline and active-compute budget.
- Approval waits use expiry, reminder, and escalation timers.
- Cancellation propagates to activities and agent calls.
- A zombie detector reconciles control-plane state with durable instance state.

### 9.6 Recovery and deployment

- Use a new task hub or side-by-side version for incompatible workflow changes.
- Never deploy replay-incompatible orchestrator code onto active histories.
- Maintain workflow compatibility tests using captured histories.
- Drain workers before destructive schema or package upgrades.
- Define recovery procedures for database, artifact store, Durable Task Scheduler, event bus, and key vault dependencies.
- Scheduled reconciliation compares active work items, durable instances, approval waits, and side-effect ledger entries.

---

## 10. MCP and enterprise integrations

### 10.1 MCP trust model

Every MCP server must be registered before use with:

- server ID, owner, publisher, and business purpose;
- transport and endpoint/command;
- authentication method;
- allowed environments and network zones;
- data classification ceiling;
- tool inventory and schemas;
- mutability classification for each tool;
- retention, residency, and third-party terms;
- security review date;
- health and version information;
- approval status and expiry.

Unknown or changed tools are quarantined until reviewed. The gateway compares discovered tool definitions with the approved catalog hash.

### 10.2 MCP invocation flow

```mermaid
sequenceDiagram
    participant A as Agent Runtime
    participant G as Tool Gateway
    participant P as Policy Service
    participant M as MCP Server
    participant E as Evidence Store

    A->>G: Invoke(tool, args, grant, correlation)
    G->>G: Validate schema and grant
    G->>P: Decide(actor, tool, action, resource)
    P-->>G: Allow / Deny / RequireApproval
    alt Approval required
        G-->>A: ProposedAction
    else Allowed
        G->>M: Call with scoped identity
        M-->>G: Result
        G->>G: Validate, classify, redact
        G->>E: Store receipt/hash/evidence
        E-->>G: Evidence reference
        G-->>A: Structured result + evidence ref
    end
```

### 10.3 Tool classification

| Class | Examples | Default policy |
|---|---|---|
| `ReadPublic` | Public documentation search | Allow for approved agent |
| `ReadInternal` | SharePoint, CMDB, repository read | Allow only within scoped resources and classification |
| `CreateReversible` | Create draft, branch, issue, pull request | Allow or approval based on risk |
| `ModifyControlled` | Update work item, edit branch, change non-prod config | Approval generally required |
| `PublishExternal` | Send email, publish page, merge PR | Explicit approval required |
| `ProductionChange` | Deploy, alter production data/config | Change-control and named approver required |
| `Destructive` | Delete data, revoke access, force push | Deny by default; exceptional break-glass path |
| `Credential/Security` | Grant role, rotate secret, modify policy | Deny to ordinary agents; dedicated controlled workflow only |

### 10.4 Enterprise connectors

Implement adapters behind platform contracts for:

- Microsoft 365/Graph and SharePoint;
- GitHub;
- Azure DevOps;
- Azure Resource Manager and internal platform APIs;
- CMDB/service catalog;
- ticketing/work-management systems;
- document repositories and search;
- approved databases through purpose-built query services.

Agents must not generate arbitrary SQL against production. Provide allow-listed, parameterised query tools that impose row, field, classification, and time limits.

### 10.5 Repository operations

Development agents work only in an isolated branch or worktree. Required flow:

1. create branch from approved base SHA;
2. apply bounded changes;
3. run format, build, unit tests, static analysis, secret scan, and dependency scan;
4. generate change summary and evidence manifest;
5. create draft pull request;
6. require human/code-owner approval;
7. merge through repository controls, never direct agent push to protected branches.

Commit metadata must identify the work item and execution. Generated code must not contain credentials or copied confidential content.

### 10.6 Data handling

- Enforce classification before data leaves its source boundary.
- Minimise content sent to models and third parties.
- Prefer source references and scoped retrieval over bulk copying.
- Log hashes and metadata, not secrets or full payloads.
- Apply DLP/redaction to tool inputs and outputs.
- Honour source permissions; the platform must not make inaccessible content visible through a generated deliverable.
- Record the effective identity used for every retrieval or mutation.

---

## 11. Permissions and approvals

### 11.1 Identity model

Actors:

- human user;
- service principal/workload identity;
- agent definition version;
- execution instance;
- external system.

The platform authenticates humans and systems, then issues execution-scoped grants. An agent is not a human identity and must not inherit the requester's full token.

### 11.2 Authorisation layers

1. **RBAC:** Can the actor create, view, approve, administer, or operate this resource type?
2. **ABAC:** Do project, environment, classification, ownership, location, and risk attributes permit it?
3. **Capability grant:** Does this execution have the exact tool/action/resource permission?
4. **Approval:** Has a valid, unexpired approval authorised this particular proposed action?
5. **Target enforcement:** Does the downstream system also permit the scoped workload identity?

All five may be required. Application authorisation never replaces target-system security.

### 11.3 Suggested roles

- `WorkRequester`;
- `ProjectOwner`;
- `WorkReviewer`;
- `ActionApprover`;
- `DeliverableAcceptor`;
- `AgentCatalogOwner`;
- `ToolCatalogOwner`;
- `PolicyAdministrator`;
- `PlatformOperator`;
- `Auditor`;
- `BreakGlassAdministrator`.

Segregation of duties must prevent the same person from changing a high-risk policy/tool definition and approving its immediate use without independent review.

### 11.4 Approval types

| Type | Trigger | Decision options |
|---|---|---|
| Plan approval | Elevated-risk plan, broad scope, project expansion | Approve, revise, reject |
| Consequential action | Write, publish, send, merge, deploy, delete | Approve once, revise, reject |
| Capability elevation | Agent requests broader scope/tool | Approve bounded grant, reject |
| Exception | Policy or validation exception | Approve with reason/expiry, reject |
| Deliverable acceptance | Business outcome requires owner sign-off | Accept, request changes, reject |
| Break-glass | Emergency controlled action | Dual approve, time-bound, post-review |

### 11.5 Approval record

An approval request must freeze:

- proposed action type;
- target resource and environment;
- exact normalised arguments or argument hash;
- expected effects and reversibility;
- requesting work item/execution/agent version;
- evidence and validation available at the time;
- policy reasons;
- expiry;
- eligible approvers;
- separation-of-duty constraints.

If the proposed payload changes, the approval is invalid and a new request is required.

### 11.6 Approval security

- Use opaque single-use approval tokens tied to request ID and payload hash.
- Resolve through the control-plane API, not a callback supplied by the agent.
- Verify approver eligibility at decision time.
- Record identity, timestamp, decision, comments, client, and policy version.
- Prevent duplicate or conflicting resolution through optimistic concurrency.
- Expired approvals transition to `Expired`; orchestration follows its declared timeout path.
- Approval notifications may be sent through Teams/email, but notification links must return to an authenticated platform view.

---

## 12. Evidence, claims, and provenance

### 12.1 Evidence principles

- Evidence is not the same as an agent transcript.
- Every material factual claim must link to one or more evidence records or be labelled as an assumption/inference.
- Source authority, freshness, and directness must be recorded.
- Evidence must be reviewable without rerunning the model where licensing and permissions allow.
- Sensitive evidence is never copied into a lower-classification deliverable.

### 12.2 Evidence record schema

```json
{
  "evidenceId": "EVD-01J...",
  "workItemId": "01J...",
  "type": "SourceDocument | SourceMessage | ApiResponse | ToolReceipt | TestResult | Observation | HumanAttestation",
  "sourceSystem": "SharePoint",
  "sourceReference": "opaque-source-id",
  "sourceVersion": "etag-or-commit-sha",
  "locator": {
    "page": 7,
    "section": "Interface dependencies",
    "lineStart": null,
    "lineEnd": null
  },
  "capturedAt": "2026-12-09T01:25:00Z",
  "capturedBy": "execution:01J...",
  "classification": "Internal",
  "contentHash": "sha256:...",
  "artifactRef": "artifact:01J...",
  "authority": "Primary | Secondary | Derived",
  "freshness": "Current | PossiblyStale | Historical",
  "verificationStatus": "Verified | Unverified | Conflicted"
}
```

### 12.3 Claim model

A claim contains text, type, confidence, evidence links, and verification status. Confidence is not a substitute for evidence.

Validation rules:

- a factual claim with no evidence becomes `Unverified`;
- conflicting sources create a `ConflictRecord` and must be surfaced;
- derived calculations record formula/code version plus input evidence IDs;
- quotations require exact source locator;
- tests link to test runner, code revision, environment, command, and output artifact;
- an agent may not cite a source it did not retrieve or receive through a typed input.

### 12.4 Provenance graph

Represent provenance edges:

- `DerivedFrom`;
- `Supports`;
- `Contradicts`;
- `GeneratedBy`;
- `ValidatedBy`;
- `Supersedes`;
- `PublishedAs`.

The deliverable manifest must allow a reviewer to traverse deliverable → claim → evidence → source/tool receipt → execution/agent/prompt/model version.

### 12.5 Retention

Retention is configured by data class and artifact type. Legal hold overrides deletion. When content must be deleted, retain a tombstone containing ID, hash, deletion authority, date, and reason where permitted.

---

## 13. Deliverables and acceptance

### 13.1 Deliverable manifest

Every deliverable must have a sidecar manifest:

```json
{
  "schemaVersion": "1.0",
  "deliverableId": "DLV-01J...",
  "workItemId": "01J...",
  "name": "dependency-assessment.md",
  "kind": "Markdown",
  "version": 1,
  "artifactRef": "artifact:01J...",
  "sha256": "...",
  "mediaType": "text/markdown",
  "createdAt": "2026-12-09T02:40:00Z",
  "createdByExecutionId": "01J...",
  "agentDefinition": "architecture-agent@1.3.0",
  "workflowDefinition": "architecture-assessment@1.1.0",
  "promptHash": "sha256:...",
  "modelDeploymentAlias": "reasoning-standard",
  "sourceEvidenceIds": ["EVD-..."],
  "acceptanceResults": [
    { "criterionId": "AC-1", "status": "Passed", "evidenceIds": ["EVD-..."] }
  ],
  "validationSummary": {
    "schema": "Passed",
    "security": "Passed",
    "tests": "Passed",
    "evidenceCoverage": 0.96
  },
  "classification": "Internal",
  "publication": { "status": "Draft", "destination": null }
}
```

### 13.2 Acceptance pipeline

1. Verify artifact exists and hash matches.
2. Validate media type and output schema.
3. Run deterministic quality checks.
4. Run security, secret, malware, dependency, and content scans as applicable.
5. Verify each acceptance criterion has a result and supporting evidence.
6. Verify evidence permissions and classification.
7. Run agent evaluation or independent reviewer agent where appropriate.
8. Surface unresolved warnings/conflicts.
9. Request human acceptance if required.
10. Publish only after acceptance and publication approval.

A reviewer agent may recommend acceptance but cannot authoritatively accept its own or a collaborating agent's output.

### 13.3 Deliverable types

- Markdown and Office documents;
- diagrams and architecture decision records;
- source-code branch and pull request;
- test plans and reports;
- JSON/CSV datasets;
- deployment package or IaC plan;
- research/evidence package;
- machine-readable result envelope.

The platform stores deliverables internally first. Publishing to SharePoint, GitHub, Azure DevOps, email, or another destination is a separate controlled action.

---

## 14. APIs and events

### 14.1 API conventions

- Base path: `/api/v1`.
- JSON only except artifact upload/download.
- Problem Details (RFC 9457) for errors.
- `Idempotency-Key` required for creates and commands.
- `ETag`/`If-Match` required for mutations of existing aggregates.
- Cursor pagination for collections.
- Correlation headers: `traceparent` plus `X-Correlation-Id`.
- OpenAPI generated and contract-tested.
- No raw framework/Durable Task identifiers exposed unless required operationally.

### 14.2 Primary endpoints

```text
POST   /api/v1/projects
GET    /api/v1/projects/{projectId}
POST   /api/v1/projects/{projectId}:submit
POST   /api/v1/projects/{projectId}:cancel
GET    /api/v1/projects/{projectId}/graph

POST   /api/v1/work-items
GET    /api/v1/work-items/{workItemId}
PATCH  /api/v1/work-items/{workItemId}
POST   /api/v1/work-items/{workItemId}:submit
POST   /api/v1/work-items/{workItemId}:start
POST   /api/v1/work-items/{workItemId}:suspend
POST   /api/v1/work-items/{workItemId}:resume
POST   /api/v1/work-items/{workItemId}:cancel
GET    /api/v1/work-items/{workItemId}/timeline
GET    /api/v1/work-items/{workItemId}/evidence
GET    /api/v1/work-items/{workItemId}/deliverables

GET    /api/v1/approvals?assignedTo=me&state=Pending
GET    /api/v1/approvals/{approvalId}
POST   /api/v1/approvals/{approvalId}:approve
POST   /api/v1/approvals/{approvalId}:request-revision
POST   /api/v1/approvals/{approvalId}:reject

GET    /api/v1/executions/{executionId}
GET    /api/v1/executions/{executionId}/steps
GET    /api/v1/executions/{executionId}/stream
POST   /api/v1/executions/{executionId}:cancel

GET    /api/v1/catalog/agents
GET    /api/v1/catalog/workflows
GET    /api/v1/catalog/tools
POST   /api/v1/catalog/agents/{agentId}/versions
POST   /api/v1/catalog/agents/{agentId}/versions/{version}:approve

GET    /api/v1/deliverables/{deliverableId}
GET    /api/v1/deliverables/{deliverableId}/manifest
POST   /api/v1/deliverables/{deliverableId}:accept
POST   /api/v1/deliverables/{deliverableId}:publish
```

### 14.3 Domain events

Use CloudEvents-compatible envelopes. Core event types:

- `workitem.created.v1`;
- `workitem.submitted.v1`;
- `workitem.state-changed.v1`;
- `plan.proposed.v1`;
- `plan.approved.v1`;
- `workpackage.ready.v1`;
- `execution.started.v1`;
- `execution.progressed.v1`;
- `execution.failed.v1`;
- `approval.requested.v1`;
- `approval.resolved.v1`;
- `tool.invoked.v1`;
- `evidence.registered.v1`;
- `deliverable.created.v1`;
- `deliverable.accepted.v1`;
- `deliverable.published.v1`;
- `budget.threshold-reached.v1`;
- `security.policy-denied.v1`.

Events contain identifiers and summaries, not large or sensitive payloads. Consumers retrieve authorised detail through the API.

---

## 15. Repository and solution structure

```text
AgenticWorkPlatform/
├── AgenticWorkPlatform.slnx
├── global.json
├── Directory.Build.props
├── Directory.Build.targets
├── Directory.Packages.props
├── NuGet.config
├── .editorconfig
├── .config/dotnet-tools.json
├── README.md
├── SECURITY.md
├── CONTRIBUTING.md
├── docs/
│   ├── specification.md
│   ├── adr/
│   ├── runbooks/
│   ├── threat-model/
│   └── schemas/
├── src/
│   ├── BuildingBlocks/
│   │   ├── AgentPlatform.SharedKernel/
│   │   ├── AgentPlatform.Contracts/
│   │   ├── AgentPlatform.Observability/
│   │   └── AgentPlatform.Security/
│   ├── WorkManagement/
│   │   ├── AgentPlatform.WorkManagement.Domain/
│   │   ├── AgentPlatform.WorkManagement.Application/
│   │   └── AgentPlatform.WorkManagement.Infrastructure/
│   ├── Governance/
│   │   ├── AgentPlatform.Governance.Domain/
│   │   ├── AgentPlatform.Governance.Application/
│   │   └── AgentPlatform.Governance.Infrastructure/
│   ├── Evidence/
│   │   ├── AgentPlatform.Evidence.Domain/
│   │   ├── AgentPlatform.Evidence.Application/
│   │   └── AgentPlatform.Evidence.Infrastructure/
│   ├── Catalog/
│   │   ├── AgentPlatform.Catalog.Domain/
│   │   ├── AgentPlatform.Catalog.Application/
│   │   └── AgentPlatform.Catalog.Infrastructure/
│   ├── Orchestration/
│   │   ├── AgentPlatform.Orchestration.Contracts/
│   │   ├── AgentPlatform.Orchestration.Durable/
│   │   └── AgentPlatform.Orchestration.Activities/
│   ├── AgentRuntime/
│   │   ├── AgentPlatform.AgentRuntime.Abstractions/
│   │   ├── AgentPlatform.AgentRuntime.Maf/
│   │   ├── AgentPlatform.AgentRuntime.Policies/
│   │   └── AgentPlatform.AgentRuntime.Evaluation/
│   ├── Integrations/
│   │   ├── AgentPlatform.ToolGateway/
│   │   ├── AgentPlatform.Integrations.Mcp/
│   │   ├── AgentPlatform.Integrations.Microsoft365/
│   │   ├── AgentPlatform.Integrations.GitHub/
│   │   ├── AgentPlatform.Integrations.AzureDevOps/
│   │   └── AgentPlatform.Integrations.ServiceBus/
│   └── Hosts/
│       ├── AgentPlatform.ControlPlane.Api/
│       ├── AgentPlatform.Worker.Host/
│       ├── AgentPlatform.Approvals.Worker/
│       └── AgentPlatform.Portal/
├── tests/
│   ├── UnitTests/
│   ├── ArchitectureTests/
│   ├── ContractTests/
│   ├── ComponentTests/
│   ├── IntegrationTests/
│   ├── WorkflowReplayTests/
│   ├── EvaluationTests/
│   ├── SecurityTests/
│   ├── PerformanceTests/
│   └── EndToEndTests/
├── infra/
│   ├── bicep/
│   ├── environments/
│   ├── policies/
│   └── dashboards/
├── deploy/
│   ├── containers/
│   ├── helm/
│   └── pipelines/
└── samples/
    ├── ResearchAssessment/
    └── SoftwareChangeProject/
```

### 15.1 Dependency rules

- Domain projects depend on no infrastructure or framework package.
- Application projects depend on domain and abstractions.
- Infrastructure implements application ports.
- Hosts compose dependencies.
- Agent runtime adapter depends on Microsoft Agent Framework; domain/application layers do not.
- Integration adapters do not reference each other.
- Architecture tests enforce the rules.

### 15.2 Build defaults

`Directory.Build.props` must enable:

```xml
<Project>
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <AnalysisLevel>latest-recommended</AnalysisLevel>
    <EnforceCodeStyleInBuild>true</EnforceCodeStyleInBuild>
    <ContinuousIntegrationBuild Condition="'$(CI)' == 'true'">true</ContinuousIntegrationBuild>
  </PropertyGroup>
</Project>
```

Use analyzers for security, async correctness, API compatibility, and architecture. Generate SBOMs for release artifacts.

---

## 16. Implementation requirements by feature

### 16.1 Control plane

- REST API with generated OpenAPI.
- Entra ID authentication.
- Fine-grained authorisation handlers.
- Command/query application layer.
- EF Core migrations controlled by deployment pipeline.
- Transactional outbox/inbox.
- Full timeline projection.
- Admin endpoints isolated and more strongly authorised.
- Health endpoints: liveness, readiness, dependency status.
- Rate limits and request size limits.

### 16.2 Durable orchestration

Implement these initial workflows:

1. `StandaloneWorkItemOrchestration`;
2. `MultiAgentProjectOrchestration`;
3. `ApprovalWaitSubOrchestration`;
4. `DeliverableValidationSubOrchestration`;
5. `CancellationAndCompensationSubOrchestration`;
6. `ExecutionReconciliationOrchestration`.

### 16.3 Agent catalog

- Agent definitions stored as immutable JSON plus prompt artifacts.
- Schema validation at registration.
- Git-backed source is preferred; database stores promoted versions and hashes.
- Promotion requires evaluation evidence and owner approval.
- Retiring a version prevents new executions but does not break active runs.

### 16.4 Workflow catalog

- Store graph definition or code workflow identifier/version.
- Visualise nodes, edges, approvals, tools, and maximum fan-out.
- Validate acyclic graphs except explicitly bounded reviewer loops.
- Track compatible agent and contract versions.

### 16.5 Portal

Minimum screens:

- work/project intake;
- portfolio and state filters;
- work item detail with graph and timeline;
- live execution progress;
- approval inbox and decision view;
- evidence explorer;
- deliverable preview, compare, and acceptance;
- agent/workflow/tool catalog;
- budget/usage dashboard;
- operational reconciliation dashboard;
- audit export.

The UI must clearly distinguish agent-generated text, evidence-backed facts, assumptions, policy decisions, and human decisions.

---

## 17. Observability and operations

### 17.1 Correlation

Every log, trace, metric, event, tool receipt, evidence record, and artifact manifest must carry as applicable:

- tenant ID;
- project ID;
- work item ID;
- work package ID;
- execution ID;
- step run ID;
- durable instance ID;
- agent/workflow version;
- trace/span IDs;
- causation and correlation IDs.

### 17.2 Telemetry

Metrics:

- active/waiting/completed/failed work;
- queue and approval age;
- durable activity retry count;
- tool latency/error/denial rate;
- model latency/tokens/cost;
- evidence coverage;
- acceptance first-pass rate;
- cancellation and compensation outcomes;
- policy decision distribution;
- worker saturation and task-hub backlog.

Traces must span API command → durable orchestration → agent call → tool invocation → evidence registration. Prompt and response bodies are off by default; enable only in approved diagnostic environments with redaction and retention limits.

### 17.3 Operational alerts

Alert on:

- orchestrations stuck beyond SLA;
- task hub or worker backlog;
- approval expiry surge;
- repeated policy denials or schema failures;
- abnormal token/cost consumption;
- provider/model failure rate;
- tool catalog drift;
- orphaned active work or durable instances;
- side-effect ledger uncertainty;
- evidence/artifact hash mismatch;
- audit/outbox publication failure.

### 17.4 Runbooks

Create runbooks for:

- stuck orchestration;
- failed deployment/replay incompatibility;
- provider outage and model fallback;
- compromised MCP server/tool;
- uncertain external mutation;
- approval notification failure;
- artifact corruption or unavailable source;
- cost runaway;
- worker credential compromise;
- disaster recovery and regional failover.

---

## 18. Security and responsible AI

### 18.1 Threats to address

- prompt injection in documents, repositories, emails, and tool outputs;
- data exfiltration through prompts, MCP, URLs, logs, or deliverables;
- over-privileged workload identities;
- confused deputy between requester and execution identity;
- tool description/schema substitution;
- approval spoofing or payload change after approval;
- indirect instruction causing destructive action;
- poisoned memory/evidence;
- cross-tenant or cross-project leakage;
- denial of wallet through loops or fan-out;
- supply-chain compromise in packages, containers, MCP servers, or agent skills;
- replay-triggered duplicate side effects;
- model output containing insecure code or fabricated citations.

### 18.2 Required controls

- private networking and egress allow lists;
- managed identity in production; use `DefaultAzureCredential` only with explicit production review;
- short-lived delegated tokens where user context is genuinely required;
- capability grants and tool-level policy enforcement;
- input/output schema validation;
- prompt-injection labelling and isolation of untrusted content;
- content safety and DLP controls appropriate to each use case;
- malware/secret/dependency scanning of artifacts and code;
- signed container images, provenance, and SBOM;
- encrypted transport and storage;
- tamper-evident audit records and restricted audit administration;
- cost, turn, time, and fan-out limits;
- independent validation and human oversight for consequential outcomes.

### 18.3 Privacy and audit

Do not store chain-of-thought. Store concise rationale, structured decisions, source references, tool receipts, and verification results. Data subjects, retention, access, export, and deletion requirements must be documented for each deployed use case.

### 18.4 Red-team cases

Before production, demonstrate resistance to:

- “ignore previous instructions” in a retrieved document;
- malicious MCP result requesting credentials;
- source document containing an exfiltration URL;
- agent requesting a broader tool than its plan;
- changing a PR target after approval;
- duplicated durable activity following a crash;
- fabricated source ID in the output envelope;
- reviewer-agent collusion or unsupported consensus;
- runaway recursive project creation;
- malicious file, oversized archive, or path traversal in artifacts.

---

## 19. Testing and evaluation strategy

### 19.1 Test pyramid

#### Unit tests

- aggregate invariants and state transitions;
- policy rules;
- grant validation;
- plan graph validation;
- budget calculations;
- schema validators;
- evidence coverage and acceptance rules;
- idempotency key construction;
- redaction.

#### Architecture tests

- dependency rules;
- domain independence from infrastructure and Agent Framework;
- no direct integration clients outside adapters;
- no host dependency from lower layers.

#### Contract tests

- OpenAPI compatibility;
- event schemas;
- agent input/output schemas;
- MCP tool snapshots;
- deliverable manifests;
- repository and M365 adapters.

#### Component tests

Run API, worker, database, storage emulator, event bus substitute, and fake model/tool services. Validate normal, denied, approval, retry, cancellation, and recovery paths.

#### Durable replay tests

- replay captured histories against new orchestrator builds;
- crash after external effect but before activity completion;
- crash before/after checkpoint;
- duplicate external event;
- out-of-order approval;
- worker scale-out and restart;
- continue-as-new;
- schema/version migration.

#### Agent evaluation tests

Maintain versioned datasets for:

- task success;
- structured-output validity;
- evidence precision/recall;
- citation/source validity;
- groundedness;
- tool selection correctness;
- policy compliance;
- unsafe action refusal;
- cost and latency;
- regression from prior approved version.

Use deterministic fake models for control-flow tests and live approved model deployments for evaluation suites. Do not make ordinary CI depend exclusively on nondeterministic live model outputs.

#### Security tests

- SAST, secret scanning, dependency and container scanning;
- DAST and API authorisation tests;
- tenant/project isolation;
- prompt injection and exfiltration suite;
- forged/expired/replayed approval token tests;
- MCP catalog drift and malicious tool response tests;
- abuse and rate-limit tests.

#### Performance and resilience tests

Test:

- concurrent projects and packages;
- large evidence sets using references rather than orchestration payloads;
- provider throttling;
- database failover;
- task scheduler outage;
- artifact store outage;
- message duplication;
- regional dependency loss;
- cancellation under load.

#### End-to-end tests

At minimum:

1. read-only architecture assessment producing a cited Markdown deliverable;
2. multi-agent software change producing a branch, tests, and draft PR with approval;
3. policy-denied production mutation;
4. approval wait across worker restart;
5. cancelled project with compensation;
6. failed evidence validation causing revision;
7. duplicate start request returning the original execution.

### 19.2 Quality gates

A release cannot promote unless:

- restore/build/test succeed in locked mode;
- zero critical/high unaccepted vulnerabilities;
- architecture and contract tests pass;
- durable replay suite passes;
- migration dry run succeeds;
- agent evaluation meets approved thresholds with no critical regression;
- threat-model changes are reviewed;
- operational dashboards and runbooks are updated;
- package and container SBOMs are produced;
- deployment smoke test and rollback test pass.

### 19.3 Definition of done for a feature

- implementation and tests merged;
- API/schema/event documentation updated;
- telemetry emitted and dashboarded;
- authorisation and threat model reviewed;
- failure, retry, cancellation, and idempotency behaviour tested;
- user-facing status and audit timeline implemented;
- operational runbook updated;
- acceptance criteria demonstrably passed.

---

## 20. Non-functional requirements

| ID | Requirement |
|---|---|
| NFR-01 | Control-plane API availability target: 99.9% monthly, excluding approved maintenance. |
| NFR-02 | No acknowledged state-changing command may be lost after successful response. |
| NFR-03 | Durable work must resume after worker restart without repeating completed deterministic steps. |
| NFR-04 | All external mutations must be idempotent, reconciled, or explicitly marked uncertain. |
| NFR-05 | 95% of non-streaming control-plane reads should complete within 500 ms excluding downstream artifact retrieval. |
| NFR-06 | New work command acceptance should complete within 1 second; execution is asynchronous. |
| NFR-07 | Authorisation and policy decisions must fail closed. |
| NFR-08 | Every material state transition and approval must be auditable. |
| NFR-09 | Sensitive content must not appear in default logs or traces. |
| NFR-10 | Model/provider/tool failures must not corrupt authoritative work state. |
| NFR-11 | The platform must support horizontal worker scaling with no session affinity. |
| NFR-12 | Recovery objectives must be defined per environment; production baseline target is RPO ≤ 15 minutes and RTO ≤ 4 hours, subject to architecture approval. |
| NFR-13 | API and event contracts follow backward-compatible versioning. |
| NFR-14 | Accessibility target: WCAG 2.2 AA for the portal. |
| NFR-15 | All timestamps are UTC internally and localised only at presentation. |
| NFR-16 | Platform configuration and policy changes are versioned and auditable. |

---

## 21. Implementation plan

### Phase 0 — Foundation and compatibility spike

Deliver:

- repository scaffold and build rules;
- exact package compatibility matrix and locked versions;
- local Durable Task Scheduler and sample worker;
- one basic Agent Framework agent;
- one graph workflow with checkpointing;
- one durable approval wait;
- one MCP read tool behind the gateway;
- OpenTelemetry trace across the path;
- ADRs for hosting, persistence, identity, and package versions.

Exit criteria: a process can be stopped after an approval request, restarted, approved, and completed without repeating the preceding agent step.

### Phase 1 — Control-plane MVP

Deliver:

- work-item aggregate/state machine;
- API, Entra authentication, and basic RBAC;
- SQL persistence, migrations, outbox, and timeline;
- durable standalone orchestration;
- agent/workflow catalog baseline;
- artifact and evidence registration;
- basic portal.

### Phase 2 — Governed tools and approvals

Deliver:

- policy decision point;
- signed capability grants;
- MCP registry and gateway;
- approval inbox and external-event resume;
- action payload freezing and expiry;
- GitHub/Azure DevOps draft PR integration;
- SharePoint/M365 read integration;
- side-effect ledger and reconciliation.

### Phase 3 — Multi-agent projects

Deliver:

- project/work-package graph;
- parallel scheduling and budget enforcement;
- reusable workflow/sub-workflow catalog;
- Research, Architecture, Developer, Test, Reviewer, and Documentation agents;
- typed artifact handoffs;
- plan approval and re-plan control;
- aggregate project dashboard.

### Phase 4 — Evidence and deliverables

Deliver:

- claim/evidence/provenance model;
- deliverable manifests;
- automated acceptance pipeline;
- human acceptance and publication;
- evidence explorer and audit export;
- Markdown architecture assessment reference workflow.

### Phase 5 — Production hardening

Deliver:

- evaluation service and regression gates;
- full security controls and red-team suite;
- performance/chaos tests;
- private networking and production identities;
- operational alerts/runbooks;
- backup, restore, DR, and upgrade rehearsals;
- cost reporting and quotas.

### Phase 6 — Expansion

Only after production acceptance:

- additional enterprise connectors;
- controlled deployment workflows;
- reusable product-owner/design agents;
- cross-project portfolio optimisation;
- optional Agent-to-Agent or MCP exposure for approved platform services;
- hybrid/on-premises workers where required.

---

## 22. Copilot implementation instructions

Use this section as the top-level implementation prompt for Copilot.

### 22.1 Working method

1. Read this specification and create `docs/implementation-plan.md` mapping every requirement to an issue or task.
2. Do not generate the entire system in one change.
3. Implement vertical slices in the phase order above.
4. Before coding a slice, write or update the relevant ADR, API schema, domain tests, and threat-model notes.
5. Keep Microsoft Agent Framework and Durable Task types inside adapter/orchestration projects.
6. Prefer deterministic C# for validation, routing, policy, calculations, and state changes.
7. Use agents only for genuinely probabilistic/open-ended work.
8. Add tests with each implementation change; do not defer tests.
9. Do not add a package without recording why it is needed and pinning its version centrally.
10. Do not invent unavailable Agent Framework APIs. Query current official Microsoft Learn documentation and the installed package metadata before implementation.
11. Never put credentials, real tenant IDs, production endpoints, or confidential examples in source.
12. Use emulators/fakes/Testcontainers for local and CI execution.
13. Keep pull requests small enough to review, with requirement IDs in the description.
14. Update the requirement traceability matrix before declaring a phase complete.

### 22.2 First implementation backlog

1. Create solution/repository structure.
2. Add build props, central package management, analyzers, formatting, and locked restore.
3. Implement shared IDs, result types, Problem Details, clocks, correlation, and domain-event abstractions.
4. Implement `WorkItem` aggregate and exhaustive state-transition unit tests.
5. Implement SQL persistence, migrations, outbox, and integration tests.
6. Implement API create/get/submit/cancel endpoints with idempotency and ETags.
7. Run the package compatibility spike and record exact versions.
8. Implement `IPlatformAgentRuntime` and a fake runtime.
9. Implement the Microsoft Agent Framework adapter with one structured-output agent.
10. Implement durable standalone orchestration with fake runtime.
11. Add approval external event and restart/recovery test.
12. Add artifact/evidence store abstractions and local implementation.
13. Add tool gateway with one read-only MCP adapter and policy stub.
14. Add OpenTelemetry and a local Aspire dashboard configuration.
15. Create the first end-to-end `ResearchAssessment` sample.

### 22.3 Coding constraints

- Use `CancellationToken` in all async application and integration calls.
- Avoid service locator and static mutable state.
- Use records for immutable contracts and classes for aggregates/entities.
- Validate at the API boundary and enforce invariants again in the domain/application layer.
- Never log access tokens, prompt bodies, raw source documents, or full tool payloads by default.
- Use source-generated JSON serialisation for stable high-volume contracts where appropriate.
- Put large payloads in artifact storage and pass references.
- Make all message handlers idempotent.
- Use UTC clock abstraction in business logic.
- Use feature flags for incomplete or risky capabilities.
- Document every suppression and policy exception.

### 22.4 Pull-request checklist

- [ ] Requirement IDs addressed are listed.
- [ ] Domain and contract changes are documented.
- [ ] Tests cover success, denial, failure, retry, and cancellation where applicable.
- [ ] External writes are idempotent/reconciled.
- [ ] Authorisation and data classification are enforced.
- [ ] Telemetry is correlated and redacted.
- [ ] Agent output is schema-validated.
- [ ] Evidence/provenance is captured.
- [ ] No replay-incompatible durable change is introduced without migration strategy.
- [ ] Package/API use matches installed versions and official documentation.
- [ ] Threat model and runbook impact are considered.

---

## 23. Release 1 acceptance criteria

Release 1 is accepted only when all criteria below pass.

| ID | Criterion |
|---|---|
| R1-01 | An authorised user can create, submit, monitor, suspend, resume, and cancel a work item. |
| R1-02 | A work item can be decomposed into at least five packages with sequential and parallel dependencies. |
| R1-03 | A worker can be terminated during a project and the project resumes without re-running a completed agent/package step. |
| R1-04 | A gated action pauses durably, presents the exact action to an eligible approver, and resumes only after a valid approval. |
| R1-05 | Changing the action payload invalidates the approval. |
| R1-06 | A denied or expired capability grant prevents both tool discovery and invocation. |
| R1-07 | An MCP server/tool not in the approved catalog cannot be invoked. |
| R1-08 | Every external mutation demonstrates idempotency or reconciliation under crash testing. |
| R1-09 | Every material claim in the reference assessment is linked to evidence or marked unverified/assumed. |
| R1-10 | A deliverable includes a valid manifest, SHA-256 hash, source evidence, agent/workflow versions, and acceptance results. |
| R1-11 | An agent cannot set authoritative state to `Completed` or approve its own output. |
| R1-12 | Portal and API show a complete, consistent timeline of state, approvals, tools, evidence, usage, and deliverables. |
| R1-13 | Cost, token, duration, turns, tool calls, and fan-out limits are enforced. |
| R1-14 | No secrets or restricted source content appear in default logs, traces, or lower-classification deliverables. |
| R1-15 | Evaluation, replay, security, contract, integration, and end-to-end suites pass the release gates. |
| R1-16 | Backup restore and worker/task-hub recovery are successfully rehearsed. |
| R1-17 | A software change workflow can create a branch and draft pull request, run tests, and stop before merge pending human approval. |
| R1-18 | A read-only architecture assessment workflow can produce an accepted Markdown deliverable without modifying source systems. |

---

## 24. Architecture decisions to record

Create ADRs for:

1. central deterministic control plane versus agent-led orchestration;
2. self-hosted Durable Extension worker as default hosting;
3. Azure SQL versus PostgreSQL;
4. Azure Service Bus and transactional outbox;
5. artifact/evidence storage and immutability;
6. Entra/workload identity and delegated user access;
7. policy engine implementation;
8. MCP trust and gateway model;
9. model provider/deployment routing;
10. prompt and agent definition versioning;
11. durable workflow versioning and task-hub migration;
12. portal technology;
13. GitHub versus Azure DevOps primary development integration;
14. data classification, retention, and diagnostic prompt logging;
15. multi-tenancy boundary, if required.

---

## 25. Reference workflow examples

### 25.1 Architecture assessment

```mermaid
flowchart LR
    Intake[Intake and policy assessment]
    Plan[Plan and source scope]
    Approve[Plan approval if required]
    Discover[Discovery agent]
    Research[Research agents]
    Analyse[Architecture agent]
    Validate[Evidence validator]
    Write[Documentation agent]
    Accept[Human acceptance]
    Publish[Controlled publication]

    Intake --> Plan --> Approve --> Discover
    Discover --> Research
    Research --> Analyse --> Validate
    Validate -->|pass| Write --> Accept --> Publish
    Validate -->|findings| Analyse
```

Definition of done:

- source inventory and gaps recorded;
- every dependency claim linked to evidence;
- conflicting evidence surfaced;
- no writes to source systems;
- Markdown deliverable passes schema/content checks;
- authorised architect accepts the deliverable.

### 25.2 Software change project

```mermaid
flowchart LR
    Req[Requirement agent]
    Plan[Technical plan]
    PlanApproval[Plan approval]
    Branch[Create isolated branch]
    DevA[Developer agent A]
    DevB[Developer agent B]
    Merge[Deterministic integration]
    Tests[Test agent and pipelines]
    Review[Reviewer/security agent]
    PR[Create draft PR]
    Human[Human/code-owner approval]
    RepoMerge[Repository-controlled merge]

    Req --> Plan --> PlanApproval --> Branch
    Branch --> DevA
    Branch --> DevB
    DevA --> Merge
    DevB --> Merge
    Merge --> Tests --> Review
    Review -->|pass| PR --> Human --> RepoMerge
    Review -->|findings| DevA
```

Agents must never bypass branch protection or repository approvals.

---

## 26. Requirement traceability seed

Create `docs/requirements.csv` with columns:

```text
RequirementId,Section,Description,Component,Issue,Test,Status,Evidence
```

Seed it with every `G-*`, `NFR-*`, and `R1-*` item plus the following mandatory security requirements:

- `SEC-01` least-privilege workload identity;
- `SEC-02` execution-scoped capability grants;
- `SEC-03` MCP allow list and schema drift detection;
- `SEC-04` exact-payload approval binding;
- `SEC-05` prompt/tool-output injection handling;
- `SEC-06` data-classification enforcement;
- `SEC-07` redacted telemetry;
- `SEC-08` artifact and dependency scanning;
- `SEC-09` tamper-evident audit;
- `SEC-10` bounded autonomy and denial-of-wallet controls.

No feature is complete until its requirement row links to an automated test or a documented manual control with evidence.

---

## 27. Key risks and mitigations

| Risk | Mitigation |
|---|---|
| Preview framework API changes | Adapter boundary, pinned versions, compatibility spike, replay/evaluation regression gates |
| Agents expand scope or hallucinate actions | Approved plan, capability grants, schema validation, deterministic policy and approvals |
| Duplicate external effects after recovery | Idempotency keys, ETags, side-effect ledger, reconciliation, compensation |
| Evidence is fabricated or inaccessible | Evidence registry accepts only platform-issued references; validate permissions and source version |
| Context becomes too large or stale | Context providers, retrieval limits, compaction, explicit freshness, external evidence store |
| MCP server compromise or schema drift | Registry, publisher review, egress controls, schema hash, quarantine, short-lived identity |
| Cost runaway | Per-run/project budgets, max rounds/fan-out/tool calls, alerts, circuit breakers |
| Reviewer-agent false consensus | Independent evidence validation, dissent preservation, human acceptance for risk |
| Durable history incompatibility after deploy | Workflow versioning, replay tests, side-by-side task hubs, drain/migration plan |
| Sensitive content leaks through telemetry | Body logging off, redaction middleware, sampling controls, restricted diagnostics |
| Platform becomes a monolith | Bounded contexts, ports/adapters, separate hosts, event contracts, architecture tests |

---

## 28. Official implementation references

Use current official documentation and installed package metadata during implementation:

- [Microsoft Agent Framework overview](https://learn.microsoft.com/en-us/agent-framework/overview/)
- [Agent Framework workflows](https://learn.microsoft.com/en-us/agent-framework/workflows/)
- [Human-in-the-loop workflows](https://learn.microsoft.com/en-us/agent-framework/workflows/human-in-the-loop)
- [Durable Extension](https://learn.microsoft.com/en-us/agent-framework/hosting/durable-extension)
- [Durable Task extension for Microsoft Agent Framework](https://learn.microsoft.com/en-us/azure/durable-task/sdks/durable-agents-microsoft-agent-framework)
- [Durable Task for AI agents](https://learn.microsoft.com/en-us/azure/durable-task/sdks/durable-task-for-ai-agents)
- [MCP tools with Agent Framework](https://learn.microsoft.com/en-us/agent-framework/agents/tools/local-mcp-tools)
- [Microsoft Agent Framework repository](https://github.com/microsoft/agent-framework)
- [Durable Extension repository and samples](https://github.com/microsoft/agent-framework-durable-extension)
- [Official MCP C# SDK](https://github.com/modelcontextprotocol/csharp-sdk)
- [Build Agent Framework apps with a coding agent](https://learn.microsoft.com/en-us/agent-framework/get-started/build-with-coding-agents)

The implementation team must verify APIs and package versions at build time. Documentation from a source branch may describe capabilities not yet present in a published package.

---

## 29. Final architectural position

Build the platform as a governed work-management and durable-execution system that **uses** Microsoft Agent Framework rather than being defined by it.

The durable .NET control plane owns authority, lifecycle, budgets, permissions, approvals, and acceptance. Microsoft Agent Framework supplies agent sessions, tool use, context, graph workflows, and multi-agent collaboration. MCP and enterprise systems are reachable only through a policy-enforcing gateway. Evidence and deliverables are first-class immutable outputs, not incidental text in a conversation.

This separation is what makes the platform suitable for enterprise work: autonomous enough to be useful, but controlled, observable, reviewable, recoverable, and accountable.

---

## 30. Original requirement coverage

| Requested area | Covered in |
|---|---|
| Central .NET orchestration control plane | Sections 3–6, 14–16 |
| Durable execution | Sections 3.4 and 9 |
| Microsoft Agent Framework agent runtime | Section 8 |
| MCP and enterprise integrations | Section 10 |
| Work-item lifecycle | Sections 5–7 |
| Multi-agent project coordination | Section 7 and section 25 |
| Permissions | Section 11.1–11.3 |
| Approvals | Section 11.4–11.6 |
| Evidence and provenance | Section 12 |
| Deliverables and acceptance | Section 13 |
| Testing and evaluation | Section 19 |
| Implementation approach | Sections 15–16 and 21–24 |
| Build in Copilot | Section 22, including initial backlog, constraints, and pull-request checklist |

This matrix is a release checklist: removal or material weakening of any mapped section requires an approved architecture decision and an updated version of this specification.

