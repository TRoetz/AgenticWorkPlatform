using System.Collections.Concurrent;
using System.Text.Json;
using AgentPlatform.AgentRuntime.Abstractions;
using AgentPlatform.Evidence.Domain;
using AgentPlatform.Governance.Domain;
using AgentPlatform.SharedKernel;
using AgentPlatform.ToolGateway;
using AgentPlatform.WorkManagement.Domain;

namespace AgentPlatform.Orchestration.Durable;

/// <summary>Persistent record of completed steps and external events; survives process restarts when file/DB backed.</summary>
public interface IDurableJournal
{
    bool TryGet(string instanceId, string stepKey, out string? json);

    void Put(string instanceId, string stepKey, string json);
}

public sealed class InMemoryDurableJournal : IDurableJournal
{
    private readonly ConcurrentDictionary<(string, string), string> _store = new();

    public bool TryGet(string instanceId, string stepKey, out string? json)
    {
        var found = _store.TryGetValue((instanceId, stepKey), out var v);
        json = v;
        return found;
    }

    public void Put(string instanceId, string stepKey, string json) => _store[(instanceId, stepKey)] = json;
}

/// <summary>Thrown to suspend an instance (e.g. awaiting approval) without holding compute.</summary>
public sealed class InstanceSuspendedException : Exception
{
    public InstanceSuspendedException(string waitingFor)
        : base($"Suspended waiting for {waitingFor}") => WaitingFor = waitingFor;

    public string WaitingFor { get; }
}

/// <summary>Replay-safe step executor: a completed step is never executed twice (spec 9.1-9.3).</summary>
public sealed class DurableContext
{
    private readonly IDurableJournal _journal;

    public DurableContext(string instanceId, IDurableJournal journal)
    {
        InstanceId = instanceId;
        _journal = journal;
    }

    public string InstanceId { get; }

    public async Task<T> StepAsync<T>(string name, Func<Task<T>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (_journal.TryGet(InstanceId, name, out var json))
        {
            return JsonSerializer.Deserialize<T>(json!)!;
        }

        var result = await action().ConfigureAwait(false);
        _journal.Put(InstanceId, name, JsonSerializer.Serialize(result));
        return result;
    }

    public void RaiseEvent(string name, string payload) => _journal.Put(InstanceId, "event:" + name, payload);

    public string WaitForEvent(string name) =>
        _journal.TryGet(InstanceId, "event:" + name, out var p) ? p! : throw new InstanceSuspendedException(name);
}

public enum RunOutcome { Completed, Suspended, Failed }

public sealed record RunSummary(RunOutcome Outcome, string? WaitingFor, string Detail, DeliverableManifest? Manifest);

public sealed record OrchestrationInput(
    WorkItem Item,
    WorkPlan Plan,
    CapabilityGrant Grant,
    BudgetEnvelope Budget,
    IReadOnlyList<string> ApproverIds,
    IReadOnlyList<string> RequiredDeliverables,
    /// <summary>Optional per-agent system prompts keyed by agent profile name (resolved from project configuration by the host).</summary>
    IReadOnlyDictionary<string, string>? AgentInstructions = null,
    /// <summary>Optional per-persona budgets keyed by agent profile name; profiles without an entry share <see cref="Budget"/>.</summary>
    IReadOnlyDictionary<string, BudgetEnvelope>? PackageBudgets = null);

/// <summary>
/// Standalone work-item orchestration: deterministic shell around agent runs, gated actions, and acceptance.
/// Agent calls and external writes only occur inside journaled steps.
/// </summary>
public sealed class WorkItemOrchestrator
{
    private readonly IPlatformAgentRuntime _runtime;
    private readonly ToolGateway.ToolGateway _gateway;
    private readonly IArtifactStore _store;
    private readonly IClock _clock;
    private readonly IDurableJournal _journal;
    private readonly IApprovalStore _approvals;
    private readonly IAutopilotPolicy? _autopilot;
    private readonly IEvidenceSink? _evidenceSink;

    public WorkItemOrchestrator(
        IPlatformAgentRuntime runtime, ToolGateway.ToolGateway gateway, IArtifactStore store, IClock clock, IDurableJournal journal,
        IApprovalStore approvals, IAutopilotPolicy? autopilot = null, IEvidenceSink? evidenceSink = null)
    {
        _runtime = runtime;
        _gateway = gateway;
        _store = store;
        _clock = clock;
        _journal = journal;
        _approvals = approvals;
        _autopilot = autopilot;
        _evidenceSink = evidenceSink;
    }

    public ApprovalRequest? GetApproval(string instanceId) => _approvals.Find(instanceId);

    public void Resolve(string instanceId, string approverId, bool approve, string? comment)
    {
        var result = ResolveCore(instanceId, approverId, approve, comment, null);
        if (!result.IsSuccess)
        {
            throw new InvalidOperationException(result.Error!.Message);
        }
    }

    public Result<ApprovalStatus> Resolve(
        string instanceId, string approverId, bool approve, string? comment, long expectedVersion) =>
        ResolveCore(instanceId, approverId, approve, comment, expectedVersion);

    private Result<ApprovalStatus> ResolveCore(
        string instanceId, string approverId, bool approve, string? comment, long? expectedVersion)
    {
        var approval = _approvals.Find(instanceId);
        if (approval is null)
        {
            return Result.Failure<ApprovalStatus>("NotFound", "No pending approval.");
        }

        var result = approval.Resolve(approverId, approve ? ApprovalStatus.Approved : ApprovalStatus.Rejected, comment,
            expectedVersion ?? approval.RowVersion, _clock.UtcNow, DefaultPolicyDecisionPoint.Version);
        if (!result.IsSuccess)
        {
            return result;
        }
        _approvals.Save(instanceId, approval);

        new DurableContext(instanceId, _journal).RaiseEvent(ApprovalEventName(approval), approve ? "approved" : "rejected");
        return result;
    }

    public async Task<RunSummary> RunAsync(OrchestrationInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var instanceId = input.Item.Id.ToString();
        var ctx = new DurableContext(instanceId, _journal);
        var outputs = new List<AgentRunResult>();
        var evidence = new List<EvidenceRecord>();
        var claims = new List<Claim>();
        var items = new List<DeliverableItem>();

        try
        {
            while (!input.Plan.IsComplete)
            {
                var batch = input.Plan.Dispatch();
                if (batch.Count == 0)
                {
                    return new RunSummary(RunOutcome.Failed, null, "No dispatchable packages (blocked by failure).", null);
                }

                // Deterministic order; steps are journaled so replay skips completed agent runs.
                foreach (var pkg in batch)
                {
                    if (pkg.RequiresApproval)
                    {
                        // Consequential package: suspend on an approval gate before the agent executes, unless autopilot grants it.
                        var decision = await ctx.StepAsync($"gate:{pkg.Id}", async () =>
                        {
                            var approval = _approvals.Find(ctx.InstanceId);
                            if (approval is null || approval.Status == ApprovalStatus.Consumed)
                            {
                                approval = new ApprovalRequest(Ulid.New(_clock.UtcNow), ApprovalType.ConsequentialAction, input.Item.RequesterId,
                                    "run_package", $"package:{pkg.Id}", "{}", EligibleApprovers(input), _clock.UtcNow.AddDays(7),
                                    $"Package {pkg.Id} performs consequential work and requires approval before the agent executes.");
                                _approvals.Save(ctx.InstanceId, approval);
                            }

                            TryAutoApprove(ctx, approval);
                            return ctx.WaitForEvent(ApprovalEventName(approval));
                        }).ConfigureAwait(false);

                        if (decision != "approved")
                        {
                            input.Plan.Report(pkg.Id, WorkPackageState.Failed);
                            return new RunSummary(RunOutcome.Failed, null, $"{pkg.Id}: {ApprovalRejectedReason}", null);
                        }
                    }
                    var result = await ctx.StepAsync($"agent:{pkg.Id}", () => _runtime.RunAsync(
                        new AgentRunRequest(input.Item.Id, pkg.Id, new AgentDefinitionRef(pkg.AgentProfile, "1"), pkg.Objective, [],
                            input.Grant, input.PackageBudgets?.GetValueOrDefault(pkg.AgentProfile) ?? input.Budget, new CorrelationContext(input.Item.CorrelationId, null),
                            input.AgentInstructions?.GetValueOrDefault(pkg.AgentProfile)), cancellationToken))
                        .ConfigureAwait(false);

                    if (result.Status == AgentRunStatus.ProposedAction)
                    {
                        result = await HandleProposedActionAsync(ctx, input, pkg, result, cancellationToken).ConfigureAwait(false);
                    }

                    if (result.Status != AgentRunStatus.Succeeded)
                    {
                        input.Plan.Report(pkg.Id, WorkPackageState.Failed);
                        return new RunSummary(RunOutcome.Failed, null, $"{pkg.Id}: {result.Failure?.ToString() ?? result.Status.ToString()}", null);
                    }

                    input.Plan.Report(pkg.Id, WorkPackageState.Succeeded);
                    outputs.Add(result);
                    // Package-local claim and evidence ids are namespaced so the merged manifest stays globally unique.
                    claims.AddRange(result.Claims.Select(c => c with
                    {
                        ClaimId = $"{pkg.Id}:{c.ClaimId}",
                        EvidenceIds = [.. c.EvidenceIds.Select(e => $"{pkg.Id}:{e}")]
                    }));
                    evidence.AddRange(result.Evidence.Select(e => e with { EvidenceId = $"{pkg.Id}:{e.EvidenceId}" }));
                    var art = await _store.PutAsync($"{pkg.Id}.json", System.Text.Encoding.UTF8.GetBytes(result.StructuredOutput!), cancellationToken)
                        .ConfigureAwait(false);
                    items.Add(new DeliverableItem($"{pkg.Id}.json", "application/json", art));
                }
            }
        }
        catch (InstanceSuspendedException ex)
        {
            return new RunSummary(RunOutcome.Suspended, ex.WaitingFor, "Awaiting external event.", null);
        }

        var manifest = new DeliverableManifest(instanceId, 1, items, claims, evidence);
        foreach (var record in manifest.Evidence)
        {
            _evidenceSink?.Capture(input.Item.TenantId, record);
        }
        var acceptance = await AcceptancePipeline.Default(input.RequiredDeliverables).RunAsync(manifest, _store, cancellationToken).ConfigureAwait(false);
        return acceptance.Passed
            ? new RunSummary(RunOutcome.Completed, null, "Validated.", manifest)
            : new RunSummary(RunOutcome.Failed, null, string.Join("; ", acceptance.Checks.Where(c => !c.Passed).Select(c => $"{c.Check}: {c.Detail}")), manifest);
    }

    private async Task<AgentRunResult> HandleProposedActionAsync(
        DurableContext ctx, OrchestrationInput input, WorkPackage pkg, AgentRunResult proposal, CancellationToken cancellationToken)
    {
        string? lastOutput = null;
        foreach (var (action, index) in proposal.ProposedActions.Select((a, i) => (Action: a, Index: i)))
        {
            // Approval wait and tool call live inside the journaled step so replay never re-suspends a
            // completed action and never waits on a stale approval: each action gets its own pending
            // approval and its own journal event, keyed by approval id.
            var outcome = await ctx.StepAsync($"tool:{pkg.Id}:{index}", async () =>
            {
                var approval = _approvals.Find(ctx.InstanceId);
                if (approval is null || approval.Status == ApprovalStatus.Consumed)
                {
                    // A consumed approval belongs to a previous action of this proposal; each action
                    // gets its own pending approval. An approved/rejected one carries this action's
                    // decision and its journal event, so it is reused as-is on replay.
                    approval = new ApprovalRequest(Ulid.New(_clock.UtcNow), ApprovalType.ConsequentialAction, input.Item.RequesterId,
                        action.ActionType, action.Resource, action.NormalizedArguments, EligibleApprovers(input), _clock.UtcNow.AddDays(7), action.Rationale);
                    _approvals.Save(ctx.InstanceId, approval);
                }

                TryAutoApprove(ctx, approval);

                if (ctx.WaitForEvent(ApprovalEventName(approval)) != "approved")
                {
                    return new ToolStepResult(ToolOutcome.Denied, ApprovalRejectedReason, null);
                }

                var call = new ToolCall(action.ActionType, action.Resource, Classification.Internal, action.NormalizedArguments,
                    pkg.AgentProfile, input.Grant, approval, approval.Token);
                var r = await _gateway.InvokeAsync(call, cancellationToken).ConfigureAwait(false);
                return new ToolStepResult(r.Outcome, r.Reason, r.Output);
            }).ConfigureAwait(false);

            if (outcome.Reason == ApprovalRejectedReason)
            {
                return proposal with { Status = AgentRunStatus.Failed, Failure = FailureClass.ApprovalRejected };
            }

            if (outcome.Outcome != ToolOutcome.Completed)
            {
                return proposal with
                {
                    Status = AgentRunStatus.Failed,
                    Failure = outcome.Outcome == ToolOutcome.NeedsReconciliation
                        ? FailureClass.NonIdempotentUncertainOutcome
                        : FailureClass.PolicyDenied
                };
            }

            lastOutput = outcome.Output;
        }

        return proposal with { Status = AgentRunStatus.Succeeded, StructuredOutput = lastOutput ?? "{}" };
    }

    private const string ApprovalRejectedReason = "ApprovalRejected";

    /// <summary>Reserved approver identity used by the autopilot grant; resolve endpoints reject it from human callers.</summary>
    public const string AutopilotApproverId = WorkItem.AutopilotApproverId;

    public const string AutopilotAutoComment = "Auto-approved by the autopilot grant.";

    /// <summary>The reserved autopilot identity is always an eligible approver; whether it may decide is governed by the policy flag.</summary>
    private static IReadOnlyList<string> EligibleApprovers(OrchestrationInput input) =>
        [.. input.ApproverIds, AutopilotApproverId];

    /// <summary>Resolves a pending approval under the reserved autopilot identity when the grant is on, and journals the decision event.</summary>
    private void TryAutoApprove(DurableContext ctx, ApprovalRequest approval)
    {
        if (_autopilot?.Enabled != true || approval.Status != ApprovalStatus.Pending)
        {
            return;
        }

        var resolved = approval.Resolve(AutopilotApproverId, ApprovalStatus.Approved, AutopilotAutoComment,
            approval.RowVersion, _clock.UtcNow, DefaultPolicyDecisionPoint.Version);
        if (resolved.IsSuccess)
        {
            _approvals.Save(ctx.InstanceId, approval);
            ctx.RaiseEvent(ApprovalEventName(approval), "approved");
        }
    }

    private static string ApprovalEventName(ApprovalRequest approval) => $"approval:{approval.Id}";

    private sealed record ToolStepResult(ToolOutcome Outcome, string Reason, string? Output);
}
