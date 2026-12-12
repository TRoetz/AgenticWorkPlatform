namespace AgentPlatform.ControlPlane.Api.Planning;

/// <summary>
/// Deterministic fallback facilitator (PLANNING-CONTRACT.md §4): per-stage templates with
/// [bracketed] unknowns, the same role the fake agent runtime plays for orchestration — dev and
/// test runs get reproducible proposals without a model. Selected when Ai:Endpoint is unset or
/// Planning:Runtime=scripted.
/// </summary>
public sealed class ScriptedDiscoveryRuntime : IDiscoveryRuntime
{
    /// <summary>
    /// Proposes the next un-proposed template items for the session's stage, clamped by the detail
    /// level; when the stage's templates are exhausted the proposal comes back empty with
    /// recommendAdvance so the user knows the stage gate is clear.
    /// </summary>
    public Task<DiscoveryPromptResult> PromptAsync(PlanningSession session, IReadOnlyList<PlanningTurn> transcript, CancellationToken cancellationToken)
    {
        var (maxQuestions, maxItems) = FacilitatorPrompt.Clamps(session.Detail);
        var stage = session.Stage;
        var templates = Templates(stage, session);
        var existingTitles = session.Items
            .Where(i => i.Stage == stage)
            .Select(i => i.Title)
            .ToHashSet(StringComparer.Ordinal);

        var candidates = templates.Where(t => !existingTitles.Contains(t.Title)).ToList();
        var proposed = candidates.Take(maxItems).ToList();
        var questions = Questions(stage, session, maxQuestions);
        var recommendAdvance = candidates.Count <= proposed.Count;

        var narration = proposed.Count > 0
            ? $"Stage {stage} — {PlanningStages.NameOf(stage)}: proposing {proposed.Count} item(s) with [bracketed] unknowns for you to accept, revise or explain."
            : $"Stage {stage} — {PlanningStages.NameOf(stage)}: every item for this stage is on the table. Ready to advance?";

        var specs = proposed
            .Select(t => new ProposedItemSpec(t.Kind, t.Title, t.Body))
            .ToList();

        return Task.FromResult(new DiscoveryPromptResult(narration, specs, questions, recommendAdvance));
    }

    private static List<ProposedItemSpec> Templates(int stage, PlanningSession session) => stage switch
    {
        PlanningStages.First =>
        [
            new(PlanningItemKind.Framing, "Problem statement",
                (string.IsNullOrWhiteSpace(session.ProblemStatement)
                    ? string.Empty
                    : session.ProblemStatement + Environment.NewLine + Environment.NewLine)
                + "As a [who experiences the problem] I want [capability] so that [measurable win]."),
            new(PlanningItemKind.Framing, "Who uses it",
                "Primary users are [user role] working from [device/surface]; admins [admin activity]. Frequency: [how often]."),
            new(PlanningItemKind.Framing, "Measurable success",
                "Success is [metric] moving from [baseline] to [target] within [timeframe]; we will know it worked when [observable signal]."),
        ],
        PlanningStages.First + 1 =>
        [
            new(PlanningItemKind.Constraint, "Platform & deployment boundary",
                "Given the solution runs on [target platforms] and is hosted [cloud/on-prem/hybrid], with [compliance requirement] applying."),
            new(PlanningItemKind.Constraint, "Budget & timeline",
                "Given the build budget is [amount] and the timeline is [duration], with the team's skills being [skills]."),
            new(PlanningItemKind.Constraint, "Data boundary",
                "Given data stays within [region/boundary] and [retention rule] applies, with [systems] allowed to read it."),
        ],
        PlanningStages.First + 2 =>
        [
            new(PlanningItemKind.Scenario, "Happy path: [primary job]",
                """
                Given [precondition]
                When the user completes [primary action]
                Then [expected outcome] is shown
                And the "Save Record" button is enabled and shows a loading spinner while the save runs
                """),
            new(PlanningItemKind.Edge, "Edge: [failure mode]",
                """
                Given [failure condition]
                When [trigger] happens
                Then the user sees [friendly message]
                And no data is lost
                """),
            new(PlanningItemKind.Edge, "Edge: [concurrency/volume]",
                """
                Given [concurrent actors or volume]
                When [conflict occurs]
                Then [resolution rule] applies
                And the screen shows [state]
                """),
        ],
        PlanningStages.First + 3 =>
        [
            new(PlanningItemKind.Architecture, "Component boundaries",
                "Components: [list]. Each owns [responsibility]; [component A] calls [component B] over [protocol]."),
            new(PlanningItemKind.Architecture, "Data & event contracts",
                "Data lives in [store]; events: [list]; each contract is owned by [owner] and versioned with [rule]."),
            new(PlanningItemKind.Decision, "Trade-offs",
                "Option A [name]: [pros/cons]. Option B [name]: [pros/cons]. Recommended: [option] because [reason]."),
            new(PlanningItemKind.Plan, "Phased build plan",
                "Phase 1 [scope] delivers [outcome]. Phase 2 [scope] delivers [outcome]. Phase 3 [scope] delivers [outcome]."),
        ],
        PlanningStages.First + 4 => StageFiveTemplates(session.Detail),
        _ => [],
    };

    /// <summary>
    /// Stage 5 synthesises the verified contract; the dense-form outline (with its Examples table)
    /// is skipped at sketch level, where Examples tables are not required (PLANNING-CONTRACT.md §3).
    /// </summary>
    private static List<ProposedItemSpec> StageFiveTemplates(PlanningDetailLevel detail)
    {
        var templates = new List<ProposedItemSpec>
        {
            new(PlanningItemKind.Scenario, "Contract: [primary flow]",
                """
                Given [precondition from stage 3]
                When the user completes [primary flow]
                Then [verified outcome]
                And the "[accessible name]" button [observable state]
                """),
            new(PlanningItemKind.Edge, "Contract: [edge handling]",
                """
                Given [edge condition]
                When [trigger]
                Then [graceful outcome]
                And the form shows [validation message]
                """),
        };

        if (detail is not PlanningDetailLevel.Sketch)
        {
            templates.Add(new(PlanningItemKind.Scenario, "Contract: dense form (outline)",
                """
                Given the "[form name]" form is open
                When the user fills [field] with [value]
                Then the record saves
                And the screen shows [confirmation state]

                Examples:
                | field | value | saved |
                | [field one] | [value one] | yes |
                | [field two] | [value two] | yes |
                """));
        }

        return templates;
    }

    /// <summary>
    /// Deterministic question pool rotation: the offset is the number of proposals this stage has
    /// already had, so the same session state always yields the same questions.
    /// </summary>
    private static List<string> Questions(int stage, PlanningSession session, int maxQuestions)
    {
        var pool = QuestionPool(stage);
        var offset = session.Proposals.Count(p => p.Stage == stage) * maxQuestions;
        var questions = new List<string>(maxQuestions);
        for (var i = 0; i < maxQuestions && pool.Count > 0; i++)
        {
            questions.Add(pool[(offset + i) % pool.Count]);
        }

        return questions;
    }

    private static IReadOnlyList<string> QuestionPool(int stage) => stage switch
    {
        PlanningStages.First =>
        [
            "Who exactly feels this problem today?",
            "What does success look like in numbers?",
            "What happens today when the problem occurs?",
            "Who else is affected?",
            "What would make this a quick win?",
        ],
        PlanningStages.First + 1 =>
        [
            "Which platforms must this run on?",
            "Cloud, on-prem, or hybrid?",
            "Any compliance or data-residency rules?",
            "What budget and timeline apply?",
            "Which skills does the team bring?",
        ],
        PlanningStages.First + 2 =>
        [
            "What is the happy path, step by step?",
            "What is the most common failure?",
            "What happens with concurrent users?",
            "What volume should it handle?",
            "Where are the security boundaries?",
        ],
        PlanningStages.First + 3 =>
        [
            "What are the component boundaries?",
            "Where does data live?",
            "What are the trade-offs between options?",
            "Which phase ships first?",
            "What can be deferred?",
        ],
        PlanningStages.First + 4 =>
        [
            "Which scenario is the contract's core?",
            "Which edge cases must the contract cover?",
            "Which forms are dense enough for a table?",
            "Which accessible names matter?",
            "Is the contract ready to verify?",
        ],
        _ => [],
    };
}
