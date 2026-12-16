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
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

public sealed record OrchestrationPackageRequest(
    string Id, string Objective, string AgentProfile, IReadOnlyList<string>? DependsOn = null, bool AcceptSkippedPredecessor = false, bool RequiresApproval = false);

public sealed record OrchestrationRunRequest(
    IReadOnlyList<OrchestrationPackageRequest>? Packages,
    int MaxParallelism = 1,
    long? MaxTokens = null,
    decimal? MaxCost = null,
    int? MaxToolCalls = null,
    IReadOnlyList<string>? RequiredDeliverables = null);

public sealed record ResolveOrchestrationApprovalRequest(string Decision, long ApprovalVersion, string? Comment);

internal sealed record OrchestrationDefinitionSnapshot(OrchestrationRunRequest Body, IReadOnlyList<string>? RequiredDeliverables);

public sealed record OrchestrationApprovalSummary(
    string Id, string Type, string ActionType, string TargetResource, string PayloadHash, string PolicyReason, string RequesterId,
    IReadOnlyCollection<string> EligibleApprovers, DateTimeOffset ExpiresAt, string Status, long Version,
    ApprovalDecisionDto? Decision = null);

/// <summary>Who decided a gate and why; null while the gate is still pending.</summary>
public sealed record ApprovalDecisionDto(string ApproverId, string Decision, string? Comment, DateTimeOffset At, string PolicyVersion);

public static class OrchestrationEndpoints
{
    private const int MaxPackages = 50;
    private const int MaxParallelism = 8;

    private static readonly Action<ILogger, Ulid, Exception?> LogSweepRedriveFailed = LoggerMessage.Define<Ulid>(
        LogLevel.Error, new EventId(9001, "AutopilotSweepRedriveFailed"), "Autopilot sweep re-drive failed for work item {ItemId}.");

    private static readonly Action<ILogger, Ulid, Exception?> LogWorkItemRunFailed = LoggerMessage.Define<Ulid>(
        LogLevel.Error, new EventId(9002, "OrchestrationWorkItemRunFailed"), "Orchestration run failed for work item {ItemId}; resume it via the work-item orchestrate endpoint.");

    private static readonly Action<ILogger, Ulid, Exception?> LogWorkItemResumeFailed = LoggerMessage.Define<Ulid>(
        LogLevel.Error, new EventId(9003, "OrchestrationWorkItemResumeFailed"), "Resume of work item {ItemId} failed; the item stays resumable.");

    private static readonly JsonSerializerOptions DefinitionJsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Budget for a run or package: a null cap on any dimension means unlimited there.</summary>
    internal static BudgetEnvelope Envelope(long? maxTokens, decimal? maxCost, int? maxToolCalls) =>
        new(maxTokens ?? long.MaxValue, maxCost ?? decimal.MaxValue, maxToolCalls ?? int.MaxValue, maxRetries: 0);

    /// <summary>Persona catalog caps win over run defaults; profiles without a catalog entry fall back to the defaults.</summary>
    internal static BudgetEnvelope PersonaEnvelope(AgentCatalogStore store, string profile, long? defaultTokens, decimal? defaultCost, int? defaultToolCalls)
    {
        var entry = store.Get(profile);
        return Envelope(entry?.MaxTokens ?? defaultTokens, entry?.MaxCost ?? defaultCost, entry?.MaxToolCalls ?? defaultToolCalls);
    }

    /// <summary>One budget per distinct package profile so each persona can carry its own caps.</summary>
    internal static IReadOnlyDictionary<string, BudgetEnvelope> PersonaBudgetMap(
        AgentCatalogStore store, IEnumerable<OrchestrationPackageRequest> packages, long? defaultTokens, decimal? defaultCost, int? defaultToolCalls)
    {
        var map = new Dictionary<string, BudgetEnvelope>(StringComparer.Ordinal);
        foreach (var profile in packages.Select(p => p.AgentProfile).Distinct(StringComparer.Ordinal))
        {
            map[profile] = PersonaEnvelope(store, profile, defaultTokens, defaultCost, defaultToolCalls);
        }
        return map;
    }

    public static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/work-items/{id}/orchestrate", RunAsync);
        api.MapGet("/work-items/{id}/orchestration", GetRunAsync);
        api.MapGet("/work-items/{id}/orchestration/deliverables/{name}", GetDeliverableAsync);
        api.MapGet("/work-items/{id}/orchestration/approval", GetApproval);
        api.MapGet("/approvals/orchestration", ListOrchestrationApprovalsAsync);
        api.MapPost("/work-items/{id}/orchestration/approval/resolve", ResolveApprovalAsync);
        api.MapPost("/work-items/{id}/orchestration/resume", ResumeAsync);
    }

    internal static async Task<IResult> RunAsync(
        string id, OrchestrationRunRequest body, HttpContext http, WorkItemService service, IServiceProvider services,
        OrchestrationExecutionCoordinator coordinator, OrchestrationRunStore runStore,
        IConfiguration configuration, IServiceScopeFactory scopeFactory, CancellationToken cancellationToken)
    {
        var (error, prepared) = await PrepareRunAsync(id, body, http, service, services, coordinator, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        // The run executes outside the request: an orchestration can take minutes (LLM calls, gates) and
        // control-plane reads must never queue behind it. The response carries the item as far as it has
        // been transitioned; progress arrives through the work-item and orchestration-status endpoints.
        var accepted = prepared!;
        _ = Task.Run(async () =>
        {
            using (accepted.Lease)
            {
                using var runScope = scopeFactory.CreateScope();
                var sp = runScope.ServiceProvider;
                var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Orchestration.WorkItemRun");
                try
                {
                    var summary = await BuildOrchestrator(sp, sp.GetRequiredService<IClock>(), sp.GetRequiredService<IDurableJournal>())
                        .RunAsync(accepted.Input, CancellationToken.None).ConfigureAwait(false);
                    await FinalizeRunAsync(sp.GetRequiredService<WorkItemService>(), sp.GetRequiredService<OrchestrationRunStore>(),
                        accepted.ItemId, summary, null, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    LogWorkItemRunFailed(log, accepted.ItemId, ex);
                }
            }
        }, CancellationToken.None);

        return Results.Accepted($"/api/v1/work-items/{accepted.ItemId}/orchestration",
            new
            {
                workItem = WorkItemDto.From(accepted.Item),
                accepted = true,
                detail = "Run started in the background; poll the work item or GET /work-items/{id}/orchestration for progress.",
            });
    }

    /// <summary>Synchronous run used by the MCP tools: validates, runs and finalizes before returning the run summary.</summary>
    internal static async Task<IResult> RunSynchronousAsync(
        string id, OrchestrationRunRequest body, HttpContext http, WorkItemService service, IServiceProvider services,
        OrchestrationExecutionCoordinator coordinator, OrchestrationRunStore runStore,
        IConfiguration configuration, CancellationToken cancellationToken)
    {
        var (error, prepared) = await PrepareRunAsync(id, body, http, service, services, coordinator, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        using (prepared!.Lease)
        {
            var orchestrator = BuildOrchestrator(services, services.GetRequiredService<IClock>(), services.GetRequiredService<IDurableJournal>());
            var summary = await orchestrator.RunAsync(prepared.Input, cancellationToken).ConfigureAwait(false);
            return await FinalizeRunAsync(service, runStore, prepared.ItemId, summary, http, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Validation, concurrency lease and state-machine transitions that must complete before a run starts.</summary>
    internal sealed record PreparedRun(Ulid ItemId, WorkItem Item, OrchestrationInput Input, IDisposable Lease);

    private static async Task<(IResult? Error, PreparedRun? Prepared)> PrepareRunAsync(
        string id, OrchestrationRunRequest body, HttpContext http, WorkItemService service, IServiceProvider services,
        OrchestrationExecutionCoordinator coordinator, CancellationToken cancellationToken)
    {
        if (Auth.Resolve(http) is not { } actor)
        {
            return (Results.Unauthorized(), null);
        }

        if (!Auth.HasRole(http, "PlanApprover"))
        {
            return (Results.StatusCode(StatusCodes.Status403Forbidden), null);
        }

        if (!Ulid.TryParse(id, out var itemId))
        {
            return (Results.NotFound(), null);
        }

        var item = await service.GetAsync(itemId, cancellationToken).ConfigureAwait(false);
        if (item is null || !Auth.TryGetTenant(http, item.TenantId, out _))
        {
            return (Results.NotFound(), null);
        }

        var runLease = coordinator.TryAcquire(itemId.ToString());
        if (runLease is null)
        {
            return (Results.Conflict(new { error = "OrchestrationAlreadyRunning" }), null);
        }

        var etagResult = ReadExpectedVersion(http);
        if (etagResult.Error is not null)
        {
            runLease.Dispose();
            return (etagResult.Error, null);
        }

        if (item.RowVersion != etagResult.Version)
        {
            runLease.Dispose();
            return (Results.Problem(statusCode: StatusCodes.Status412PreconditionFailed, title: "ConcurrencyConflict"), null);
        }

        if (!TryBuildPlan(body, out var plan, out var requiredDeliverables, out var validation))
        {
            runLease.Dispose();
            return (validation!, null);
        }

        if (item.State is not (WorkItemState.Submitted or WorkItemState.Ready or WorkItemState.Running))
        {
            runLease.Dispose();
            return (Results.Conflict(new { error = "InvalidWorkItemState", state = item.State.ToString() }), null);
        }

        if (item.State == WorkItemState.Submitted && string.Equals(actor.Id, item.RequesterId, StringComparison.Ordinal))
        {
            runLease.Dispose();
            return (Results.StatusCode(StatusCodes.Status403Forbidden), null);
        }

        var runtime = services.GetService<IPlatformAgentRuntime>();
        if (runtime is null)
        {
            runLease.Dispose();
            return (Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "OrchestrationUnavailable",
                detail: "No IPlatformAgentRuntime has been configured for this host."), null);
        }

        var journal = services.GetRequiredService<IDurableJournal>();
        var definition = JsonSerializer.Serialize(new { body, requiredDeliverables });
        if (journal.TryGet(itemId.ToString(), "orchestration:definition", out var existingDefinition) &&
            !string.Equals(existingDefinition, definition, StringComparison.Ordinal))
        {
            runLease.Dispose();
            return (Results.Conflict(new { error = "OrchestrationDefinitionMismatch", detail = "Resume with the original plan and budget." }), null);
        }

        journal.Put(itemId.ToString(), "orchestration:definition", definition);

        if (item.State == WorkItemState.Submitted)
        {
            var intake = await service.TransitionAsync(itemId, WorkItemTrigger.AcceptIntake, item.RowVersion,
                new Actor("platform-orchestrator", ActorKind.System), null, cancellationToken).ConfigureAwait(false);
            if (!intake.IsSuccess)
            {
                runLease.Dispose();
                return (Problems.From(intake.Error!), null);
            }

            var planReview = await service.TransitionAsync(itemId, WorkItemTrigger.RequirePlanApproval, intake.Value!.RowVersion,
                new Actor("platform-orchestrator", ActorKind.System), null, cancellationToken).ConfigureAwait(false);
            if (!planReview.IsSuccess)
            {
                runLease.Dispose();
                return (Problems.From(planReview.Error!), null);
            }

            var approved = await service.TransitionAsync(itemId, WorkItemTrigger.ApprovePlan, planReview.Value!.RowVersion,
                actor, "Plan submitted and approved through the orchestration endpoint.", cancellationToken).ConfigureAwait(false);
            if (!approved.IsSuccess)
            {
                runLease.Dispose();
                return (Problems.From(approved.Error!), null);
            }

            item = approved.Value!;
        }

        if (item.State == WorkItemState.Ready)
        {
            var started = await service.TransitionAsync(itemId, WorkItemTrigger.StartOrchestration, item.RowVersion,
                new Actor("platform-orchestrator", ActorKind.System), null, cancellationToken).ConfigureAwait(false);
            if (!started.IsSuccess)
            {
                runLease.Dispose();
                return (Problems.From(started.Error!), null);
            }

            item = started.Value!;
        }

        var configuration = services.GetRequiredService<IConfiguration>();
        var clock = services.GetRequiredService<IClock>();
        var grantedScopes = configuration.GetSection("Orchestration:GrantedToolScopes").Get<ToolScope[]>() ?? [];
        var grant = new CapabilityGrant(item.Id, grantedScopes, ToClassification(item.Classification), clock.UtcNow.AddHours(1));
        var eligibleApprovers = configuration.GetSection("Orchestration:EligibleApprovers").Get<string[]>() ?? [];
        var catalog = services.GetRequiredService<AgentCatalogStore>();
        var input = new OrchestrationInput(item, plan!, grant,
            Envelope(body.MaxTokens, body.MaxCost, body.MaxToolCalls),
            eligibleApprovers, requiredDeliverables!,
            PackageBudgets: PersonaBudgetMap(catalog, body.Packages!, body.MaxTokens, body.MaxCost, body.MaxToolCalls));
        return (null, new PreparedRun(itemId, item, input, runLease));
    }

    /// <summary>Shared post-run tail used by both per-item and project orchestration: persists the run summary, applies outcome transitions and shapes the response.</summary>
    internal static async Task<IResult> FinalizeRunAsync(
        WorkItemService service, OrchestrationRunStore runStore, Ulid itemId, RunSummary summary, HttpContext? http, CancellationToken cancellationToken)
    {
        runStore.Save(itemId.ToString(), summary);

        var item = await service.GetAsync(itemId, cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "NotFound");
        }

        // A cancellation landing mid-run leaves the item in Cancelling; the run has finished, so
        // compensation is complete and the item closes out instead of stranding.
        if (item.State == WorkItemState.Cancelling)
        {
            var compensated = await service.TransitionAsync(itemId, WorkItemTrigger.CompensationComplete, item.RowVersion,
                new Actor("platform-orchestrator", ActorKind.System), "Orchestration run finished after cancellation was requested.", cancellationToken)
                .ConfigureAwait(false);
            if (!compensated.IsSuccess)
            {
                return Problems.From(compensated.Error!);
            }

            if (http is not null)
            {
                http.Response.Headers.ETag = $"\"{compensated.Value!.RowVersion}\"";
            }
            return Results.Ok(RunResponse(compensated.Value!, summary));
        }

        if (summary.Outcome == RunOutcome.Suspended)
        {
            var trigger = summary.WaitingFor?.StartsWith("approval", StringComparison.Ordinal) == true
                ? WorkItemTrigger.ProposeGatedAction
                : WorkItemTrigger.Suspend;
            var suspended = await service.TransitionAsync(itemId, trigger, item.RowVersion,
                new Actor("platform-orchestrator", ActorKind.System), summary.WaitingFor, cancellationToken).ConfigureAwait(false);
            if (!suspended.IsSuccess)
            {
                return Problems.From(suspended.Error!);
            }

            item = suspended.Value!;
        }
        else if (summary.Outcome == RunOutcome.Completed)
        {
            var output = await service.TransitionAsync(itemId, WorkItemTrigger.OutputProduced, item.RowVersion,
                new Actor("platform-orchestrator", ActorKind.System), null, cancellationToken).ConfigureAwait(false);
            if (!output.IsSuccess)
            {
                return Problems.From(output.Error!);
            }

            var acceptedForReview = await service.TransitionAsync(itemId, WorkItemTrigger.ValidationPassedNeedsAcceptance, output.Value!.RowVersion,
                new Actor("platform-orchestrator", ActorKind.System), null, cancellationToken).ConfigureAwait(false);
            if (!acceptedForReview.IsSuccess)
            {
                return Problems.From(acceptedForReview.Error!);
            }

            item = acceptedForReview.Value!;
        }
        else if (summary.Manifest is not null)
        {
            var output = await service.TransitionAsync(itemId, WorkItemTrigger.OutputProduced, item.RowVersion,
                new Actor("platform-orchestrator", ActorKind.System), null, cancellationToken).ConfigureAwait(false);
            if (!output.IsSuccess)
            {
                return Problems.From(output.Error!);
            }

            var revision = await service.TransitionAsync(itemId, WorkItemTrigger.ValidationFailedRetry, output.Value!.RowVersion,
                new Actor("platform-orchestrator", ActorKind.System), summary.Detail, cancellationToken).ConfigureAwait(false);
            if (!revision.IsSuccess)
            {
                return Problems.From(revision.Error!);
            }

            item = revision.Value!;
        }
        else
        {
            var failed = await service.TransitionAsync(itemId, WorkItemTrigger.TerminalFailure, item.RowVersion,
                new Actor("platform-orchestrator", ActorKind.System), summary.Detail, cancellationToken).ConfigureAwait(false);
            if (!failed.IsSuccess)
            {
                return Problems.From(failed.Error!);
            }

            item = failed.Value!;
        }

        if (http is not null)
        {
            http.Response.Headers.ETag = $"\"{item.RowVersion}\"";
        }
        return summary.Outcome switch
        {
            RunOutcome.Suspended => Results.Accepted($"/api/v1/work-items/{itemId}/orchestration/approval", RunResponse(item, summary)),
            RunOutcome.Failed => Results.Json(RunResponse(item, summary), statusCode: StatusCodes.Status422UnprocessableEntity),
            _ => Results.Ok(RunResponse(item, summary)),
        };
    }

    internal static async Task<IResult> GetRunAsync(
        string id, HttpContext http, WorkItemService service, OrchestrationRunStore runStore, CancellationToken cancellationToken)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "WorkRequester", "PlanApprover", "ProjectManager", "Auditor"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var item = await FindTenantItemAsync(id, http, service, cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            return Results.NotFound();
        }

        var run = runStore.Find(item.Id.ToString());
        return run is null ? Results.NotFound() : Results.Ok(RunResponse(item, run));
    }

    internal static async Task<IResult> GetDeliverableAsync(
        string id, string name, HttpContext http, WorkItemService service, OrchestrationRunStore runStore,
        IArtifactStore artifactStore, CancellationToken cancellationToken)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "WorkRequester", "PlanApprover", "ProjectManager", "Auditor"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var item = await FindTenantItemAsync(id, http, service, cancellationToken).ConfigureAwait(false);
        var run = item is null ? null : runStore.Find(item.Id.ToString());
        var deliverable = run?.Manifest?.Items.SingleOrDefault(x => string.Equals(x.Name, name, StringComparison.Ordinal));
        if (deliverable is null)
        {
            return Results.NotFound();
        }

        var content = await artifactStore.GetAsync(deliverable.Artifact, cancellationToken).ConfigureAwait(false);
        return content is null
            ? Results.Problem(statusCode: StatusCodes.Status410Gone, title: "ArtifactUnavailable",
                detail: "The in-memory artifact is no longer available.")
            : Results.File(content, deliverable.MediaType, deliverable.Name);
    }

    internal static async Task<IResult> GetApproval(
        string id, HttpContext http, WorkItemService service, IApprovalStore approvals, CancellationToken cancellationToken)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "ActionApprover", "PlanApprover", "Auditor"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var item = await FindTenantItemAsync(id, http, service, cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            return Results.NotFound();
        }

        var approval = approvals.Find(item.Id.ToString());
        return approval is null
            ? Results.NotFound()
            : Results.Ok(ToSummary(approval));
    }

    /// <summary>Every orchestrator gate approval across work items, so the approvals queue shows agent gates alongside platform approvals.</summary>
    internal static async Task<IResult> ListOrchestrationApprovalsAsync(
        HttpContext http, WorkItemService service, IApprovalStore approvals, CancellationToken cancellationToken)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "ActionApprover", "PlanApprover", "Auditor"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var results = new List<object>();
        foreach (var (instanceId, approval) in approvals.All())
        {
            if (!Ulid.TryParse(instanceId, out var itemId))
            {
                continue;
            }

            var item = await service.GetAsync(itemId, cancellationToken).ConfigureAwait(false);
            if (item is null || !Auth.TryGetTenant(http, item.TenantId, out _))
            {
                continue;
            }

            // A gate whose run already finished is not actionable; only surface pending
            // gates while their work item still waits on the decision.
            if (approval.Status == ApprovalStatus.Pending && item.State != WorkItemState.AwaitingActionApproval)
            {
                continue;
            }

            results.Add(new { instanceId, etag = $"\"{item.RowVersion}\"", approval = ToSummary(approval) });
        }

        return Results.Ok(results);
    }

    internal static async Task<IResult> ResolveApprovalAsync(
        string id, ResolveOrchestrationApprovalRequest body, HttpContext http, WorkItemService service,
        IServiceProvider services, IClock clock, CancellationToken cancellationToken)
    {
        if (Auth.Resolve(http) is not { } actor)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "ActionApprover"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (string.Equals(actor.Id, WorkItemOrchestrator.AutopilotApproverId, StringComparison.Ordinal))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var item = await FindTenantItemAsync(id, http, service, cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            return Results.NotFound();
        }

        if (item.State != WorkItemState.AwaitingActionApproval)
        {
            return Results.Conflict(new { error = "InvalidWorkItemState", state = item.State.ToString() });
        }

        var etag = ReadExpectedVersion(http);
        if (etag.Error is not null)
        {
            return etag.Error;
        }

        if (item.RowVersion != etag.Version)
        {
            return Results.Problem(statusCode: StatusCodes.Status412PreconditionFailed, title: "ConcurrencyConflict");
        }

        var approve = string.Equals(body.Decision, "Approved", StringComparison.OrdinalIgnoreCase);
        if (!approve && !string.Equals(body.Decision, "Rejected", StringComparison.OrdinalIgnoreCase))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["decision"] = ["Decision must be Approved or Rejected."] });
        }

        var runtime = services.GetService<IPlatformAgentRuntime>();
        if (runtime is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "OrchestrationUnavailable");
        }

        var orchestrator = new WorkItemOrchestrator(
            new GuardedAgentRuntime(runtime),
            services.GetRequiredService<AgentPlatform.ToolGateway.ToolGateway>(),
            services.GetRequiredService<IArtifactStore>(),
            clock,
            services.GetRequiredService<IDurableJournal>(),
            services.GetRequiredService<IApprovalStore>(),
            services.GetRequiredService<IAutopilotPolicy>());
        var result = orchestrator.Resolve(item.Id.ToString(), actor.Id, approve, body.Comment, body.ApprovalVersion);
        if (!result.IsSuccess)
        {
            return Problems.From(result.Error!);
        }

        var resumed = await service.TransitionAsync(item.Id, WorkItemTrigger.ResolveAction, item.RowVersion, actor,
            body.Decision, cancellationToken).ConfigureAwait(false);
        if (!resumed.IsSuccess)
        {
            return Problems.From(resumed.Error!);
        }

        http.Response.Headers.ETag = $"\"{resumed.Value!.RowVersion}\"";
        return Results.Ok(new { approval = ToSummary(orchestrator.GetApproval(item.Id.ToString())!), workItem = WorkItemDto.From(resumed.Value!) });
    }

    /// <summary>Re-drives a suspended run in the background so the HTTP request (and its scope) is not held for the run's duration.</summary>
    internal static async Task<IResult> ResumeAsync(
        string id, HttpContext http, WorkItemService service, IServiceProvider services,
        OrchestrationExecutionCoordinator coordinator, OrchestrationRunStore runStore,
        IConfiguration configuration, IClock clock, IServiceScopeFactory scopeFactory, CancellationToken cancellationToken)
    {
        var (error, item) = await PrepareResumeAsync(id, http, service, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        var resumed = item!;
        _ = Task.Run(async () =>
        {
            using var runScope = scopeFactory.CreateScope();
            var sp = runScope.ServiceProvider;
            var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Orchestration.WorkItemResume");
            try
            {
                await ReDriveRunAsync(resumed, sp, sp.GetRequiredService<WorkItemService>(),
                    sp.GetRequiredService<OrchestrationExecutionCoordinator>(), sp.GetRequiredService<OrchestrationRunStore>(),
                    sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<IClock>(), CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogWorkItemResumeFailed(log, resumed.Id, ex);
            }
        }, CancellationToken.None);

        return Results.Accepted($"/api/v1/work-items/{resumed.Id}/orchestration",
            new { workItem = WorkItemDto.From(resumed), accepted = true, detail = "Resume started in the background; poll the work item for progress." });
    }

    /// <summary>Synchronous resume used by the MCP tools: re-drives the run and returns the run summary.</summary>
    internal static async Task<IResult> ResumeSynchronousAsync(
        string id, HttpContext http, WorkItemService service, IServiceProvider services,
        OrchestrationExecutionCoordinator coordinator, OrchestrationRunStore runStore,
        IConfiguration configuration, IClock clock, CancellationToken cancellationToken)
    {
        var (error, item) = await PrepareResumeAsync(id, http, service, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return error;
        }

        return await ReDriveRunAsync(item!, services, service, coordinator, runStore, configuration, clock, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(IResult? Error, WorkItem? Item)> PrepareResumeAsync(
        string id, HttpContext http, WorkItemService service, CancellationToken cancellationToken)
    {
        if (Auth.Resolve(http) is not { } actor)
        {
            return (Results.Unauthorized(), null);
        }

        if (!Auth.HasRole(http, "PlanApprover"))
        {
            return (Results.StatusCode(StatusCodes.Status403Forbidden), null);
        }

        if (!Ulid.TryParse(id, out var itemId))
        {
            return (Results.NotFound(), null);
        }

        var item = await service.GetAsync(itemId, cancellationToken).ConfigureAwait(false);
        if (item is null || !Auth.TryGetTenant(http, item.TenantId, out _))
        {
            return (Results.NotFound(), null);
        }

        if (item.State is not (WorkItemState.Submitted or WorkItemState.Ready or WorkItemState.Running or WorkItemState.AwaitingActionApproval))
        {
            return (Results.Conflict(new { error = "InvalidWorkItemState", state = item.State.ToString() }), null);
        }

        return (null, item);
    }

    private static WorkItemOrchestrator BuildOrchestrator(IServiceProvider services, IClock clock, IDurableJournal journal) =>
        new(new GuardedAgentRuntime(services.GetRequiredService<IPlatformAgentRuntime>()),
            services.GetRequiredService<AgentPlatform.ToolGateway.ToolGateway>(), services.GetRequiredService<IArtifactStore>(), clock, journal,
            services.GetRequiredService<IApprovalStore>(), services.GetRequiredService<IAutopilotPolicy>(),
            services.GetRequiredService<AgentPlatform.Evidence.Domain.IEvidenceSink>());

    /// <summary>Re-drives a suspended run by replaying the journaled orchestration definition; shared by the resume endpoint and the autopilot sweep.</summary>
    private static async Task<IResult> ReDriveRunAsync(
        WorkItem item, IServiceProvider services, WorkItemService service, OrchestrationExecutionCoordinator coordinator,
        OrchestrationRunStore runStore, IConfiguration configuration, IClock clock, CancellationToken cancellationToken)
    {
        var itemId = item.Id;
        var journal = services.GetRequiredService<IDurableJournal>();
        if (!journal.TryGet(itemId.ToString(), "orchestration:definition", out var definitionJson) || string.IsNullOrWhiteSpace(definitionJson))
        {
            return Results.Conflict(new { error = "NoOrchestrationDefinition", detail = "This work item has no journaled orchestration run to resume." });
        }

        var snapshot = JsonSerializer.Deserialize<OrchestrationDefinitionSnapshot>(definitionJson, DefinitionJsonOptions);
        if (snapshot?.Body is not { } snapshotBody)
        {
            return Results.Conflict(new { error = "InvalidOrchestrationDefinition" });
        }

        if (!TryBuildPlan(snapshotBody, out var plan, out var requiredDeliverables, out var validation))
        {
            return validation ?? Results.Conflict(new { error = "InvalidOrchestrationDefinition" });
        }

        var runtime = services.GetService<IPlatformAgentRuntime>();
        if (runtime is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "OrchestrationUnavailable",
                detail: "No IPlatformAgentRuntime has been configured for this host.");
        }

        using var runLease = coordinator.TryAcquire(itemId.ToString());
        if (runLease is null)
        {
            return Results.Conflict(new { error = "OrchestrationAlreadyRunning" });
        }

        var grantedScopes = configuration.GetSection("Orchestration:GrantedToolScopes").Get<ToolScope[]>() ?? [];
        var grant = new CapabilityGrant(item.Id, grantedScopes, ToClassification(item.Classification), clock.UtcNow.AddHours(1));
        var eligibleApprovers = configuration.GetSection("Orchestration:EligibleApprovers").Get<string[]>() ?? [];
        var catalog = services.GetRequiredService<AgentCatalogStore>();
        var input = new OrchestrationInput(item, plan!, grant,
            Envelope(snapshot.Body.MaxTokens, snapshot.Body.MaxCost, snapshot.Body.MaxToolCalls),
            eligibleApprovers, requiredDeliverables!,
            PackageBudgets: PersonaBudgetMap(catalog, snapshot.Body.Packages!, snapshot.Body.MaxTokens, snapshot.Body.MaxCost, snapshot.Body.MaxToolCalls));
        var orchestrator = BuildOrchestrator(services, clock, journal);
        var summary = await orchestrator.RunAsync(input, cancellationToken).ConfigureAwait(false);
        return await FinalizeRunAsync(service, runStore, itemId, summary, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves every pending agent gate under the reserved autopilot identity, returns the items to Running and re-drives
    /// the suspended runs in the background; returns how many gates the grant swept.
    /// </summary>
    internal static async Task<int> SweepPendingGatesAsync(IServiceScopeFactory scopeFactory, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var services = scope.ServiceProvider;
        var approvals = services.GetRequiredService<IApprovalStore>();
        var service = services.GetRequiredService<WorkItemService>();
        var clock = services.GetRequiredService<IClock>();
        var journal = services.GetRequiredService<IDurableJournal>();
        var swept = 0;

        foreach (var (instanceId, approval) in approvals.All().ToArray())
        {
            if (!Ulid.TryParse(instanceId, out var itemId))
            {
                continue;
            }

            var status = approval.Status;
            if (status == ApprovalStatus.Pending)
            {
                var resolved = BuildOrchestrator(services, clock, journal)
                    .Resolve(instanceId, WorkItemOrchestrator.AutopilotApproverId, true, WorkItemOrchestrator.AutopilotAutoComment, approval.RowVersion);
                if (!resolved.IsSuccess)
                {
                    continue;
                }

                status = resolved.Value;
                swept++;
            }

            // A gate decided but whose item never left AwaitingActionApproval (failed transition, crashed re-drive)
            // is re-driven here so the grant heals it instead of stranding the item.
            if (status != ApprovalStatus.Approved)
            {
                continue;
            }

            var item = await service.GetAsync(itemId, cancellationToken).ConfigureAwait(false);
            if (item is null || item.State != WorkItemState.AwaitingActionApproval)
            {
                continue;
            }

            var resumed = await service.TransitionAsync(itemId, WorkItemTrigger.ResolveAction, item.RowVersion,
                new Actor(WorkItemOrchestrator.AutopilotApproverId, ActorKind.System), WorkItemOrchestrator.AutopilotAutoComment, cancellationToken)
                .ConfigureAwait(false);
            if (!resumed.IsSuccess)
            {
                continue;
            }

            var target = resumed.Value!;
            _ = Task.Run(async () =>
            {
                using var runScope = scopeFactory.CreateScope();
                var log = runScope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Orchestration.AutopilotSweep");
                try
                {
                    await ReDriveRunAsync(target, runScope.ServiceProvider, runScope.ServiceProvider.GetRequiredService<WorkItemService>(),
                        runScope.ServiceProvider.GetRequiredService<OrchestrationExecutionCoordinator>(), runScope.ServiceProvider.GetRequiredService<OrchestrationRunStore>(),
                        runScope.ServiceProvider.GetRequiredService<IConfiguration>(), runScope.ServiceProvider.GetRequiredService<IClock>(), CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // A failed re-drive leaves the item resumable through the resume endpoint; the toggle must not fail because of it.
                    LogSweepRedriveFailed(log, target.Id, ex);
                }
            }, CancellationToken.None);
        }

        return swept;
    }

    private static async Task<WorkItem?> FindTenantItemAsync(
        string id, HttpContext http, WorkItemService service, CancellationToken cancellationToken)
    {
        var item = Ulid.TryParse(id, out var itemId) ? await service.GetAsync(itemId, cancellationToken).ConfigureAwait(false) : null;
        return item is not null && Auth.TryGetTenant(http, item.TenantId, out _) ? item : null;
    }

    private static bool TryBuildPlan(
        OrchestrationRunRequest request, out WorkPlan? plan, out IReadOnlyList<string>? requiredDeliverables, out IResult? validation)
    {
        plan = null;
        requiredDeliverables = null;
        validation = null;
        if (request.Packages is not { Count: > 0 and <= MaxPackages } ||
            request.MaxParallelism is < 1 or > MaxParallelism ||
            request.MaxTokens is < 1 ||
            request.MaxCost is <= 0 ||
            request.MaxToolCalls is < 0)
        {
            validation = Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["request"] = ["Provide 1-50 packages and parallelism 1-8; budgets are unlimited unless set, and a set budget must be positive."],
            });
            return false;
        }

        foreach (var package in request.Packages)
        {
            if (!IsSafePackageId(package.Id) || string.IsNullOrWhiteSpace(package.Objective) || package.Objective.Length > 4_000 ||
                string.IsNullOrWhiteSpace(package.AgentProfile) || package.AgentProfile.Length > 128 ||
                package.DependsOn?.Any(x => !IsSafePackageId(x)) == true)
            {
                validation = Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["packages"] = ["Package IDs must be safe identifiers; each package needs an objective and agent profile."],
                });
                return false;
            }
        }

        try
        {
            plan = new WorkPlan(request.Packages.Select(p =>
                new WorkPackage(p.Id, p.Objective, p.AgentProfile, p.DependsOn, p.AcceptSkippedPredecessor, p.RequiresApproval)), request.MaxParallelism);
        }
        catch (ArgumentException ex)
        {
            validation = Results.ValidationProblem(new Dictionary<string, string[]> { ["packages"] = [ex.Message] });
            return false;
        }

        var deliverables = request.RequiredDeliverables ?? request.Packages.Select(p => $"{p.Id}.json").ToArray();
        if (deliverables.Count is 0 or > MaxPackages || deliverables.Any(string.IsNullOrWhiteSpace) ||
            deliverables.Distinct(StringComparer.Ordinal).Count() != deliverables.Count)
        {
            validation = Results.ValidationProblem(new Dictionary<string, string[]> { ["requiredDeliverables"] = ["Provide unique, non-empty required deliverable names."] });
            return false;
        }

        var producible = request.Packages.Select(p => $"{p.Id}.json").ToHashSet(StringComparer.Ordinal);
        if (deliverables.Any(d => !producible.Contains(d)))
        {
            validation = Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["requiredDeliverables"] = ["Only package artifacts named {packageId}.json can be required; the plan cannot produce other names."],
            });
            return false;
        }

        requiredDeliverables = deliverables;
        return true;
    }

    private static bool IsSafePackageId(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 64 &&
        char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static Classification ToClassification(DataClassification classification) => classification switch
    {
        DataClassification.Public => Classification.Public,
        DataClassification.Internal => Classification.Internal,
        DataClassification.Confidential => Classification.Confidential,
        DataClassification.Restricted => Classification.Restricted,
        _ => throw new ArgumentOutOfRangeException(nameof(classification)),
    };

    private static OrchestrationApprovalSummary ToSummary(ApprovalRequest approval) =>
        new(approval.Id.ToString(), approval.Type.ToString(), approval.ActionType, approval.TargetResource, approval.PayloadHash,
            approval.PolicyReason, approval.RequesterId, approval.EligibleApprovers, approval.ExpiresAt, approval.Status.ToString(), approval.RowVersion,
            approval.Decision is { } decision
                ? new ApprovalDecisionDto(decision.ApproverId, decision.Decision.ToString(), decision.Comment, decision.At, decision.PolicyVersion)
                : null);

    private static object RunResponse(WorkItem item, RunSummary summary) => new
    {
        workItem = WorkItemDto.From(item),
        run = summary,
        deliverables = summary.Manifest?.Items.Select(x => new
        {
            x.Name,
            x.MediaType,
            url = $"/api/v1/work-items/{item.Id}/orchestration/deliverables/{Uri.EscapeDataString(x.Name)}",
        }),
    };

    private static (long Version, IResult? Error) ReadExpectedVersion(HttpContext http)
    {
        var ifMatch = http.Request.Headers.IfMatch.FirstOrDefault()?.Trim('"');
        return long.TryParse(ifMatch, out var version)
            ? (version, null)
            : (0, Results.Problem(statusCode: StatusCodes.Status428PreconditionRequired, title: "PreconditionRequired",
                detail: "If-Match header with the current ETag is required."));
    }
}

public sealed class OrchestrationExecutionCoordinator
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public IDisposable? TryAcquire(string instanceId)
    {
        var semaphore = _locks.GetOrAdd(instanceId, static _ => new SemaphoreSlim(1, 1));
        return semaphore.Wait(0) ? new Lease(semaphore) : null;
    }

    private sealed class Lease(SemaphoreSlim semaphore) : IDisposable
    {
        private SemaphoreSlim? _semaphore = semaphore;

        public void Dispose() => Interlocked.Exchange(ref _semaphore, null)?.Release();
    }
}

public sealed class OrchestrationRunStore
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, RunSummary> _runs = new(StringComparer.Ordinal);

    public RunSummary? Find(string instanceId) => _runs.GetValueOrDefault(instanceId);

    public void Save(string instanceId, RunSummary summary) => _runs[instanceId] = summary;
}
