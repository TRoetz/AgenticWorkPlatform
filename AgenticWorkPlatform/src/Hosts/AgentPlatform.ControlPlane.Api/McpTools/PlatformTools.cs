using System.ComponentModel;
using AgentPlatform.Governance.Domain;
using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Application;
using ModelContextProtocol.Server;

/// <summary>
/// MCP tool surface mirroring the platform REST endpoints in PlatformEndpoints: manual approvals,
/// the agent catalog, project dashboards, evidence, audit export, and the autopilot toggle.
/// Each tool builds a scratch context mirroring the incoming MCP request's headers (see McpResults)
/// and invokes the exact handler the REST route uses.
/// </summary>
[McpServerToolType]
public sealed class PlatformTools(IServiceProvider services, IHttpContextAccessor httpContextAccessor)
{
    [McpServerTool(Name = "list_approvals")]
    [Description("Lists manual platform approvals for the caller's tenant as a JSON array of {id, type, status, decision, eligibleApprovers, expiresAt, version}. Optionally filter by status.")]
    public async Task<string> ListApprovals(string? status = null)
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        return await McpResults.ExecuteAsync(http, PlatformEndpoints.ListApprovals(status, http,
            scope.ServiceProvider.GetRequiredService<PlatformFeatureStore>()));
    }

    [McpServerTool(Name = "create_approval")]
    [Description("Requests a manual approval gate. Requires WorkRequester or AgentOperator; expiry must be within 30 days. Returns JSON {id, status, version}.")]
    public async Task<string> CreateApproval(CreateApprovalToolArgs args)
    {
        using var scope = services.CreateScope();
        var sp = scope.ServiceProvider;
        var http = McpResults.NewContext(sp, RequireIncoming());
        return await McpResults.ExecuteAsync(http, PlatformEndpoints.CreateApproval(
            new CreateApprovalRequest(args.Type, args.ActionType, args.TargetResource, args.NormalizedArguments,
                args.EligibleApprovers ?? [], args.ExpiresAt ?? DateTimeOffset.MaxValue, args.PolicyReason),
            http, sp.GetRequiredService<PlatformFeatureStore>(), sp.GetRequiredService<IClock>()));
    }

    [McpServerTool(Name = "resolve_approval")]
    [Description("Decides a manual platform approval (Approved, Rejected, or RevisionRequested). `version` must match the approval's rowVersion. Requires ActionApprover or DeliverableAcceptor.")]
    public async Task<string> ResolveApproval(string approvalId, string decision, long version, string? comment = null)
    {
        using var scope = services.CreateScope();
        var sp = scope.ServiceProvider;
        var http = McpResults.NewContext(sp, RequireIncoming());
        return await McpResults.ExecuteAsync(http, PlatformEndpoints.ResolveApproval(approvalId,
            new ResolveApprovalRequest(decision, comment, version), http,
            sp.GetRequiredService<PlatformFeatureStore>(), sp.GetRequiredService<IClock>()));
    }

    [McpServerTool(Name = "list_agents")]
    [Description("Lists the agent catalog as a JSON array of {id, name, description, version, owner, status, updatedAt}.")]
    public async Task<string> ListAgents()
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        return await McpResults.ExecuteAsync(http, PlatformEndpoints.ListAgents(http,
            scope.ServiceProvider.GetRequiredService<PlatformFeatureStore>()));
    }

    [McpServerTool(Name = "create_agent")]
    [Description("Registers an agent in the catalog with status Draft. Requires AgentCatalogManager. Returns JSON {id, name, status}.")]
    public async Task<string> CreateAgent(CreateAgentToolArgs args)
    {
        using var scope = services.CreateScope();
        var sp = scope.ServiceProvider;
        var http = McpResults.NewContext(sp, RequireIncoming());
        return await McpResults.ExecuteAsync(http, PlatformEndpoints.CreateAgent(
            new CreateAgentRequest(args.Name, args.Description, args.Version),
            http, sp.GetRequiredService<PlatformFeatureStore>(), sp.GetRequiredService<IClock>()));
    }

    [McpServerTool(Name = "set_agent_status")]
    [Description("Moves an agent through the lifecycle Draft->Testing->Approved->Deprecated->Retired (Retired->Approved allowed). Requires AgentCatalogManager. Returns the updated entry or a conflict marker.")]
    public async Task<string> SetAgentStatus(string agentId, string status)
    {
        using var scope = services.CreateScope();
        var sp = scope.ServiceProvider;
        var http = McpResults.NewContext(sp, RequireIncoming());
        return await McpResults.ExecuteAsync(http, PlatformEndpoints.SetAgentStatus(agentId, new AgentStatusRequest(status),
            http, sp.GetRequiredService<PlatformFeatureStore>(), sp.GetRequiredService<IClock>()));
    }

    [McpServerTool(Name = "accept_work_item")]
    [Description("Accepts a work item's deliverables, closing the run. Requires DeliverableAcceptor; `version` must match the item ETag. Returns JSON {id, state, version}.")]
    public async Task<string> AcceptWorkItem(string workItemId, long version)
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        http.Request.Headers.IfMatch = $"\"{version}\"";
        return await McpResults.ExecuteAsync(http, await PlatformEndpoints.AcceptAsync(workItemId, http,
            scope.ServiceProvider.GetRequiredService<WorkItemService>(), CancellationToken.None));
    }

    [McpServerTool(Name = "get_project_dashboard")]
    [Description("Returns a project dashboard: {projectId, total, byState counts, workItems}. Optionally filter by tenantId.")]
    public async Task<string> GetProjectDashboard(string projectId, string? tenantId = null)
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        return await McpResults.ExecuteAsync(http, await PlatformEndpoints.GetDashboard(projectId, tenantId, http,
            scope.ServiceProvider.GetRequiredService<WorkItemService>(), CancellationToken.None));
    }

    [McpServerTool(Name = "list_evidence")]
    [Description("Lists evidence records for the caller's tenant as a JSON array of {id, type, sourceRef, contentHash, capturedAt, mediaType, length}.")]
    public async Task<string> ListEvidence()
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        return await McpResults.ExecuteAsync(http, PlatformEndpoints.ListEvidence(http,
            scope.ServiceProvider.GetRequiredService<PlatformFeatureStore>()));
    }

    [McpServerTool(Name = "upload_evidence")]
    [Description("Stores an evidence artifact (base64 payload, up to 5 MiB) with a content hash. Requires AgentOperator or DeliverableAcceptor. Returns JSON {id, contentHash}.")]
    public async Task<string> UploadEvidence(UploadEvidenceToolArgs args)
    {
        using var scope = services.CreateScope();
        var sp = scope.ServiceProvider;
        var http = McpResults.NewContext(sp, RequireIncoming());
        return await McpResults.ExecuteAsync(http, await PlatformEndpoints.UploadEvidence(
            new UploadEvidenceRequest(args.Name, args.MediaType, args.SourceRef, args.Locator, args.Base64Content),
            http, sp.GetRequiredService<PlatformFeatureStore>(), sp.GetRequiredService<IClock>(), CancellationToken.None));
    }

    [McpServerTool(Name = "get_evidence_content")]
    [Description("Returns an evidence artifact payload as JSON {mediaType, base64}. 404 marker when absent.")]
    public async Task<string> GetEvidenceContent(string evidenceId)
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        return await McpResults.ExecuteAsync(http, await PlatformEndpoints.GetEvidenceContent(evidenceId, http,
            scope.ServiceProvider.GetRequiredService<PlatformFeatureStore>(), CancellationToken.None));
    }

    [McpServerTool(Name = "export_audit")]
    [Description("Exports the tenant's work-item state-machine audit trail as CSV text. Requires Auditor.")]
    public async Task<string> ExportAudit(string? tenantId = null)
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        return await McpResults.ExecuteAsync(http, await PlatformEndpoints.ExportAudit(tenantId, http,
            scope.ServiceProvider.GetRequiredService<WorkItemService>(), CancellationToken.None));
    }

    [McpServerTool(Name = "get_autopilot")]
    [Description("Returns whether autopilot is enabled: {enabled}. When enabled, eligible gates auto-resolve so runs continue without a human.")]
    public async Task<string> GetAutopilot()
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        return await McpResults.ExecuteAsync(http, PlatformEndpoints.GetAutopilot(http,
            scope.ServiceProvider.GetRequiredService<AutopilotService>()));
    }

    [McpServerTool(Name = "set_autopilot")]
    [Description("Turns autopilot on or off for the platform. Requires ActionApprover or PlanApprover. Enabling also sweeps pending agent gates under the autopilot identity. Returns {enabled, setBy, sweptGates}.")]
    public async Task<string> SetAutopilot(bool enabled)
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        return await McpResults.ExecuteAsync(http, await PlatformEndpoints.SetAutopilot(new AutopilotToggle(enabled), http,
            scope.ServiceProvider.GetRequiredService<AutopilotService>()).ConfigureAwait(false));
    }

    [McpServerTool(Name = "list_project_goals")]
    [Description("Lists a project's goals as a JSON array of {id, projectId, title, description, successCriteria, status, workItemIds, progress, createdAt, updatedAt}. Goals are what operators set in AWP; the goal driver turns open goals into governed work.")]
    public async Task<string> ListProjectGoals(string projectId)
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        return await McpResults.ExecuteAsync(http, await GoalsEndpoints.ListAsync(projectId, http,
            scope.ServiceProvider.GetRequiredService<GoalStore>(),
            scope.ServiceProvider.GetRequiredService<ProjectService>()).ConfigureAwait(false));
    }

    private HttpContext RequireIncoming() =>
        httpContextAccessor.HttpContext ?? throw new InvalidOperationException("No HTTP context is available for this MCP invocation.");
}

public sealed record CreateApprovalToolArgs(
    ApprovalType Type,
    string ActionType,
    string TargetResource,
    string? NormalizedArguments = null,
    IReadOnlyCollection<string>? EligibleApprovers = null,
    DateTimeOffset? ExpiresAt = null,
    string? PolicyReason = null);

public sealed record CreateAgentToolArgs(string Name, string Description, string Version);

public sealed record UploadEvidenceToolArgs(
    string Name,
    string MediaType,
    string SourceRef,
    string? Locator = null,
    string Base64Content = "");