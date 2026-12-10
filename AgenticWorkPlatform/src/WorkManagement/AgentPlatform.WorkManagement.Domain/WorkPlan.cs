using AgentPlatform.SharedKernel;

namespace AgentPlatform.WorkManagement.Domain;

public enum WorkPackageState
{
    Planned, Blocked, Ready, Dispatched, Running, Waiting, Validating,
    Succeeded, Failed, Cancelled, Skipped, Compensating, Compensated,
}

public enum FailureClass
{
    TransientInfrastructure, TransientProvider, RateLimited, PolicyDenied, ApprovalRejected, InvalidInput,
    SchemaViolation, EvidenceInsufficient, ValidationFailed, BudgetExceeded, Timeout, Cancelled,
    NonIdempotentUncertainOutcome, Unhandled,
}

public static class FailurePolicy
{
    public static bool IsRetryable(FailureClass failure) =>
        failure is FailureClass.TransientInfrastructure or FailureClass.TransientProvider or FailureClass.RateLimited;

    /// <summary>Uncertain outcomes of non-idempotent writes must stop and create a reconciliation task.</summary>
    public static bool RequiresReconciliation(FailureClass failure) => failure == FailureClass.NonIdempotentUncertainOutcome;
}

public sealed class WorkPackage
{
    public WorkPackage(string id, string objective, string agentProfile, IEnumerable<string>? dependsOn = null, bool acceptSkippedPredecessor = false, bool requiresApproval = false)
    {
        Id = id;
        Objective = objective;
        AgentProfile = agentProfile;
        DependsOn = [.. dependsOn ?? []];
        AcceptSkippedPredecessor = acceptSkippedPredecessor;
        RequiresApproval = requiresApproval;
        State = DependsOn.Count == 0 ? WorkPackageState.Ready : WorkPackageState.Blocked;
    }

    public string Id { get; }

    public string Objective { get; }

    public string AgentProfile { get; }

    public IReadOnlyList<string> DependsOn { get; }

    /// <summary>Explicit routing rule allowing Skipped/Compensated predecessors to satisfy this dependency.</summary>
    public bool AcceptSkippedPredecessor { get; }

    /// <summary>Consequential packages suspend the run on an approval gate before the agent executes; autopilot may auto-grant.</summary>
    public bool RequiresApproval { get; }

    public WorkPackageState State { get; internal set; }
}

/// <summary>Dependency graph of work packages with deterministic scheduling and bounded parallelism (spec 6.3, 7.3).</summary>
public sealed class WorkPlan
{
    private readonly Dictionary<string, WorkPackage> _packages = [];

    public WorkPlan(IEnumerable<WorkPackage> packages, int maxParallelism)
    {
        ArgumentNullException.ThrowIfNull(packages);
        foreach (var p in packages)
        {
            if (!_packages.TryAdd(p.Id, p))
            {
                throw new ArgumentException($"Duplicate work package {p.Id}.", nameof(packages));
            }
        }

        foreach (var p in _packages.Values)
        {
            if (p.DependsOn.Any(d => !_packages.ContainsKey(d)))
            {
                throw new ArgumentException($"Work package {p.Id} has unknown dependency.", nameof(packages));
            }
        }

        if (HasCycle())
        {
            throw new ArgumentException("Work plan contains a dependency cycle.", nameof(packages));
        }

        MaxParallelism = Math.Max(1, maxParallelism);
    }

    public int MaxParallelism { get; }

    public IReadOnlyCollection<WorkPackage> Packages => _packages.Values;

    public WorkPackage Get(string id) => _packages[id];

    public bool IsComplete => _packages.Values.All(p => p.State is WorkPackageState.Succeeded or WorkPackageState.Skipped or WorkPackageState.Compensated);

    public bool HasTerminalFailure => _packages.Values.Any(p => p.State is WorkPackageState.Failed or WorkPackageState.Cancelled);

    /// <summary>Returns packages to dispatch now, respecting dependencies and the parallelism limit.</summary>
    public IReadOnlyList<WorkPackage> Dispatch()
    {
        foreach (var p in _packages.Values.Where(p => p.State == WorkPackageState.Blocked && DependenciesSatisfied(p)))
        {
            p.State = WorkPackageState.Ready;
        }

        var active = _packages.Values.Count(p => p.State is WorkPackageState.Dispatched or WorkPackageState.Running
            or WorkPackageState.Waiting or WorkPackageState.Validating);
        var batch = _packages.Values
            .Where(p => p.State == WorkPackageState.Ready)
            .OrderBy(p => p.Id, StringComparer.Ordinal)
            .Take(Math.Max(0, MaxParallelism - active))
            .ToList();
        foreach (var p in batch)
        {
            p.State = WorkPackageState.Dispatched;
        }

        return batch;
    }

    public Result<WorkPackageState> Report(string id, WorkPackageState newState)
    {
        var p = Get(id);
        if (p.State is WorkPackageState.Succeeded or WorkPackageState.Failed or WorkPackageState.Cancelled or WorkPackageState.Compensated)
        {
            return Result.Failure<WorkPackageState>("InvalidTransition", $"{id} is already terminal.");
        }

        p.State = newState;
        return Result.Success(newState);
    }

    public void CancelAll()
    {
        foreach (var p in _packages.Values.Where(p => p.State is not (WorkPackageState.Succeeded or WorkPackageState.Failed
            or WorkPackageState.Compensated or WorkPackageState.Skipped)))
        {
            p.State = WorkPackageState.Cancelled;
        }
    }

    private bool DependenciesSatisfied(WorkPackage p) => p.DependsOn.All(d =>
    {
        var s = _packages[d].State;
        return s == WorkPackageState.Succeeded || (p.AcceptSkippedPredecessor && s is WorkPackageState.Skipped or WorkPackageState.Compensated);
    });

    private bool HasCycle()
    {
        var visiting = new HashSet<string>();
        var done = new HashSet<string>();
        bool Visit(string id)
        {
            if (done.Contains(id))
            {
                return false;
            }

            if (!visiting.Add(id))
            {
                return true;
            }

            if (_packages[id].DependsOn.Any(Visit))
            {
                return true;
            }

            visiting.Remove(id);
            done.Add(id);
            return false;
        }

        return _packages.Keys.Any(Visit);
    }
}

/// <summary>Bounded autonomy limits (spec design principle 7).</summary>
public sealed class BudgetEnvelope
{
    public BudgetEnvelope(long maxTokens, decimal maxCost, int maxToolCalls, int maxRetries)
    {
        MaxTokens = maxTokens;
        MaxCost = maxCost;
        MaxToolCalls = maxToolCalls;
        MaxRetries = maxRetries;
    }

    public long MaxTokens { get; }

    public decimal MaxCost { get; }

    public int MaxToolCalls { get; }

    public int MaxRetries { get; }

    public long TokensUsed { get; private set; }

    public decimal CostUsed { get; private set; }

    public int ToolCallsUsed { get; private set; }

    public bool IsExceeded => TokensUsed > MaxTokens || CostUsed > MaxCost || ToolCallsUsed > MaxToolCalls;

    public void Consume(long tokens, decimal cost, int toolCalls)
    {
        TokensUsed += tokens;
        CostUsed += cost;
        ToolCallsUsed += toolCalls;
    }
}
