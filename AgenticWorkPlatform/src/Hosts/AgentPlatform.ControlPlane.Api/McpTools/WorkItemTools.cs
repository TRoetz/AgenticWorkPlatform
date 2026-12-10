using System.ComponentModel;
using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Application;
using AgentPlatform.WorkManagement.Domain;
using ModelContextProtocol.Server;

/// <summary>
/// MCP tool surface mirroring the work-item REST endpoints in WorkItemEndpoints. Each tool builds a scratch
/// context that mirrors the incoming MCP request's headers (see McpResults), then invokes the exact handler
/// the REST route uses, so authorization, tenant scoping, and optimistic concurrency (If-Match) behave identically.
/// </summary>
[McpServerToolType]
public sealed class WorkItemTools(IServiceProvider services, IHttpContextAccessor httpContextAccessor)
{
    [McpServerTool(Name = "create_work_item")]
    [Description("Creates a governed work item. Requires the WorkRequester role. Returns JSON {id, title, state, version, correlationId}.")]
    public async Task<string> CreateWorkItem(CreateWorkItemToolArgs args)
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        var result = await WorkItemEndpoints.CreateAsync(
            new CreateWorkItemRequest(args.TenantId, args.Title, args.Objective, args.ExpectedOutcome, args.AcceptanceCriteria,
                args.Risk ?? RiskLevel.Low, args.Classification ?? DataClassification.Internal, args.ProjectId, args.Scope,
                args.Exclusions, args.Deadline, args.SourceSystemId),
            http, scope.ServiceProvider.GetRequiredService<WorkItemService>(), CancellationToken.None);
        return await McpResults.ExecuteAsync(http, result);
    }

    [McpServerTool(Name = "list_work_items")]
    [Description("Lists work items visible to the caller as a JSON array. Optionally filter by tenantId. Requires WorkRequester, Auditor, or ProjectManager.")]
    public async Task<string> ListWorkItems(string? tenantId = null)
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        return await McpResults.ExecuteAsync(http, await WorkItemEndpoints.ListAsync(tenantId, http,
            scope.ServiceProvider.GetRequiredService<WorkItemService>(), CancellationToken.None));
    }

    [McpServerTool(Name = "get_work_item")]
    [Description("Returns one work item as JSON {id, title, state, version, correlationId}.")]
    public async Task<string> GetWorkItem(string workItemId)
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        return await McpResults.ExecuteAsync(http, await WorkItemEndpoints.GetAsync(workItemId, http,
            scope.ServiceProvider.GetRequiredService<WorkItemService>(), CancellationToken.None));
    }

    [McpServerTool(Name = "get_work_item_timeline")]
    [Description("Returns the work item's state-machine audit trail as a JSON array of {from, to, trigger, actorId, at, reason}.")]
    public async Task<string> GetWorkItemTimeline(string workItemId)
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        return await McpResults.ExecuteAsync(http, await WorkItemEndpoints.TimelineAsync(workItemId, http,
            scope.ServiceProvider.GetRequiredService<WorkItemService>(), CancellationToken.None));
    }

    [McpServerTool(Name = "submit_work_item")]
    [Description("Submits a work item for assessment. `version` must match the item's current ETag rowVersion. Requires WorkRequester.")]
    public async Task<string> SubmitWorkItem(string workItemId, long version)
    {
        using var scope = services.CreateScope();
        var http = WithVersion(scope.ServiceProvider, version);
        return await McpResults.ExecuteAsync(http, await WorkItemEndpoints.SubmitAsync(workItemId, http,
            scope.ServiceProvider.GetRequiredService<WorkItemService>(), CancellationToken.None));
    }

    [McpServerTool(Name = "cancel_work_item")]
    [Description("Cancels a work item, running compensation for anything already in flight. `version` must match the current ETag rowVersion. Requires WorkRequester.")]
    public async Task<string> CancelWorkItem(string workItemId, long version, string? reason = null)
    {
        using var scope = services.CreateScope();
        var http = WithVersion(scope.ServiceProvider, version);
        return await McpResults.ExecuteAsync(http, await WorkItemEndpoints.CancelAsync(workItemId, new CancelRequest(reason),
            http, scope.ServiceProvider.GetRequiredService<WorkItemService>(), CancellationToken.None));
    }

    [McpServerTool(Name = "resubmit_work_item")]
    [Description("Resubmits a NeedsRevision work item back to Assessing. `version` must match the current ETag rowVersion. Requires WorkRequester.")]
    public async Task<string> ResubmitWorkItem(string workItemId, long version)
    {
        using var scope = services.CreateScope();
        var http = WithVersion(scope.ServiceProvider, version);
        return await McpResults.ExecuteAsync(http, await WorkItemEndpoints.ResubmitAsync(workItemId, http,
            scope.ServiceProvider.GetRequiredService<WorkItemService>(), CancellationToken.None));
    }

    private HttpContext WithVersion(IServiceProvider scopedServices, long version)
    {
        var http = McpResults.NewContext(scopedServices, RequireIncoming());
        http.Request.Headers.IfMatch = $"\"{version}\"";
        return http;
    }

    private HttpContext RequireIncoming() =>
        httpContextAccessor.HttpContext ?? throw new InvalidOperationException("No HTTP context is available for this MCP invocation.");
}

public sealed record CreateWorkItemToolArgs(
    string TenantId,
    string Title,
    string Objective,
    string ExpectedOutcome,
    IReadOnlyList<string>? AcceptanceCriteria = null,
    RiskLevel? Risk = null,
    DataClassification? Classification = null,
    string? ProjectId = null,
    string? Scope = null,
    string? Exclusions = null,
    DateTimeOffset? Deadline = null,
    string? SourceSystemId = null);