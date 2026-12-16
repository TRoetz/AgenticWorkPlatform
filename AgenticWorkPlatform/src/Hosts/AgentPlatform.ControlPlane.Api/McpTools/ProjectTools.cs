using System.ComponentModel;
using System.Text.Json;
using AgentPlatform.Orchestration.Durable;
using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Application;
using AgentPlatform.WorkManagement.Domain;
using ModelContextProtocol.Server;

/// <summary>
/// MCP tool surface for project configuration and one-click orchestration, mirroring the REST endpoints in
/// ProjectEndpoints/ProjectOrchestrationEndpoints. The SDK constructs a fresh instance of this type per tool
/// invocation, so the constructor takes only singletons (IServiceProvider + IHttpContextAccessor) and every
/// method opens its own DI scope for scoped services — correct regardless of how the SDK activates tools.
/// </summary>
[McpServerToolType]
public sealed class ProjectTools(IServiceProvider services, IHttpContextAccessor httpContextAccessor)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [McpServerTool(Name = "create_project")]
    [Description("Creates a project with stored agent configuration (agents, plan template, budget). Requires the ProjectManager role. Returns JSON {id, name}.")]
    public async Task<string> CreateProject(CreateProjectArgs args)
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        _ = Auth.Resolve(http) ?? throw new UnauthorizedAccessException("Unauthenticated.");
        if (!Auth.HasRole(http, "ProjectManager"))
        {
            throw new InvalidOperationException("Forbidden: the ProjectManager role is required to create projects.");
        }

        var tenantId = RequireTenant(http, args.TenantId);
        var draft = ToDraft(tenantId, args.Name, args.Description, args.Agents, args.Plan,
            args.MaxTokens, args.MaxCost, args.MaxToolCalls, args.AcceptanceCriteria);
        if (ProjectConfigValidator.Validate(draft) is { } errors)
        {
            throw new InvalidOperationException($"ValidationFailed: {JsonSerializer.Serialize(errors)}");
        }

        var result = await scope.ServiceProvider.GetRequiredService<ProjectService>()
            .CreateAsync(draft, http.RequestAborted).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            throw new InvalidOperationException($"{result.Error!.Code}: {result.Error.Message}");
        }

        return JsonSerializer.Serialize(new { id = result.Value!.Id.ToString(), name = result.Value.Name }, Json);
    }

    [McpServerTool(Name = "update_project")]
    [Description("Replaces a project's configuration (agents, plan template, budget). Requires the ProjectManager role. `version` must match the current ETag; returns the updated project JSON or throws ConcurrencyConflict.")]
    public async Task<string> UpdateProject(UpdateProjectArgs args)
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        _ = Auth.Resolve(http) ?? throw new UnauthorizedAccessException("Unauthenticated.");
        if (!Auth.HasRole(http, "ProjectManager"))
        {
            throw new InvalidOperationException("Forbidden: the ProjectManager role is required to update projects.");
        }

        if (!Ulid.TryParse(args.ProjectId, out var uid))
        {
            throw new InvalidOperationException($"NotFound: project '{args.ProjectId}' does not exist.");
        }

        var projects = scope.ServiceProvider.GetRequiredService<ProjectService>();
        var existing = await projects.GetAsync(uid, http.RequestAborted).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"NotFound: project '{args.ProjectId}' does not exist.");
        _ = RequireTenant(http, existing.TenantId);

        // Tenant is immutable on update; the stored value wins over any body value (parity with PUT /projects/{id}).
        var draft = ToDraft(existing.TenantId, args.Name, args.Description, args.Agents, args.Plan,
            args.MaxTokens, args.MaxCost, args.MaxToolCalls, args.AcceptanceCriteria);
        if (ProjectConfigValidator.Validate(draft) is { } errors)
        {
            throw new InvalidOperationException($"ValidationFailed: {JsonSerializer.Serialize(errors)}");
        }

        var result = await projects.UpdateAsync(uid, draft, args.Version, http.RequestAborted).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            throw new InvalidOperationException($"{result.Error!.Code}: {result.Error.Message}");
        }

        return JsonSerializer.Serialize(ProjectDto.From(result.Value!), Json);
    }

    [McpServerTool(Name = "list_projects")]
    [Description("Lists projects visible to the caller as a JSON array of {id, name, description}. Optionally filter by tenantId.")]
    public async Task<string> ListProjects(string? tenantId = null)
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        _ = Auth.Resolve(http) ?? throw new UnauthorizedAccessException("Unauthenticated.");
        if (!Auth.HasRole(http, "ProjectManager", "Auditor", "WorkRequester"))
        {
            throw new InvalidOperationException("Forbidden: one of ProjectManager, Auditor or WorkRequester is required to list projects.");
        }

        if (!Auth.TryGetTenant(http, tenantId, out var scopedTenant))
        {
            throw new InvalidOperationException("Forbidden: tenant mismatch.");
        }

        var projects = await scope.ServiceProvider.GetRequiredService<ProjectService>()
            .ListAsync(scopedTenant, http.RequestAborted).ConfigureAwait(false);
        return JsonSerializer.Serialize(projects.Select(p => new { id = p.Id.ToString(), name = p.Name, description = p.Description }), Json);
    }

    [McpServerTool(Name = "get_project")]
    [Description("Returns the full project configuration JSON for one project.")]
    public async Task<string> GetProject(string projectId)
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        _ = Auth.Resolve(http) ?? throw new UnauthorizedAccessException("Unauthenticated.");
        if (!Auth.HasRole(http, "ProjectManager", "Auditor", "WorkRequester"))
        {
            throw new InvalidOperationException("Forbidden: one of ProjectManager, Auditor or WorkRequester is required to read projects.");
        }

        var project = Ulid.TryParse(projectId, out var uid)
            ? await scope.ServiceProvider.GetRequiredService<ProjectService>().GetAsync(uid, http.RequestAborted).ConfigureAwait(false)
            : null;
        if (project is null || !Auth.TryGetTenant(http, project.TenantId, out _))
        {
            throw new InvalidOperationException($"NotFound: project '{projectId}' does not exist.");
        }

        return JsonSerializer.Serialize(ProjectDto.From(project), Json);
    }

    [McpServerTool(Name = "delete_project")]
    [Description("Deletes a project and cascades its work items and pending approval gates. Requires the ProjectManager role. Refuses with OrchestrationInProgress while a run is in flight. Returns JSON {id, deletedWorkItems}.")]
    public async Task<string> DeleteProject(string projectId)
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        _ = Auth.Resolve(http) ?? throw new UnauthorizedAccessException("Unauthenticated.");
        if (!Auth.HasRole(http, "ProjectManager"))
        {
            throw new InvalidOperationException("Forbidden: the ProjectManager role is required to delete projects.");
        }

        var project = Ulid.TryParse(projectId, out var uid)
            ? await scope.ServiceProvider.GetRequiredService<ProjectService>().GetAsync(uid, http.RequestAborted).ConfigureAwait(false)
            : null;
        if (project is null || !Auth.TryGetTenant(http, project.TenantId, out _))
        {
            throw new InvalidOperationException($"NotFound: project '{projectId}' does not exist.");
        }

        var deleted = await scope.ServiceProvider.GetRequiredService<ProjectService>().DeleteAsync(uid, http.RequestAborted).ConfigureAwait(false);
        if (!deleted.IsSuccess)
        {
            throw new InvalidOperationException($"{deleted.Error!.Code}: {deleted.Error.Message}");
        }

        return JsonSerializer.Serialize(new { id = projectId, deletedWorkItems = deleted.Value }, Json);
    }

    [McpServerTool(Name = "orchestrate_project")]
    [Description("One-click execution of a project's stored configuration: creates a governed work item, advances it through the state machine and runs the plan through the orchestrator. Requires the PlanApprover role. Returns JSON {workItem, run}.")]
    public async Task<string> OrchestrateProject(string projectId)
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        _ = Auth.Resolve(http) ?? throw new UnauthorizedAccessException("Unauthenticated.");

        try
        {
            var scoped = scope.ServiceProvider;
            var (item, summary) = await ProjectOrchestrationEndpoints.ExecuteProjectRunCoreAsync(
                    projectId, http, scoped.GetRequiredService<ProjectService>(), scoped.GetRequiredService<WorkItemService>(),
                    scoped.GetRequiredService<OrchestrationRunStore>(), services, http.RequestAborted)
                .ConfigureAwait(false);

            // Same post-run tail as the REST endpoint: persists the run summary and applies outcome transitions.
            await OrchestrationEndpoints.FinalizeRunAsync(
                    scoped.GetRequiredService<WorkItemService>(), scoped.GetRequiredService<OrchestrationRunStore>(),
                    item.Id, summary, http, http.RequestAborted)
                .ConfigureAwait(false);

            var final = await scoped.GetRequiredService<WorkItemService>()
                .GetAsync(item.Id, http.RequestAborted).ConfigureAwait(false) ?? item;
            return JsonSerializer.Serialize(new
            {
                workItem = WorkItemDto.From(final),
                run = new { outcome = summary.Outcome.ToString(), waitingFor = summary.WaitingFor, detail = summary.Detail },
            }, Json);
        }
        catch (ProjectRunException ex)
        {
            return JsonSerializer.Serialize(new { error = new { status = ex.StatusCode, title = ex.Title, detail = ex.Message } }, Json);
        }
    }

    [McpServerTool(Name = "get_run_status")]
    [Description("Returns the orchestration run state for a work item as JSON {state, outcome?, waitingFor?, detail?}.")]
    public async Task<string> GetRunStatus(string workItemId)
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        _ = Auth.Resolve(http) ?? throw new UnauthorizedAccessException("Unauthenticated.");

        if (!Ulid.TryParse(workItemId, out var uid))
        {
            throw new InvalidOperationException($"NotFound: work item '{workItemId}' does not exist.");
        }

        var scoped = scope.ServiceProvider;
        var item = await scoped.GetRequiredService<WorkItemService>().GetAsync(uid, http.RequestAborted).ConfigureAwait(false);
        if (item is null || !Auth.TryGetTenant(http, item.TenantId, out _))
        {
            throw new InvalidOperationException($"NotFound: work item '{workItemId}' does not exist.");
        }

        var run = scoped.GetRequiredService<OrchestrationRunStore>().Find(uid.ToString());
        return run is null
            ? JsonSerializer.Serialize(new { error = $"No orchestration run recorded for work item '{workItemId}'." }, Json)
            : JsonSerializer.Serialize(new
              {
                  state = item.State.ToString(),
                  outcome = run.Outcome.ToString(),
                  waitingFor = run.WaitingFor,
                  detail = run.Detail,
              }, Json);
    }

    private HttpContext RequireIncoming() =>
        httpContextAccessor.HttpContext ?? throw new InvalidOperationException("No HTTP context is available for this MCP invocation.");

    private static string RequireTenant(HttpContext http, string requestedTenant) =>
        Auth.TryGetTenant(http, requestedTenant, out var tenantId) && tenantId is not null
            ? tenantId
            : throw new InvalidOperationException("Forbidden: tenant mismatch or missing tenant claim.");

    private static ProjectDraft ToDraft(
        string tenantId, string name, string description, ProjectAgentConfig[]? agents, ProjectPlanTemplate? plan,
        long? maxTokens, decimal? maxCost, int? maxToolCalls, IReadOnlyList<string>? acceptanceCriteria) => new(
            tenantId, name, description ?? string.Empty, agents ?? [],
            plan ?? new ProjectPlanTemplate([]), maxTokens, maxCost, maxToolCalls, acceptanceCriteria);
}

public sealed record CreateProjectArgs(
    string TenantId,
    string Name,
    string Description,
    ProjectAgentConfig[] Agents,
    ProjectPlanTemplate Plan,
    long? MaxTokens = null,
    decimal? MaxCost = null,
    int? MaxToolCalls = null,
    IReadOnlyList<string>? AcceptanceCriteria = null);

public sealed record UpdateProjectArgs(
    string ProjectId,
    string Name,
    string Description,
    ProjectAgentConfig[] Agents,
    ProjectPlanTemplate Plan,
    long Version,
    long? MaxTokens = null,
    decimal? MaxCost = null,
    int? MaxToolCalls = null,
    IReadOnlyList<string>? AcceptanceCriteria = null);