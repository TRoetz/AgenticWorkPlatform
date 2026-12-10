using AgentPlatform.WorkManagement.Domain;

/// <summary>
/// Validates a project configuration at save time. Rules mirror the per-request orchestration validation in
/// OrchestrationEndpoints.TryBuildPlan so a stored template can never fail when it is later executed.
/// </summary>
internal static class ProjectConfigValidator
{
    private const int MaxPackages = 50;
    private const int MaxParallelism = 8;
    private const long MaxTokens = 100_000;
    private const decimal MaxCost = 100m;
    private const int MaxToolCalls = 100;

    /// <summary>Returns null when the draft is valid, otherwise a field-keyed error dictionary.</summary>
    public static Dictionary<string, string[]>? Validate(ProjectDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var errors = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        var plan = draft.Plan;
        if (plan?.Packages is not { Count: > 0 and <= MaxPackages })
        {
            Add(errors, "packages", $"Provide between 1 and {MaxPackages} packages.");
        }
        else
        {
            var packageIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var package in plan.Packages)
            {
                if (!IsSafePackageId(package.Id))
                {
                    Add(errors, "packages", $"Package ID '{package.Id}' is not a safe identifier.");
                }
                else if (!packageIds.Add(package.Id))
                {
                    Add(errors, "packages", $"Duplicate package ID '{package.Id}'.");
                }

                if (string.IsNullOrWhiteSpace(package.Objective) || package.Objective.Length > 4_000)
                {
                    Add(errors, "packages", $"Package '{package.Id}' needs an objective of at most 4000 characters.");
                }

                if (string.IsNullOrWhiteSpace(package.AgentProfile) || package.AgentProfile.Length > 128)
                {
                    Add(errors, "packages", $"Package '{package.Id}' needs an agent profile of at most 128 characters.");
                }
                else if (!HasAgent(draft.Agents, package.AgentProfile))
                {
                    Add(errors, "agents", $"Package '{package.Id}' references unknown agent profile '{package.AgentProfile}'.");
                }

                // Dependency existence and cycles are enforced structurally by the WorkPlan construction below.
                foreach (var dependency in package.DependsOn ?? [])
                {
                    if (!IsSafePackageId(dependency))
                    {
                        Add(errors, "packages", $"Package '{package.Id}' has an unsafe dependency '{dependency}'.");
                    }
                }
            }

            try
            {
                _ = new WorkPlan(plan.Packages.Select(p =>
                    new WorkPackage(p.Id, p.Objective ?? string.Empty, p.AgentProfile ?? string.Empty, p.DependsOn, p.AcceptSkippedPredecessor)),
                    Math.Max(1, plan.MaxParallelism));
            }
            catch (ArgumentException ex)
            {
                Add(errors, "packages", [ex.Message]);
            }
        }

        if (plan is null || plan.MaxParallelism is < 1 or > MaxParallelism)
        {
            Add(errors, "maxParallelism", $"Parallelism must be between 1 and {MaxParallelism}.");
        }

        if (draft.MaxTokens is < 1 or > MaxTokens)
        {
            Add(errors, "maxTokens", $"Tokens must be between 1 and {MaxTokens}.");
        }

        if (draft.MaxCost is <= 0 or > MaxCost)
        {
            Add(errors, "maxCost", $"Cost must be greater than 0 and at most {MaxCost}.");
        }

        if (draft.MaxToolCalls is < 0 or > MaxToolCalls)
        {
            Add(errors, "maxToolCalls", $"Tool calls must be between 0 and {MaxToolCalls}.");
        }

        if (plan?.RequiredDeliverables is { } deliverables)
        {
            if (deliverables.Count is 0 or > MaxPackages || deliverables.Any(string.IsNullOrWhiteSpace) ||
                deliverables.Distinct(StringComparer.Ordinal).Count() != deliverables.Count)
            {
                Add(errors, "requiredDeliverables", ["Provide unique, non-empty required deliverable names."]);
            }
            else
            {
                var producible = plan.Packages.Select(p => $"{p.Id}.json").ToHashSet(StringComparer.Ordinal);
                if (deliverables.Any(d => !producible.Contains(d)))
                {
                    Add(errors, "requiredDeliverables",
                        ["Only package artifacts named {packageId}.json can be required; the plan cannot produce other names."]);
                }
            }
        }

        if (draft.AcceptanceCriteria is null || draft.AcceptanceCriteria.All(string.IsNullOrWhiteSpace))
        {
            Add(errors, "acceptanceCriteria", ["At least one acceptance criterion is required so runs can be submitted."]);
        }

        return errors.Count == 0 ? null : errors.ToDictionary(e => e.Key, e => e.Value.Distinct(StringComparer.Ordinal).ToArray());
    }

    private static bool HasAgent(IReadOnlyList<ProjectAgentConfig>? agents, string profileName) =>
        agents?.Any(a => string.Equals(a.ProfileName, profileName, StringComparison.Ordinal)) == true;

    private static void Add(Dictionary<string, List<string>> errors, string field, string message) => Add(errors, field, [message]);

    private static void Add(Dictionary<string, List<string>> errors, string field, string[] messages)
    {
        if (!errors.TryGetValue(field, out var list))
        {
            errors[field] = list = [];
        }

        list.AddRange(messages);
    }

    private static bool IsSafePackageId(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 64 &&
        char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}