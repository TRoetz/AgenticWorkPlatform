using AgentPlatform.Evidence.Domain;
using AgentPlatform.Governance.Domain;
using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Domain;

namespace AgentPlatform.AgentRuntime.Abstractions;

public enum AgentRunStatus { Succeeded, NeedsInput, ProposedAction, Failed }

public sealed record AgentDefinitionRef(string Name, string Version);

public sealed record ProposedAction(string ActionType, ToolClass Class, string Resource, string NormalizedArguments, string Rationale);

public sealed record AgentUsage(string Model, long InputTokens, long OutputTokens, int ToolCalls, decimal EstimatedCost, string Currency);

public sealed record CorrelationContext(string CorrelationId, string? TraceParent);

public sealed record AgentRunRequest(
    Ulid ExecutionId,
    string WorkPackageId,
    AgentDefinitionRef Agent,
    string Objective,
    IReadOnlyList<ArtifactRef> Inputs,
    CapabilityGrant CapabilityGrant,
    BudgetEnvelope Budget,
    CorrelationContext Correlation,
    /// <summary>Optional per-run system prompt from project configuration; runtimes fall back to their own instructions when null.</summary>
    string? SystemPrompt = null);

/// <summary>Spec 8.3 result envelope.</summary>
public sealed record AgentRunResult(
    AgentRunStatus Status,
    string Summary,
    string? StructuredOutput,
    IReadOnlyList<Claim> Claims,
    IReadOnlyList<EvidenceRecord> Evidence,
    IReadOnlyList<ProposedAction> ProposedActions,
    AgentUsage Usage,
    FailureClass? Failure = null,
    IReadOnlyList<string>? Warnings = null);

public interface IPlatformAgentRuntime
{
    Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken);
}

/// <summary>Validates agent output before it reaches orchestration (spec 8.3).</summary>
public static class AgentResultValidator
{
    public static FailureClass? Validate(AgentRunResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Status == AgentRunStatus.Failed)
        {
            return result.Failure ?? FailureClass.Unhandled;
        }

        if (result.Status == AgentRunStatus.Succeeded && string.IsNullOrWhiteSpace(result.StructuredOutput))
        {
            return FailureClass.SchemaViolation;
        }

        if (result.Status == AgentRunStatus.ProposedAction && result.ProposedActions.Count == 0)
        {
            return FailureClass.SchemaViolation;
        }

        return ClaimValidator.Validate(result.Claims, result.Evidence).Count > 0 ? FailureClass.EvidenceInsufficient : null;
    }
}

/// <summary>Wraps a runtime to enforce budgets and output validation, with one bounded repair attempt.</summary>
public sealed class GuardedAgentRuntime : IPlatformAgentRuntime
{
    private readonly IPlatformAgentRuntime _inner;

    public GuardedAgentRuntime(IPlatformAgentRuntime inner) => _inner = inner;

    public async Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Budget.IsExceeded)
        {
            return Fail("Budget exhausted.", FailureClass.BudgetExceeded);
        }

        AgentRunResult result = default!;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            result = await _inner.RunAsync(request, cancellationToken).ConfigureAwait(false);
            request.Budget.Consume(result.Usage.InputTokens + result.Usage.OutputTokens, result.Usage.EstimatedCost, result.Usage.ToolCalls);
            if (request.Budget.IsExceeded)
            {
                return Fail("Budget exceeded during run.", FailureClass.BudgetExceeded);
            }

            var problem = AgentResultValidator.Validate(result);
            if (problem is null)
            {
                return result;
            }

            if (problem is not (FailureClass.SchemaViolation or FailureClass.EvidenceInsufficient))
            {
                return result with { Status = AgentRunStatus.Failed, Failure = problem };
            }
        }

        return result with { Status = AgentRunStatus.Failed, Failure = AgentResultValidator.Validate(result) };
    }

    private static AgentRunResult Fail(string summary, FailureClass failure) =>
        new(AgentRunStatus.Failed, summary, null, [], [], [], new AgentUsage("none", 0, 0, 0, 0, "NZD"), failure);
}

/// <summary>Scriptable runtime for tests, local runs, and the Phase 0 spike.</summary>
public sealed class FakeAgentRuntime : IPlatformAgentRuntime
{
    private readonly Func<AgentRunRequest, AgentRunResult> _behaviour;

    public FakeAgentRuntime(Func<AgentRunRequest, AgentRunResult>? behaviour = null) => _behaviour = behaviour ?? DefaultResult;

    public int Calls { get; private set; }

    public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken cancellationToken)
    {
        Calls++;
        return Task.FromResult(_behaviour(request));
    }

    public static AgentRunResult DefaultResult(AgentRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var ev = new EvidenceRecord("EVD-01", EvidenceType.Observation, "fake://source", ContentHash.Sha256(request.Objective), null, DateTimeOffset.UnixEpoch);
        var claim = new Claim("CLM-01", $"Handled: {request.Objective}", ["EVD-01"], Confidence.Medium, Verification.Verified);
        return new AgentRunResult(AgentRunStatus.Succeeded, "done", "{\"ok\":true}", [claim], [ev], [],
            new AgentUsage("fake", 10, 5, 0, 0.01m, "NZD"));
    }
}
