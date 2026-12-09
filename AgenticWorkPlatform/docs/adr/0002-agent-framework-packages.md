# ADR-0002: Agent Framework package compatibility

Status: Accepted (spike result; Durable Task adapter pending)

Verified against NuGet on 2026-12-09:

| Package | Version | Notes |
|---|---|---|
| Microsoft.Agents.AI | 1.29.0 | Stable. Resolves Microsoft.Extensions.AI 11.0.1 on net10.0. `ChatClientAgent` + `RunAsync` used by `MafAgentRuntime`. |
| Microsoft.Extensions.AI.Abstractions | 11.0.1 | `IChatClient` is the model seam; tests use a canned client. |
| Microsoft.Agents.AI.DurableTask | 1.16.1 | Available but **not yet adopted**: it requires Durable Task Scheduler (emulator/Azure) for the restart exit-criterion test. |

Decisions:
- MAF types are confined to `AgentPlatform.AgentRuntime.Maf` (architecture test enforces that orchestration and domain assemblies do not reference `Microsoft.Agents*`).
- Until the Durable Task Scheduler spike runs, `AgentPlatform.Orchestration.Durable` provides a journal-based, replay-safe step executor behind `IDurableJournal`; completed steps are never re-executed and external events resume suspended instances. The Phase 0 exit criterion (stop after approval request, restart, approve, complete without repeating the agent step) is proven against this journal in `OrchestrationTests`.
- Remaining spike work: implement `IDurableJournal`/orchestrator on Durable Task Scheduler and repeat the restart test against the emulator.
