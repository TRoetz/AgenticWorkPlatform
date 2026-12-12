using System.Text;

namespace AgentPlatform.ControlPlane.Api.Planning;

/// <summary>
/// Builds the facilitator prompt (PLANNING-CONTRACT.md §1/§3/§5): the 5-stage loop instructions,
/// Gherkin conventions, UI semantic-role rules, detail clamps, and attachment captions, on top of
/// the solution-architect persona from the agent catalog. Shared by both runtimes so the prompt
/// and the engine clamps can never drift apart.
/// </summary>
internal static class FacilitatorPrompt
{
    /// <summary>Engine clamps per detail level (PLANNING-CONTRACT.md §3): (max questions, max items).</summary>
    internal static (int MaxQuestions, int MaxItems) Clamps(PlanningDetailLevel detail) => detail switch
    {
        PlanningDetailLevel.Sketch => (2, 1),
        PlanningDetailLevel.Standard => (3, 2),
        PlanningDetailLevel.Deep => (5, 3),
        _ => (3, 2),
    };

    private static string ExamplesRule(PlanningDetailLevel detail) => detail switch
    {
        PlanningDetailLevel.Sketch => "Do not require Examples tables.",
        PlanningDetailLevel.Standard => "Examples tables are optional; include one when a scenario has dense form data.",
        PlanningDetailLevel.Deep => "At least one Scenario Outline with an Examples table is required in stage 5.",
        _ => "Examples tables are optional; include one when a scenario has dense form data.",
    };

    private static string SynthesisDepth(PlanningDetailLevel detail) => detail switch
    {
        PlanningDetailLevel.Sketch => "summary only",
        PlanningDetailLevel.Standard => "per-stage coverage",
        PlanningDetailLevel.Deep => "full component, data and phased-plan depth",
        _ => "per-stage coverage",
    };

    private const string EnvelopeInstructions = """
        Respond ONLY with JSON in exactly this shape: {"narration":string,"items":[{"kind":"framing|scenario|constraint|edge|decision|architecture|plan","title":string,"body":string}],"questions":[string],"recommendAdvance":bool}.
        Every item body keeps its [bracketed] unknowns for the user to fill in. Never invent answers for unknowns.
        """;

    internal static string Build(PlanningSession session, IReadOnlyList<PlanningTurn> transcript, string persona)
    {
        var (maxQuestions, maxItems) = Clamps(session.Detail);
        var builder = new StringBuilder();

        if (!string.IsNullOrWhiteSpace(persona))
        {
            builder.AppendLine(persona.Trim());
            builder.AppendLine();
        }

        builder.AppendLine("You are facilitating a solution planning session. Run the 5-stage discovery loop below, one stage at a time;");
        builder.AppendLine("the engine tracks the current stage and will not advance it until the stage's items are accepted.");
        builder.AppendLine();
        builder.AppendLine("The 5 stages:");
        builder.AppendLine(string.Concat(1, ". ", PlanningStages.NameOf(1), " — who uses it, what job it does, measurable win."));
        builder.AppendLine(string.Concat(2, ". ", PlanningStages.NameOf(2), " — platforms, cloud/on-prem, compliance, budget, timeline, skills."));
        builder.AppendLine(string.Concat(3, ". ", PlanningStages.NameOf(3), " — happy paths first, then failure modes, concurrency, volumes, security boundaries."));
        builder.AppendLine(string.Concat(4, ". ", PlanningStages.NameOf(4), " — options, trade-offs, one recommended phased path."));
        builder.AppendLine(string.Concat(5, ". ", PlanningStages.NameOf(5), " — the verified .feature contract: Feature/As a/I want/So that, Background, Scenario(s), Scenario Outline + Examples, data tables for dense forms."));
        builder.AppendLine();
        builder.AppendLine("Loop rules:");
        builder.AppendLine("- Every turn proposes concrete next items (scenarios, suggestions for how the solution is built) with [bracketed] unknowns.");
        builder.AppendLine("- The user accepts, revises, explains (free-text guidance) or goes back to a prior item/stage.");
        builder.AppendLine("- A stage advances only when its items are accepted; never advance silently.");
        builder.AppendLine("- Write UI elements inside Gherkin by semantic role + accessible name (the \"Save Record\" button), observable state");
        builder.AppendLine("  (is disabled, shows a loading spinner), screen context in Background/Given, and data tables for dense forms.");
        builder.AppendLine("- Never use CSS selectors or pixel layouts.");
        builder.AppendLine();

        var detailLevel = session.Detail.ToString().ToLowerInvariant();
        builder.AppendLine(string.Concat("Detail level: ", detailLevel, ". Clamps for this turn:"));
        builder.AppendLine(string.Concat("- Propose at most ", maxItems, " item(s)."));
        builder.AppendLine(string.Concat("- Ask at most ", maxQuestions, " question(s)."));
        builder.AppendLine(string.Concat("- ", ExamplesRule(session.Detail)));
        builder.AppendLine(string.Concat("- Synthesis depth when asked to synthesise: ", SynthesisDepth(session.Detail), "."));
        builder.AppendLine();

        if (session.Attachments.Count > 0)
        {
            builder.AppendLine("Attachments the user provided (images are passed to you when this connection supports vision):");
            foreach (var attachment in session.Attachments)
            {
                var caption = string.IsNullOrWhiteSpace(attachment.Caption) ? "no caption" : attachment.Caption;
                builder.AppendLine(string.Concat("- ", attachment.Name, ": ", caption));
            }
        }
        else
        {
            builder.AppendLine("Attachments: none.");
        }

        builder.AppendLine();
        builder.AppendLine("Session state:");
        builder.AppendLine(string.Concat("- Title: ", session.Title));
        if (!string.IsNullOrWhiteSpace(session.ProblemStatement))
        {
            builder.AppendLine(string.Concat("- Problem statement: ", session.ProblemStatement));
        }

        var status = session.Status.ToString().ToLowerInvariant();
        builder.AppendLine(string.Concat("- Current stage: ", session.Stage, " (", session.StageName, "); status: ", status, "."));
        var accepted = session.Items.Count(i => i.Status is PlanningItemStatus.Accepted or PlanningItemStatus.Revised);
        builder.AppendLine(string.Concat("- Items resolved so far: ", accepted, " of ", session.Items.Count, "."));
        foreach (var stage in Enumerable.Range(PlanningStages.First, PlanningStages.Last))
        {
            var titles = session.Items.Where(i => i.Stage == stage).Select(i => i.Title).ToList();
            if (titles.Count > 0)
            {
                builder.AppendLine(string.Concat("- Stage ", stage, " items: ", string.Join("; ", titles)));
            }
        }

        builder.AppendLine();
        builder.AppendLine("Transcript (most recent last):");
        foreach (var turn in transcript.TakeLast(40))
        {
            var actor = turn.Actor.ToString().ToLowerInvariant();
            var op = turn.Op.ToString().ToLowerInvariant();
            var line = string.Concat(actor, "/", op);
            if (!string.IsNullOrWhiteSpace(turn.Text))
            {
                line = string.Concat(line, " — ", turn.Text);
            }

            builder.AppendLine(line);
        }

        builder.AppendLine();
        builder.AppendLine(EnvelopeInstructions);
        return builder.ToString();
    }
}
