using System.ComponentModel;
using AgentPlatform.Evidence.Domain;
using AgentPlatform.Orchestration.Durable;
using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Application;
using ModelContextProtocol.Server;

/// <summary>
/// MCP tool surface mirroring the orchestration REST endpoints in OrchestrationEndpoints.
/// `get_run_status` in ProjectTools already mirrors GET /work-items/{id}/orchestration; the tools here
/// cover the remaining routes: run, resume, deliverables, and the action-approval gates.
/// </summary>
[McpServerToolType]
public sealed class OrchestrationTools(IServiceProvider services, IHttpContextAccessor httpContextAccessor)
{
    [McpServerTool(Name = "orchestrate_work_item")]
    [Description("Runs a work item's plan through the orchestrator synchronously (state must allow it). Optional `packages` overrides the stored plan; budgets cap tokens/cost/tool calls. Requires PlanApprover. Returns JSON {workItem, run}.")]
    public async Task<string> OrchestrateWorkItem(string workItemId, OrchestrationRunToolArgs? args = null)
    {
        using var scope = services.CreateScope();
        var sp = scope.ServiceProvider;
        var http = McpResults.NewContext(sp, RequireIncoming());
        // Orchestration is concurrency-checked like the REST route; attach the
        // item's current ETag so MCP callers don't have to round-trip a version.
        var item = await sp.GetRequiredService<WorkItemService>().GetAsync(Ulid.Parse(workItemId), CancellationToken.None);
        if (item is not null)
        {
            http.Request.Headers.IfMatch = $"\"{item.RowVersion}\"";
        }
        var body = new OrchestrationRunRequest(
            args?.Packages?.Select(p => new OrchestrationPackageRequest(
                p.Id, p.Objective, p.AgentProfile, p.DependsOn, p.AcceptSkippedPredecessor, p.RequiresApproval)).ToList(),
            args?.MaxParallelism ?? 1, args?.MaxTokens, args?.MaxCost,
            args?.MaxToolCalls, args?.RequiredDeliverables);
        var result = await OrchestrationEndpoints.RunSynchronousAsync(workItemId, body, http,
            sp.GetRequiredService<WorkItemService>(), sp, sp.GetRequiredService<OrchestrationExecutionCoordinator>(),
            sp.GetRequiredService<OrchestrationRunStore>(), sp.GetRequiredService<IConfiguration>(), CancellationToken.None);
        return await McpResults.ExecuteAsync(http, result);
    }

    [McpServerTool(Name = "resume_orchestration")]
    [Description("Resumes a suspended orchestration run (after an approval decision or pause) with the same If-Match concurrency rule as REST. Requires PlanApprover. Returns JSON {workItem, run}.")]
    public async Task<string> ResumeOrchestration(string workItemId, long version)
    {
        using var scope = services.CreateScope();
        var sp = scope.ServiceProvider;
        var http = WithVersion(sp, version);
        var result = await OrchestrationEndpoints.ResumeSynchronousAsync(workItemId, http,
            sp.GetRequiredService<WorkItemService>(), sp, sp.GetRequiredService<OrchestrationExecutionCoordinator>(),
            sp.GetRequiredService<OrchestrationRunStore>(), sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<IClock>(), CancellationToken.None);
        return await McpResults.ExecuteAsync(http, result);
    }

    [McpServerTool(Name = "get_orchestration_deliverable")]
    [Description("Returns one stored deliverable of a run as JSON {name, mediaType, base64 content}.")]
    public async Task<string> GetOrchestrationDeliverable(string workItemId, string name)
    {
        using var scope = services.CreateScope();
        var sp = scope.ServiceProvider;
        var http = McpResults.NewContext(sp, RequireIncoming());
        var result = await OrchestrationEndpoints.GetDeliverableAsync(workItemId, name, http,
            sp.GetRequiredService<WorkItemService>(), sp.GetRequiredService<OrchestrationRunStore>(),
            sp.GetRequiredService<IArtifactStore>(), CancellationToken.None);
        return await McpResults.ExecuteAsync(http, result);
    }

    [McpServerTool(Name = "get_action_approval")]
    [Description("Returns the pending action-approval gate for a work item as JSON {id, type, status, eligibleApprovers, expiresAt, version}, or a 404 marker when none is pending.")]
    public async Task<string> GetActionApproval(string workItemId)
    {
        using var scope = services.CreateScope();
        var sp = scope.ServiceProvider;
        var http = McpResults.NewContext(sp, RequireIncoming());
        return await McpResults.ExecuteAsync(http, await OrchestrationEndpoints.GetApproval(workItemId, http,
            sp.GetRequiredService<WorkItemService>(), sp.GetRequiredService<IApprovalStore>(), CancellationToken.None));
    }

    [McpServerTool(Name = "list_action_approvals")]
    [Description("Lists every pending action-approval gate across the caller's tenant as a JSON array of {instanceId, etag, approval}. Only gates whose work item still awaits the decision are actionable.")]
    public async Task<string> ListActionApprovals()
    {
        using var scope = services.CreateScope();
        var sp = scope.ServiceProvider;
        var http = McpResults.NewContext(sp, RequireIncoming());
        return await McpResults.ExecuteAsync(http, await OrchestrationEndpoints.ListOrchestrationApprovalsAsync(http,
            sp.GetRequiredService<WorkItemService>(), sp.GetRequiredService<IApprovalStore>(), CancellationToken.None));
    }

    [McpServerTool(Name = "resolve_action_approval")]
    [Description("Decides a pending action-approval gate (Approved, Rejected, or RevisionRequested). `approvalVersion` must match the gate's version and `version` the work item ETag. Requires ActionApprover.")]
    public async Task<string> ResolveActionApproval(string workItemId, string decision, long approvalVersion, long version, string? comment = null)
    {
        using var scope = services.CreateScope();
        var sp = scope.ServiceProvider;
        var http = WithVersion(sp, version);
        var result = await OrchestrationEndpoints.ResolveApprovalAsync(workItemId,
            new ResolveOrchestrationApprovalRequest(decision, approvalVersion, comment),
            http, sp.GetRequiredService<WorkItemService>(), sp,
            sp.GetRequiredService<IClock>(), CancellationToken.None);
        return await McpResults.ExecuteAsync(http, result);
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

public sealed record OrchestrationPackageToolArgs(
    string Id,
    string Objective,
    string AgentProfile,
    IReadOnlyList<string>? DependsOn = null,
    bool AcceptSkippedPredecessor = false,
    bool RequiresApproval = false);

public sealed record OrchestrationRunToolArgs(
    IReadOnlyList<OrchestrationPackageToolArgs>? Packages = null,
    int MaxParallelism = 1,
    long? MaxTokens = null,
    decimal? MaxCost = null,
    int? MaxToolCalls = null,
    IReadOnlyList<string>? RequiredDeliverables = null);