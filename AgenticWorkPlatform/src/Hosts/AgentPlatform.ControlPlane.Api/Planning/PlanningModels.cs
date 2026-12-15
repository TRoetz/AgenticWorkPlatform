namespace AgentPlatform.ControlPlane.Api.Planning;

/// <summary>
/// Detail level chosen at session create (PLANNING-CONTRACT.md §3); drives the facilitator prompt
/// and the engine clamps: max questions per turn (2/3/5), max proposed items per turn (1/2/3),
/// Examples-table requirement (no/optional/yes), synthesis depth.
/// </summary>
public enum PlanningDetailLevel
{
    Sketch,
    Standard,
    Deep,
}

/// <summary>Item kind carried in the contract's Item shape (PLANNING-CONTRACT.md §2).</summary>
public enum PlanningItemKind
{
    Framing,
    Scenario,
    Constraint,
    Edge,
    Decision,
    Architecture,
    Plan,
}

/// <summary>Proposed until the user accepts or revises it; revised items carry the user's replacement body.</summary>
public enum PlanningItemStatus
{
    Proposed,
    Accepted,
    Revised,
}

public enum PlanningTurnActor
{
    Ai,
    User,
}

/// <summary>Turn operations of the discovery loop (PLANNING-CONTRACT.md §2).</summary>
public enum PlanningTurnOp
{
    Start,
    Propose,
    Accept,
    Revise,
    Explain,
    Back,
    Advance,
    Finalize,
}

/// <summary>
/// active: no pending proposal, the user still moves. awaitingUser: a proposal waits for
/// accept/revise/explain/back. complete: every stage accepted and advanced. finalized: artifacts rendered.
/// </summary>
public enum PlanningSessionStatus
{
    Active,
    AwaitingUser,
    Complete,
    Finalized,
}

/// <summary>The five discovery stages (PLANNING-CONTRACT.md §1).</summary>
public static class PlanningStages
{
    public const int First = 1;
    public const int Last = 5;

    private static readonly Dictionary<int, string> Names = new()
    {
        [First] = "Problem & success criteria",
        [First + 1] = "Constraints & tech boundaries",
        [First + 2] = "Core flows & edge cases",
        [First + 3] = "Architecture & build plan",
        [First + 4] = "Gherkin synthesis",
    };

    public static string NameOf(int stage) => Names.TryGetValue(stage, out var name) ? name : $"Stage {stage}";
}

/// <summary>One discovery-loop item; the proposal that introduced it embeds the same record.</summary>
public sealed record PlanningItem(string Id, int Stage, PlanningItemKind Kind, string Title, string Body, PlanningItemStatus Status);

/// <summary>A facilitator proposal (PLANNING-CONTRACT.md §2): concrete next items with [bracketed] unknowns.</summary>
public sealed record PlanningProposal(string Id, int Stage, IReadOnlyList<PlanningItem> Items, IReadOnlyList<string> Questions, bool RecommendAdvance);

/// <summary>One transcript entry; AI propose turns carry the narration in <see cref="Text"/>.</summary>
public sealed record PlanningTurn(
    string Id, PlanningTurnActor Actor, PlanningTurnOp Op, string? ItemId, string? Text, string? ProposalId, DateTimeOffset CreatedAt);

/// <summary>Uploaded image reference; the bytes live under the session's attachments directory.</summary>
public sealed record PlanningAttachment(string Name, string Caption, long Size, string MediaType);

/// <summary>Rendered on finalize; the bytes live under the session's artifacts directory.</summary>
public sealed record PlanningArtifact(string Name, string MediaType);

/// <summary>
/// A planning session (PLANNING-CONTRACT.md §2). The contract's session shape is the field set minus
/// <see cref="TenantId"/> (platform row-isolation) and <see cref="ProblemStatement"/> (create input,
/// re-shown for the facilitator) and plus <see cref="PageLinks"/> (Windshift page links recorded at finalize, §6).
/// </summary>
public sealed record PlanningSession(
    string Id,
    string TenantId,
    string Title,
    PlanningDetailLevel Detail,
    string? ProblemStatement,
    int Stage,
    string StageName,
    PlanningSessionStatus Status,
    IReadOnlyList<PlanningItem> Items,
    IReadOnlyList<PlanningProposal> Proposals,
    IReadOnlyList<PlanningTurn> Turns,
    IReadOnlyList<PlanningAttachment> Attachments,
    IReadOnlyList<PlanningArtifact> Artifacts,
    IReadOnlyList<string>? PageLinks,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? ProjectId = null,
    string? ProjectSource = null);

/// <summary>Row projection of GET /planning/sessions (PLANNING-CONTRACT.md §2).</summary>
public sealed record PlanningSessionSummary(string Id, string Title, PlanningDetailLevel Detail, int Stage, PlanningSessionStatus Status, DateTimeOffset UpdatedAt, string? ProjectId = null, string? ProjectSource = null);

/// <summary>Body of POST /api/v1/planning/sessions.</summary>
public sealed record CreatePlanningSessionRequest(string Title, PlanningDetailLevel Detail = PlanningDetailLevel.Standard, string? ProblemStatement = null, string? ProjectId = null, string? ProjectSource = null);

/// <summary>Body of PUT /api/v1/planning/sessions/{id}/project; null or empty id clears the tag.</summary>
public sealed record UpdatePlanningSessionProjectRequest(string? ProjectId, string? ProjectSource = null);

/// <summary>Body of POST /api/v1/planning/sessions/{id}/turn; <c>op</c> is parsed leniently so a bad value is a clear 400.</summary>
public sealed record PlanningTurnRequest(string Op, string? ItemId = null, string? Text = null, string? ProposalId = null);
