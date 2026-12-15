using AgentPlatform.SharedKernel;

namespace AgentPlatform.WorkManagement.Domain;

public enum RiskLevel { Low, Medium, High, Critical }

public enum DataClassification { Public, Internal, Confidential, Restricted }

public enum ActorKind { Human, System, Agent }

public sealed record Actor(string Id, ActorKind Kind);

public sealed record WorkItemTransitioned(
    Ulid EventId,
    DateTimeOffset OccurredAt,
    string CorrelationId,
    Ulid WorkItemId,
    WorkItemState From,
    WorkItemState To,
    WorkItemTrigger Trigger,
    string ActorId,
    string? Reason,
    long RowVersion) : DomainEvent(EventId, OccurredAt, CorrelationId);

public sealed record WorkItemDraft(
    string TenantId,
    string Title,
    string Objective,
    string ExpectedOutcome,
    IReadOnlyList<string> AcceptanceCriteria,
    string RequesterId,
    RiskLevel Risk = RiskLevel.Low,
    DataClassification Classification = DataClassification.Internal,
    Ulid? ProjectId = null,
    string? Scope = null,
    string? Exclusions = null,
    DateTimeOffset? Deadline = null,
    string? SourceSystemId = null);

/// <summary>Authoritative unit of requested work (spec 5.2, 6).</summary>
public sealed class WorkItem : AggregateRoot
{
    /// <summary>Reserved approver identity for the platform autopilot grant; gates may be resolved under it only while the grant is enabled.</summary>
    public const string AutopilotApproverId = "autopilot";

    private readonly List<string> _acceptanceCriteria = [];

    private WorkItem()
    {
        TenantId = Title = Objective = ExpectedOutcome = RequesterId = OwnerId = CorrelationId = string.Empty;
    }

    public Ulid Id { get; private set; }

    public Ulid? ProjectId { get; private set; }

    public string TenantId { get; private set; }

    public string Title { get; private set; }

    public string Objective { get; private set; }

    public string ExpectedOutcome { get; private set; }

    public string? Scope { get; private set; }

    public string? Exclusions { get; private set; }

    public IReadOnlyList<string> AcceptanceCriteria => _acceptanceCriteria;

    public RiskLevel Risk { get; private set; }

    public DataClassification Classification { get; private set; }

    public DateTimeOffset? Deadline { get; private set; }

    public WorkItemState State { get; private set; }

    public string? StateReason { get; private set; }

    public int PlanVersion { get; private set; }

    public string RequesterId { get; private set; }

    public string OwnerId { get; private set; }

    public string CorrelationId { get; private set; }

    public string? SourceSystemId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public static Result<WorkItem> Create(WorkItemDraft draft, IClock clock)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(clock);

        if (string.IsNullOrWhiteSpace(draft.TenantId) || string.IsNullOrWhiteSpace(draft.Title) ||
            string.IsNullOrWhiteSpace(draft.Objective) || string.IsNullOrWhiteSpace(draft.RequesterId))
        {
            return Result.Failure<WorkItem>("InvalidInput", "Tenant, title, objective and requester are required.");
        }

        var now = clock.UtcNow;
        var item = new WorkItem
        {
            Id = Ulid.New(now),
            ProjectId = draft.ProjectId,
            TenantId = draft.TenantId,
            Title = draft.Title,
            Objective = draft.Objective,
            ExpectedOutcome = draft.ExpectedOutcome,
            Scope = draft.Scope,
            Exclusions = draft.Exclusions,
            Risk = draft.Risk,
            Classification = draft.Classification,
            Deadline = draft.Deadline,
            RequesterId = draft.RequesterId,
            OwnerId = draft.RequesterId,
            SourceSystemId = draft.SourceSystemId,
            State = WorkItemState.Draft,
            CreatedAt = now,
            CorrelationId = Ulid.New(now).ToString(),
        };
        item._acceptanceCriteria.AddRange(draft.AcceptanceCriteria ?? []);
        return Result.Success(item);
    }

    /// <summary>Links the item to a project. Idempotent for the same project; rejected across projects.</summary>
    public Result<WorkItem> AttachProject(Ulid projectId)
    {
        if (ProjectId == projectId)
        {
            return Result.Success(this);
        }

        if (ProjectId is not null)
        {
            return Result.Failure<WorkItem>("Conflict", "Work item is already attached to another project.");
        }

        ProjectId = projectId;
        RowVersion++;
        return Result.Success(this);
    }

    /// <summary>Rehydrates persisted state without raising events.</summary>
    public static WorkItem Rehydrate(
        Ulid id, WorkItemDraft draft, WorkItemState state, long rowVersion, int planVersion, string correlationId, DateTimeOffset createdAt, string? reason)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var item = new WorkItem
        {
            Id = id,
            ProjectId = draft.ProjectId,
            TenantId = draft.TenantId,
            Title = draft.Title,
            Objective = draft.Objective,
            ExpectedOutcome = draft.ExpectedOutcome,
            Scope = draft.Scope,
            Exclusions = draft.Exclusions,
            Risk = draft.Risk,
            Classification = draft.Classification,
            Deadline = draft.Deadline,
            RequesterId = draft.RequesterId,
            OwnerId = draft.RequesterId,
            SourceSystemId = draft.SourceSystemId,
            State = state,
            StateReason = reason,
            PlanVersion = planVersion,
            CorrelationId = correlationId,
            CreatedAt = createdAt,
        };
        item._acceptanceCriteria.AddRange(draft.AcceptanceCriteria);
        item.RowVersion = rowVersion;
        return item;
    }

    /// <summary>Applies a transition enforcing state, row version, and segregation-of-duties rules (spec 6.2).</summary>
    public Result<WorkItemTransitioned> Transition(
        WorkItemTrigger trigger,
        WorkItemState expectedState,
        long expectedRowVersion,
        Actor actor,
        IClock clock,
        string? reason = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(clock);

        if (State != expectedState || RowVersion != expectedRowVersion)
        {
            return Result.Failure<WorkItemTransitioned>("ConcurrencyConflict", "Work item state or version changed.");
        }

        if (!WorkItemStateMachine.TryGetNext(State, trigger, out var next))
        {
            return Result.Failure<WorkItemTransitioned>("InvalidTransition", $"{trigger} is not allowed from {State}.");
        }

        var guard = CheckGuards(trigger, actor);
        if (guard is not null)
        {
            return Result.Failure<WorkItemTransitioned>(guard);
        }

        var from = State;
        State = next;
        StateReason = reason;
        RowVersion++;
        if (trigger is WorkItemTrigger.Resubmit)
        {
            PlanVersion++;
        }

        var evt = new WorkItemTransitioned(
            Ulid.New(clock.UtcNow), clock.UtcNow, CorrelationId, Id, from, next, trigger, actor.Id, reason, RowVersion);
        Raise(evt);
        return Result.Success(evt);
    }

    private ErrorInfo? CheckGuards(WorkItemTrigger trigger, Actor actor)
    {
        switch (trigger)
        {
            case WorkItemTrigger.Submit when _acceptanceCriteria.Count == 0:
                return new ErrorInfo("InvalidInput", "At least one acceptance criterion is required to submit.");

            // An agent may propose completion but never decide it.
            case WorkItemTrigger.ValidationPassedAutoAccept or WorkItemTrigger.ValidationPassedNeedsAcceptance
                or WorkItemTrigger.ValidationFailedRetry or WorkItemTrigger.PlanPasses or WorkItemTrigger.AcceptIntake
                when actor.Kind != ActorKind.System:
                return new ErrorInfo("Forbidden", "Only deterministic platform services may perform this transition.");

            // The reserved autopilot identity is a platform grant, not a human; the orchestration layer
            // only resolves gates under it when the operator enabled the grant.
            case WorkItemTrigger.ResolveAction when actor.Kind == ActorKind.System && actor.Id == AutopilotApproverId:
                return null;

            case WorkItemTrigger.ApprovePlan or WorkItemTrigger.Accept or WorkItemTrigger.ResolveAction
                or WorkItemTrigger.RequestPlanChanges or WorkItemTrigger.RejectPlan or WorkItemTrigger.RejectAcceptance
                when actor.Kind != ActorKind.Human:
                return new ErrorInfo("Forbidden", "A human decision is required.");

            case WorkItemTrigger.ApprovePlan or WorkItemTrigger.Accept             when actor.Id == RequesterId:
                           return new ErrorInfo("SelfApproval", "Requester cannot approve their own work.");

            case WorkItemTrigger.StartOrchestration or WorkItemTrigger.OutputProduced or WorkItemTrigger.ProposeGatedAction
                when actor.Kind == ActorKind.Human:
                return new ErrorInfo("Forbidden", "Execution transitions are performed by the platform.");

            default:
                return null;
        }
    }
}
