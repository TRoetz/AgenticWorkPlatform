using AgentPlatform.SharedKernel;

namespace AgentPlatform.WorkManagement.Domain;

/// <summary>A single work package inside a project's stored plan template (mirrors the orchestration request shape).</summary>
public sealed record ProjectPackage(
    string Id, string Objective, string AgentProfile, IReadOnlyList<string>? DependsOn = null, bool AcceptSkippedPredecessor = false, bool RequiresApproval = false);

/// <summary>Reusable plan template: packages plus scheduling and deliverable requirements.</summary>
public sealed record ProjectPlanTemplate(
    IReadOnlyList<ProjectPackage> Packages, int MaxParallelism = 1, IReadOnlyList<string>? RequiredDeliverables = null);

/// <summary>Per-agent configuration stored on a project, including the system prompt passed through to runtimes.</summary>
public sealed record ProjectAgentConfig(string ProfileName, string Version, string? SystemPrompt);

/// <summary>Everything needed to create or fully replace a project's configuration.</summary>
public sealed record ProjectDraft(
    string TenantId,
    string Name,
    string Description,
    IReadOnlyList<ProjectAgentConfig> Agents,
    ProjectPlanTemplate Plan,
    long? MaxTokens = null,
    decimal? MaxCost = null,
    int? MaxToolCalls = null,
    IReadOnlyList<string>? AcceptanceCriteria = null,
    bool Autopilot = false);

/// <summary>First-class reusable agent orchestration configuration: plan template, budget and per-agent system prompts.</summary>
public sealed class Project : AggregateRoot
{
    private Project()
    {
        TenantId = Name = Description = string.Empty;
        Agents = [];
        Plan = new ProjectPlanTemplate([]);
        AcceptanceCriteria = [];
    }

    public Ulid Id { get; private set; }

    public string TenantId { get; private set; }

    public string Name { get; private set; }

    public string Description { get; private set; }

    public IReadOnlyList<ProjectAgentConfig> Agents { get; private set; }

    public ProjectPlanTemplate Plan { get; private set; }

    public long? MaxTokens { get; private set; }

    public decimal? MaxCost { get; private set; }

    public int? MaxToolCalls { get; private set; }

    public IReadOnlyList<string> AcceptanceCriteria { get; private set; }

    /// <summary>Per-project grant: when on, gated actions in this project's orchestrated runs auto-resolve under the autopilot identity.</summary>
    public bool Autopilot { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Config-shape validation (package ids, budgets, deliverables) is enforced by the host layer before this factory runs.</summary>
    public static Result<Project> Create(ProjectDraft draft, IClock clock)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(clock);

        if (string.IsNullOrWhiteSpace(draft.TenantId) || string.IsNullOrWhiteSpace(draft.Name))
        {
            return Result.Failure<Project>("InvalidInput", "Tenant and name are required.");
        }

        var now = clock.UtcNow;
        var project = new Project
        {
            Id = Ulid.New(now),
            TenantId = draft.TenantId,
            Name = draft.Name,
            Description = draft.Description ?? string.Empty,
            Agents = draft.Agents ?? [],
            Plan = draft.Plan ?? new ProjectPlanTemplate([]),
            MaxTokens = draft.MaxTokens,
            MaxCost = draft.MaxCost,
            MaxToolCalls = draft.MaxToolCalls,
            AcceptanceCriteria = draft.AcceptanceCriteria ?? [],
            Autopilot = draft.Autopilot,
            CreatedAt = now,
        };
        return Result.Success(project);
    }

    /// <summary>Rehydrates persisted state without raising events.</summary>
    public static Project Rehydrate(Ulid id, ProjectDraft draft, DateTimeOffset createdAt, long rowVersion)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var project = new Project
        {
            Id = id,
            TenantId = draft.TenantId,
            Name = draft.Name,
            Description = draft.Description ?? string.Empty,
            Agents = draft.Agents ?? [],
            Plan = draft.Plan ?? new ProjectPlanTemplate([]),
            MaxTokens = draft.MaxTokens,
            MaxCost = draft.MaxCost,
            MaxToolCalls = draft.MaxToolCalls,
            AcceptanceCriteria = draft.AcceptanceCriteria ?? [],
            Autopilot = draft.Autopilot,
            CreatedAt = createdAt,
        };
        project.RowVersion = rowVersion;
        return project;
    }

    /// <summary>Replaces the mutable configuration in place and advances the row version (identity and creation time are kept).</summary>
    public Result<bool> Update(ProjectDraft updated)
    {
        ArgumentNullException.ThrowIfNull(updated);
        Name = updated.Name;
        Description = updated.Description ?? string.Empty;
        Agents = updated.Agents ?? [];
        Plan = updated.Plan ?? new ProjectPlanTemplate([]);
        MaxTokens = updated.MaxTokens;
        MaxCost = updated.MaxCost;
        MaxToolCalls = updated.MaxToolCalls;
        AcceptanceCriteria = updated.AcceptanceCriteria ?? [];
        Autopilot = updated.Autopilot;
        RowVersion++;
        return Result.Success(true);
    }

    /// <summary>Rebuilds the draft form of this project (used by persistence round-trips).</summary>
    public ProjectDraft ToDraft() => new(
        TenantId, Name, Description, Agents, Plan, MaxTokens, MaxCost, MaxToolCalls, AcceptanceCriteria, Autopilot);
}