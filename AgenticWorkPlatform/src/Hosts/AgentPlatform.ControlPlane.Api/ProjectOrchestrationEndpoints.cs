using System.Text.Json;
using AgentPlatform.ControlPlane.Api.AgentCatalog;
using AgentPlatform.AgentRuntime.Abstractions;
using AgentPlatform.Evidence.Domain;
using AgentPlatform.Governance.Domain;
using AgentPlatform.Orchestration.Durable;
using AgentPlatform.SharedKernel;
using AgentPlatform.ToolGateway;
using AgentPlatform.WorkManagement.Application;
using AgentPlatform.WorkManagement.Domain;
using Microsoft.AspNetCore.Routing;

/// <summary>Failure carrying an HTTP status so both the REST handler and MCP tools can map it to a response.</summary>
internal sealed class ProjectRunException(int statusCode, string title, string detail) : Exception(detail)
{
    public int StatusCode { get; } = statusCode;

    public string Title { get; } = title;
}

public static class ProjectOrchestrationEndpoints
{
    private static readonly Actor PlatformActor = new("platform-orchestrator", ActorKind.System);

    private static readonly Action<ILogger, Exception?> LogDesignDocsFailed = LoggerMessage.Define(
        LogLevel.Warning, new EventId(1, "DesignDocsMaterializationFailed"),
        "Design document materialisation failed for project run.");

    private static readonly Action<ILogger, Ulid, Exception?> LogProjectRunFailed = LoggerMessage.Define<Ulid>(
        LogLevel.Error, new EventId(2, "ProjectOrchestrationRunFailed"), "Project run failed for project {ProjectId}; re-drive the created work item from the work-item endpoints.");

    public static void Map(RouteGroupBuilder api) => api.MapPost("/projects/{projectId}/orchestrate", RunAsync);

    internal static async Task<IResult> RunAsync(
        string projectId, HttpContext http, ProjectService projects, WorkItemService service, OrchestrationRunStore runStore,
        IServiceProvider services, IServiceScopeFactory scopeFactory, CancellationToken cancellationToken)
    {
        Project project;
        OrchestrationRunRequest runRequest;
        Actor actor;
        try
        {
            (project, runRequest, actor) = await ResolveProjectRunAsync(projectId, http, projects, cancellationToken).ConfigureAwait(false);
        }
        catch (ProjectRunException ex)
        {
            return Results.Problem(statusCode: ex.StatusCode, title: ex.Title, detail: ex.Message);
        }

        // The run executes outside the request: LLM-driven orchestration can take minutes and control-plane
        // reads must never queue behind it. Progress arrives through the project's work-item endpoints.
        _ = Task.Run(async () =>
        {
            using var runScope = scopeFactory.CreateScope();
            var sp = runScope.ServiceProvider;
            var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Orchestration.ProjectRun");
            try
            {
                var (item, summary) = await ExecuteRunAsync(project, runRequest, sp, actor, CancellationToken.None).ConfigureAwait(false);
                await OrchestrationEndpoints.FinalizeRunAsync(sp.GetRequiredService<WorkItemService>(),
                    sp.GetRequiredService<OrchestrationRunStore>(), item.Id, summary, null, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogProjectRunFailed(log, project.Id, ex);
            }
        }, CancellationToken.None);

        return Results.Accepted($"/api/v1/projects/{projectId}",
            new { projectId, accepted = true, detail = "Project run started in the background; poll the project's work items for progress." });
    }

    /// <summary>Resolves caller and project for a project run; throws <see cref="ProjectRunException"/> with the HTTP mapping.</summary>
    internal static async Task<(Project Project, OrchestrationRunRequest RunRequest, Actor Actor)> ResolveProjectRunAsync(
        string projectId, HttpContext http, ProjectService projects, CancellationToken cancellationToken)
    {
        var actor = Auth.Resolve(http) ?? throw new ProjectRunException(StatusCodes.Status401Unauthorized, "Unauthorized", "Authentication is required.");
        if (!Auth.HasRole(http, "PlanApprover"))
        {
            throw new ProjectRunException(StatusCodes.Status403Forbidden, "Forbidden", "The PlanApprover role is required to orchestrate a project.");
        }

        if (!Ulid.TryParse(projectId, out var projectUid))
        {
            throw new ProjectRunException(StatusCodes.Status404NotFound, "NotFound", "Project not found.");
        }

        var project = await projects.GetAsync(projectUid, cancellationToken).ConfigureAwait(false)
            ?? throw new ProjectRunException(StatusCodes.Status404NotFound, "NotFound", "Project not found.");
        if (!Auth.TryGetTenant(http, project.TenantId, out _))
        {
            throw new ProjectRunException(StatusCodes.Status404NotFound, "NotFound", "Project not found.");
        }

        var runRequest = new OrchestrationRunRequest(
            [.. project.Plan.Packages.Select(p => new OrchestrationPackageRequest(p.Id, p.Objective, p.AgentProfile, p.DependsOn, p.AcceptSkippedPredecessor, p.RequiresApproval))],
            project.Plan.MaxParallelism, project.MaxTokens, project.MaxCost, project.MaxToolCalls, project.Plan.RequiredDeliverables);
        return (project, runRequest, actor);
    }

    /// <summary>
    /// Full project run pipeline: resolves the caller and project, creates a governed work item from the stored
    /// configuration, advances it to Running through the state machine, journals the run definition and executes
    /// the orchestrator. Post-run transitions are applied by the caller via OrchestrationEndpoints.FinalizeRunAsync.
    /// </summary>
    internal static async Task<(WorkItem Item, RunSummary Summary)> ExecuteProjectRunCoreAsync(
        string projectId, HttpContext http, ProjectService projects, WorkItemService service, OrchestrationRunStore runStore,
        IServiceProvider services, CancellationToken cancellationToken)
    {
        var (project, runRequest, actor) = await ResolveProjectRunAsync(projectId, http, projects, cancellationToken).ConfigureAwait(false);
        return await ExecuteRunAsync(project, runRequest, services, actor, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Executes one orchestrated run for a project: creates the governed work item, advances the state machine,
    /// journals the run definition and drives the orchestrator. Shared by the HTTP endpoint and the goal driver,
    /// which supplies its own run request built from the goal's packages.
    /// </summary>
    internal static async Task<(WorkItem Item, RunSummary Summary)> ExecuteRunAsync(
        Project project, OrchestrationRunRequest runRequest, IServiceProvider services, Actor actor, CancellationToken cancellationToken,
        string? workItemTitle = null, string? workItemObjective = null, IReadOnlyList<string>? acceptanceCriteria = null)
    {
        var service = services.GetRequiredService<WorkItemService>();
        var runtime = services.GetService<IPlatformAgentRuntime>()
            ?? throw new ProjectRunException(
                StatusCodes.Status503ServiceUnavailable, "OrchestrationUnavailable", "No IPlatformAgentRuntime has been configured for this host.");
        var requiredDeliverables = runRequest.RequiredDeliverables ?? [.. runRequest.Packages!.Select(p => $"{p.Id}.json")];
        var objective = workItemObjective
            ?? (string.IsNullOrWhiteSpace(project.Description)
                ? (project.Plan.Packages.Count > 0 ? project.Plan.Packages[0].Objective : null) ?? project.Name
                : project.Description);
        var draft = new WorkItemDraft(
            project.TenantId, workItemTitle ?? $"{project.Name} - agent run", objective,
            "All required deliverables produced and validated by the acceptance pipeline.",
            acceptanceCriteria ?? project.AcceptanceCriteria, actor.Id, ProjectId: project.Id);

        var created = await service.CreateAsync(draft, null, cancellationToken).ConfigureAwait(false);
        if (!created.IsSuccess)
        {
            throw ToProjectRunException(created);
        }

        var item = created.Value!;

        // Draft → Submitted (the requester submits their own run request; the validator guarantees criteria exist).
        var submitted = await service.SubmitAsync(item.Id, item.RowVersion, actor, cancellationToken).ConfigureAwait(false);
        if (!submitted.IsSuccess)
        {
            throw ToProjectRunException(submitted);
        }

        item = submitted.Value!;

        // Submitted → Assessing → Ready. Plan review for project runs happens when the ProjectManager saves this
        // configuration (create/update requires ProjectManager), so the platform advances intake and passes the plan
        // with a System actor instead of requiring a second human to approve each run's plan. Action-level governance
        // is untouched: consequential tool calls still suspend on ApprovalRequest inside the orchestrator.
        var intake = await service.TransitionAsync(item.Id, WorkItemTrigger.AcceptIntake, item.RowVersion, PlatformActor, null, cancellationToken)
            .ConfigureAwait(false);
        if (!intake.IsSuccess)
        {
            throw ToProjectRunException(intake);
        }

        var planPassed = await service.TransitionAsync(
                item.Id, WorkItemTrigger.PlanPasses, intake.Value!.RowVersion, PlatformActor, "Project plan pre-approved at configuration time.", cancellationToken)
            .ConfigureAwait(false);
        if (!planPassed.IsSuccess)
        {
            throw ToProjectRunException(planPassed);
        }

        // Ready → Running.
        var started = await service.TransitionAsync(item.Id, WorkItemTrigger.StartOrchestration, planPassed.Value!.RowVersion, PlatformActor, null, cancellationToken)
            .ConfigureAwait(false);
        if (!started.IsSuccess)
        {
            throw ToProjectRunException(started);
        }

        item = started.Value!;

        // Journal the run definition so later resumes through POST /work-items/{id}/orchestrate match byte-for-byte.
        var journal = services.GetRequiredService<IDurableJournal>();
        journal.Put(item.Id.ToString(), "orchestration:definition", JsonSerializer.Serialize(new { body = runRequest, requiredDeliverables }));

        // Grant, budget and orchestrator — same shape as the per-item orchestration endpoint.
        var configuration = services.GetRequiredService<IConfiguration>();
        var clock = services.GetRequiredService<IClock>();
        var grantedScopes = configuration.GetSection("Orchestration:GrantedToolScopes").Get<ToolScope[]>() ?? [];
        var grant = new CapabilityGrant(item.Id, grantedScopes, ToClassification(item.Classification), clock.UtcNow.AddHours(1));
        var eligibleApprovers = configuration.GetSection("Orchestration:EligibleApprovers").Get<string[]>() ?? [];

        // Per-agent system prompts from the project config; blank prompts are skipped so runtimes fall back to their own instructions.
        var agentInstructions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var agent in project.Agents)
        {
            if (!string.IsNullOrWhiteSpace(agent.SystemPrompt))
            {
                agentInstructions[agent.ProfileName] = agent.SystemPrompt;
            }
        }

        var plan = new WorkPlan(
            [.. runRequest.Packages!.Select(p => new WorkPackage(p.Id, p.Objective, p.AgentProfile, p.DependsOn, p.AcceptSkippedPredecessor, p.RequiresApproval))],
            runRequest.MaxParallelism);
        var input = new OrchestrationInput(item, plan, grant,
            OrchestrationEndpoints.Envelope(project.MaxTokens, project.MaxCost, project.MaxToolCalls),
            eligibleApprovers, requiredDeliverables, agentInstructions.Count > 0 ? agentInstructions : null,
            PackageBudgets: OrchestrationEndpoints.PersonaBudgetMap(
                services.GetRequiredService<AgentCatalogStore>(), runRequest.Packages!,
                project.MaxTokens, project.MaxCost, project.MaxToolCalls));

        // Per-project grant: a project created with autopilot on auto-resolves gated actions in its runs even
        // when the platform-wide grant is off; otherwise the platform grant governs.
        var autopilotPolicy = project.Autopilot
            ? new FixedAutopilotPolicy(true)
            : services.GetRequiredService<IAutopilotPolicy>();
        var orchestrator = new WorkItemOrchestrator(
            new GuardedAgentRuntime(runtime), services.GetRequiredService<AgentPlatform.ToolGateway.ToolGateway>(),
            services.GetRequiredService<IArtifactStore>(), clock, journal, services.GetRequiredService<IApprovalStore>(),
            autopilotPolicy, services.GetRequiredService<AgentPlatform.Evidence.Domain.IEvidenceSink>());
        var summary = await orchestrator.RunAsync(input, cancellationToken).ConfigureAwait(false);

        // Design documents (solution-architect, software-architect, lead-ui-designer) are
        // best-effort: materialise them after the run so a materialisation failure never
        // fails the run that produced them.
        var designDocs = services.GetService<AgentPlatform.ControlPlane.Api.DesignDocs.DesignDocMaterializer>();
        if (designDocs is not null)
        {
            try
            {
                await designDocs.MaterializeProjectDocsAsync(project, summary, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogDesignDocsFailed(services.GetRequiredService<ILoggerFactory>().CreateLogger("DesignDocs"), ex);
            }
        }
        return (item, summary);
    }

    private static ProjectRunException ToProjectRunException(Result<WorkItem> result) => new(
        result.Error!.Code switch
        {
            "NotFound" => StatusCodes.Status404NotFound,
            "ConcurrencyConflict" => StatusCodes.Status412PreconditionFailed,
            "Forbidden" or "SelfApproval" => StatusCodes.Status403Forbidden,
            "InvalidTransition" => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status400BadRequest,
        },
        result.Error.Code, result.Error.Message);

    private static Classification ToClassification(DataClassification classification) => classification switch
    {
        DataClassification.Public => Classification.Public,
        DataClassification.Internal => Classification.Internal,
        DataClassification.Confidential => Classification.Confidential,
        DataClassification.Restricted => Classification.Restricted,
        _ => throw new ArgumentOutOfRangeException(nameof(classification)),
    };
}