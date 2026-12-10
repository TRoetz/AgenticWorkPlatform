---
name: awp-platform
description: Build, test, run, and extend the AgenticWorkPlatform .NET 10 control plane - work-item lifecycle, guarded agent runtime, tool gateway, approvals, evidence, and durable orchestration - including the Control Plane API, the MAF runtime adapter, and the AgentTeamDemo end-to-end demo. Use when working in the AgenticWorkPlatform repository, wiring an agent runtime to a live LLM endpoint, or integrating its framework into another system.
---

# AgenticWorkPlatform control plane

.NET 10 solution (`AgenticWorkPlatform.slnx`) for governed agent work: work-item state machine, runtime abstraction with budget/envelope guards, policy-controlled tool gateway, approvals, evidence records, and replay-safe orchestration, exposed by a Minimal API control plane.

## Repository map

- Git root is the PARENT of the project dir (repo root contains `AgenticWorkPlatform/`); paths in git output are prefixed accordingly.
- `src/BuildingBlocks` shared kernel (Result, Clock) · `src/WorkManagement` domain/application/infrastructure (WorkItem, state machine, WorkPlan) · `src/Governance` policy · `src/Evidence` evidence domain · `src/AgentRuntime` abstractions + MAF adapter · `src/Orchestration` durable orchestrator · `src/Integrations` ToolGateway + MCP client adapter · `src/Hosts/AgentPlatform.ControlPlane.Api` the API host.
- `Demo/AgentTeamDemo` end-to-end demo; `tests/UnitTests`, `tests/IntegrationTests`, `tests/ArchitectureTests`, `tests/PerformanceTests`; `docs/`, `adr/`, `specification.md`.

## Build and test

```bash
dotnet restore AgenticWorkPlatform.slnx
dotnet build AgenticWorkPlatform.slnx -c Release
dotnet test AgenticWorkPlatform.slnx -c Release
dotnet run -c Release --project tests/PerformanceTests -- 10000   # optional throughput harness
```

SDK is pinned by `global.json` (10.0.100, rollForward latestFeature). `bin/`/`obj/` and `Demo/GeneratedTaskBoard/` are gitignored and untracked - never commit build output.

## Control Plane API (`/api/v1`)

Work items: `POST /work-items` (tenant, title, objective, expectedOutcome, acceptanceCriteria, risk, classification), `GET /work-items[?tenantId=]`, `GET /work-items/{id}` (ETag = rowVersion), `GET .../timeline`, `POST .../submit`, `POST .../cancel`, `POST .../resubmit` (NeedsRevision -> Assessing), `POST .../accept`.

Orchestration: `POST /work-items/{id}/orchestrate` (runs the orchestration library synchronously), `GET .../orchestration`, `GET .../orchestration/deliverables/{name}`, `GET .../orchestration/approval`, `POST .../orchestration/approval/resolve`.

Platform: `GET|POST /approvals`, `POST /approvals/{id}/resolve`, `GET|POST /agents`, `POST /agents/{id}/status`, `GET /projects/{projectId}/dashboard`, `GET|POST /evidence`.

Host defaults (Program.cs): in-memory journal/approvals/artifacts/work items; `Persistence:Provider` = InMemory|Sqlite|SqlServer; dev-only `FakeAgentRuntime` behind `Orchestration:EnableFakeRuntime` in Development; `Auth:Entra:Enabled=false` resolves actors from dev headers (ADR-0004). Runs receive NO tool permissions by default; grant them per deployment via `Orchestration:GrantedToolScopes` (array of `{toolName, resourcePrefix}` - empty prefix matches all resources) plus `Orchestration:EligibleApprovers` for action approvals. Cancellation outside `Running` completes compensation immediately; a cancel landing mid-run is closed out when the run returns.

## Runtime contract

`IPlatformAgentRuntime.RunAsync(AgentRunRequest) -> AgentRunResult` with `Status` (Succeeded|NeedsInput|ProposedAction|Failed), `Summary`, `StructuredOutput`, `Claims`, `Evidence`, `ProposedActions`, `Usage`, `Failure`, `Warnings`. `GuardedAgentRuntime` wraps any runtime: enforces `BudgetEnvelope`, validates the envelope via `AgentResultValidator`, and allows ONE bounded repair attempt before failing the run. `FakeAgentRuntime` is scriptable for tests. `AgentRunRequest` carries ExecutionId, WorkPackageId, AgentDefinitionRef, Objective, Inputs, CapabilityGrant, Budget, CorrelationContext.

MAF adapter (`src/AgentRuntime/AgentPlatform.AgentRuntime.Maf/MafAgentRuntime.cs`) talks OpenAI-compatible chat completions. Demo config (`Demo/AgentTeamDemo/appsettings.json`): `runtimeMode: Maf`, `ai.provider: OpenAICompatible`, `ai.model` (exact server-side id, case-sensitive), `ai.endpoint` (e.g. `http://192.168.10.175:8081/v1`), `ai.apiKeyEnvironmentVariable: OPENAI_API_KEY`, `ai.timeoutSeconds` (default 600 - loaded local inference servers are slow; raise before blaming the code), and per-role `ai.agentInstructions` (planner/developer/qa) that PIN the generated project's API contract.

## Tool gateway

`ToolRegistry` holds `ToolRegistration(Name, ToolClass, ServerId, Review, Idempotent)`; tools start unreviewed. `IToolAdapter` is the seam (stdio MCP client adapter in `AgentPlatform.Integrations.Mcp`). `SideEffectLedger` records idempotency keys with `EffectStatus` incl. `UncertainOutcome` so retries never double-apply side effects. `ToolGateway.Execute` returns `ToolOutcome` Completed|Denied|ApprovalRequired|Failed|NeedsReconciliation plus an `EvidenceRecord` receipt.

## Orchestration and evidence

`WorkItemOrchestrator` runs a `WorkPlan` of `WorkPackage`s (id, objective, agentProfile, dependsOn) with bounded parallelism, journals every step through `IDurableJournal` for replay safety, stores artifacts in `IArtifactStore`, and gates risky proposed actions behind approvals. Evidence records carry content hashes that are recomputed on validation - treat hash mismatch as tamper, not noise.

## Demo (end-to-end proof)

`dotnet run --project Demo/AgentTeamDemo` with a live OpenAI-compatible endpoint and `OPENAI_API_KEY` set: planner/developer/QA agents generate a TaskBoard console app into the isolated sandbox `Demo/GeneratedTaskBoard` (owned-marker file; the demo wipes and regenerates it each run), builds it, runs generated checks, then acceptance-verifies with a bounded two-round repair loop that feeds build/check failures back to the responsible agent. Generated sandbox output is gitignored.

## Pitfalls

- MAF endpoint must be OpenAI-compatible `/v1` base; the SDK appends the chat-completions path. Wrong base yields 404s that look like model errors.
- Structured output must parse into the demo's `files[]` contract; the instructions in appsettings exist precisely because models drift from it.
- Do not hand-edit `Demo/GeneratedTaskBoard` expecting persistence - it is regenerated.
- Slow runs: raise `ai.timeoutSeconds` first; check the ledger/orchestration GET endpoints before suspecting the orchestrator.
- Integration tests use `WebApplicationFactory` against `Program`; dev auth headers are test-only.

## Extension seams

Implement `IPlatformAgentRuntime` for a new runtime; `IToolAdapter` (+MCP server config) for new tools; `IDurableTaskSchedulerAdapter` for a deployed Azure Durable Task hub; add a `Persistence:Provider` branch for new stores. Keep envelope, budget, and approval invariants intact - `GuardedAgentRuntime` and the gateway enforce them regardless of runtime.