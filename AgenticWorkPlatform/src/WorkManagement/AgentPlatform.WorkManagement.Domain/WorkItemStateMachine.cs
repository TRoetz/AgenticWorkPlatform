namespace AgentPlatform.WorkManagement.Domain;

/// <summary>Spec section 6.1 authoritative states.</summary>
public enum WorkItemState
{
    Draft,
    Submitted,
    Assessing,
    AwaitingPlanApproval,
    NeedsRevision,
    Ready,
    Running,
    AwaitingActionApproval,
    Suspended,
    Validating,
    AwaitingAcceptance,
    Cancelling,
    Completed,
    Cancelled,
    Rejected,
    Failed,
}

public enum WorkItemTrigger
{
    Submit,
    AcceptIntake,
    RequirePlanApproval,
    PlanPasses,
    ApprovePlan,
    RequestPlanChanges,
    RejectPlan,
    Resubmit,
    StartOrchestration,
    ProposeGatedAction,
    ResolveAction,
    RejectActionNoAlternative,
    Suspend,
    Resume,
    OutputProduced,
    ValidationPassedNeedsAcceptance,
    ValidationPassedAutoAccept,
    ValidationFailedRetry,
    Accept,
    RejectAcceptance,
    Cancel,
    RequestCancellation,
    CompensationComplete,
    TerminalFailure,
}

public static class WorkItemStateMachine
{
    private static readonly Dictionary<(WorkItemState, WorkItemTrigger), WorkItemState> Table = new()
    {
        [(WorkItemState.Draft, WorkItemTrigger.Submit)] = WorkItemState.Submitted,
        [(WorkItemState.Submitted, WorkItemTrigger.AcceptIntake)] = WorkItemState.Assessing,
        [(WorkItemState.Assessing, WorkItemTrigger.RequirePlanApproval)] = WorkItemState.AwaitingPlanApproval,
        [(WorkItemState.Assessing, WorkItemTrigger.PlanPasses)] = WorkItemState.Ready,
        [(WorkItemState.AwaitingPlanApproval, WorkItemTrigger.ApprovePlan)] = WorkItemState.Ready,
        [(WorkItemState.AwaitingPlanApproval, WorkItemTrigger.RequestPlanChanges)] = WorkItemState.NeedsRevision,
        [(WorkItemState.AwaitingPlanApproval, WorkItemTrigger.RejectPlan)] = WorkItemState.Rejected,
        [(WorkItemState.NeedsRevision, WorkItemTrigger.Resubmit)] = WorkItemState.Assessing,
        [(WorkItemState.Ready, WorkItemTrigger.StartOrchestration)] = WorkItemState.Running,
        [(WorkItemState.Running, WorkItemTrigger.ProposeGatedAction)] = WorkItemState.AwaitingActionApproval,
        [(WorkItemState.AwaitingActionApproval, WorkItemTrigger.ResolveAction)] = WorkItemState.Running,
        [(WorkItemState.AwaitingActionApproval, WorkItemTrigger.RejectActionNoAlternative)] = WorkItemState.Failed,
        [(WorkItemState.Running, WorkItemTrigger.Suspend)] = WorkItemState.Suspended,
        [(WorkItemState.Suspended, WorkItemTrigger.Resume)] = WorkItemState.Running,
        [(WorkItemState.Running, WorkItemTrigger.OutputProduced)] = WorkItemState.Validating,
        [(WorkItemState.Validating, WorkItemTrigger.ValidationPassedNeedsAcceptance)] = WorkItemState.AwaitingAcceptance,
        [(WorkItemState.Validating, WorkItemTrigger.ValidationPassedAutoAccept)] = WorkItemState.Completed,
        [(WorkItemState.Validating, WorkItemTrigger.ValidationFailedRetry)] = WorkItemState.NeedsRevision,
        [(WorkItemState.AwaitingAcceptance, WorkItemTrigger.Accept)] = WorkItemState.Completed,
        [(WorkItemState.AwaitingAcceptance, WorkItemTrigger.RejectAcceptance)] = WorkItemState.NeedsRevision,
        [(WorkItemState.Ready, WorkItemTrigger.Cancel)] = WorkItemState.Cancelled,
        [(WorkItemState.Running, WorkItemTrigger.RequestCancellation)] = WorkItemState.Cancelling,
        [(WorkItemState.AwaitingActionApproval, WorkItemTrigger.RequestCancellation)] = WorkItemState.Cancelling,
        [(WorkItemState.Suspended, WorkItemTrigger.RequestCancellation)] = WorkItemState.Cancelling,
        [(WorkItemState.Cancelling, WorkItemTrigger.CompensationComplete)] = WorkItemState.Cancelled,
        [(WorkItemState.Assessing, WorkItemTrigger.TerminalFailure)] = WorkItemState.Failed,
        [(WorkItemState.Running, WorkItemTrigger.TerminalFailure)] = WorkItemState.Failed,
        [(WorkItemState.Validating, WorkItemTrigger.TerminalFailure)] = WorkItemState.Failed,
    };

    public static bool IsTerminal(WorkItemState state) =>
        state is WorkItemState.Completed or WorkItemState.Cancelled or WorkItemState.Rejected or WorkItemState.Failed;

    public static bool TryGetNext(WorkItemState from, WorkItemTrigger trigger, out WorkItemState next) =>
        Table.TryGetValue((from, trigger), out next);

    public static IReadOnlyCollection<(WorkItemState From, WorkItemTrigger Trigger, WorkItemState To)> Transitions =>
        [.. Table.Select(kv => (kv.Key.Item1, kv.Key.Item2, kv.Value))];
}
