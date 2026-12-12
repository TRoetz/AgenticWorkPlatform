using System.Text;

namespace AgentPlatform.ControlPlane.Api.Planning;

/// <summary>
/// Renders the finalize artifacts (PLANNING-CONTRACT.md §6) from accepted and revised items:
/// the verified Gherkin contract (<c>feature-&lt;slug&gt;.feature</c>) and the architecture &amp;
/// build plan. Tables embedded in item bodies are preserved verbatim.
/// </summary>
internal static class PlanningArtifacts
{
    public const string PlanFileName = "architecture-and-build-plan.md";
    public const string PlanMediaType = "text/markdown";
    public const string FeatureMediaType = "text/plain";

    public static string FeatureFileName(string title) => $"feature-{Slug(title)}.feature";

    /// <summary>
    /// The Gherkin contract: Feature + the stage-1 story, a Background built from the constraint
    /// items, then every accepted scenario/edge item from stages 3-5 as a Scenario, or a Scenario
    /// Outline when its body carries a data table.
    /// </summary>
    public static string RenderFeature(PlanningSession session)
    {
        var resolved = Resolved(session);
        var builder = new StringBuilder();
        builder.AppendLine(string.Concat("Feature: ", session.Title));
        builder.AppendLine();

        foreach (var framing in resolved.Where(i => i.Stage == PlanningStages.First && i.Kind is PlanningItemKind.Framing))
        {
            builder.AppendLine(Redent(framing.Body));
            builder.AppendLine();
        }

        var constraints = resolved.Where(i => i.Kind is PlanningItemKind.Constraint).ToList();
        if (constraints.Count > 0)
        {
            builder.AppendLine("Background:");
            foreach (var constraint in constraints)
            {
                builder.AppendLine(Redent(constraint.Body));
            }

            builder.AppendLine();
        }

        var scenarios = resolved
            .Where(i => i.Stage >= PlanningStages.First + 2 && i.Kind is PlanningItemKind.Scenario or PlanningItemKind.Edge)
            .ToList();

        foreach (var scenario in scenarios)
        {
            var hasTable = scenario.Body.Split('\n').Any(line => line.TrimStart().StartsWith('|'));
            builder.AppendLine(string.Concat(hasTable ? "Scenario Outline: " : "Scenario: ", scenario.Title));
            builder.AppendLine(Redent(scenario.Body));
            builder.AppendLine();
        }

        return builder.ToString();
    }

    /// <summary>
    /// The architecture &amp; build plan: one section per stage, each listing the stage's accepted
    /// items — the stage 4/5 items carry the component boundaries, contracts, trade-offs and phased plan.
    /// </summary>
    public static string RenderPlan(PlanningSession session)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# Architecture & Build Plan");
        builder.AppendLine();
        builder.AppendLine(string.Concat("Solution: ", session.Title));
        builder.AppendLine(string.Concat("Detail level: ", session.Detail.ToString().ToLowerInvariant()));
        builder.AppendLine(string.Concat("Problem statement: ", string.IsNullOrWhiteSpace(session.ProblemStatement) ? "—" : session.ProblemStatement));
        builder.AppendLine();

        foreach (var stage in Enumerable.Range(PlanningStages.First, PlanningStages.Last))
        {
            builder.AppendLine(string.Concat("## ", stage, ". ", PlanningStages.NameOf(stage)));
            builder.AppendLine();

            var items = Resolved(session).Where(i => i.Stage == stage).ToList();
            if (items.Count == 0)
            {
                builder.AppendLine("_No accepted items for this stage._");
                builder.AppendLine();
                continue;
            }

            foreach (var item in items)
            {
                builder.AppendLine(string.Concat("### ", item.Title));
                builder.AppendLine(item.Body);
                builder.AppendLine();
            }
        }

        return builder.ToString();
    }

    private static List<PlanningItem> Resolved(PlanningSession session) =>
        session.Items
            .Where(i => i.Status is PlanningItemStatus.Accepted or PlanningItemStatus.Revised)
            .OrderBy(i => i.Stage)
            .ToList();

    /// <summary>Indent Gherkin step lines two spaces; blank lines stay blank so tables and paragraphs survive.</summary>
    private static string Redent(string body)
    {
        var builder = new StringBuilder();
        foreach (var line in body.Replace("\r\n", "\n").Split('\n'))
        {
            builder.AppendLine(line.TrimEnd().Length == 0 ? string.Empty : "  " + line);
        }

        return builder.ToString().TrimEnd('\n');
    }

    internal static string Slug(string name)
    {
        var cleaned = new string(name
            .Select(c => char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-')
            .ToArray())
            .Trim('-');
        return cleaned.Length == 0 ? "session" : cleaned;
    }
}
