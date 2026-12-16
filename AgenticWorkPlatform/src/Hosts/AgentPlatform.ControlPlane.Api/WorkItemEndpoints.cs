using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Application;
using AgentPlatform.WorkManagement.Domain;

/// <summary>
/// Work-item REST handlers. Extracted from the inline lambdas in Program.cs so the MCP tool surface
/// (McpTools/WorkItemTools.cs) can invoke the exact same authorization, tenant scoping, and
/// concurrency logic as the REST endpoints.
/// </summary>
internal static class WorkItemEndpoints
{
    public static async Task<IResult> CreateAsync(CreateWorkItemRequest body, HttpContext http, WorkItemService svc, CancellationToken ct)
    {
        var actor = Auth.Resolve(http);
        if (actor is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "WorkRequester"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!Auth.TryGetTenant(http, body.TenantId, out var tenantId))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        Ulid? projectId = null;
        if (body.ProjectId is not null)
        {
            if (!Ulid.TryParse(body.ProjectId, out var parsedProjectId))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["projectId"] = ["Project ID must be a ULID."] });
            }

            projectId = parsedProjectId;
        }

        var draft = new WorkItemDraft(tenantId ?? body.TenantId, body.Title, body.Objective, body.ExpectedOutcome, body.AcceptanceCriteria ?? [], actor.Id,
            body.Risk, body.Classification, projectId, body.Scope, body.Exclusions, body.Deadline, body.SourceSystemId);
        var result = await svc.CreateAsync(draft, http.Request.Headers["Idempotency-Key"].FirstOrDefault(), ct);
        if (!result.IsSuccess)
        {
            return Problems.From(result.Error!);
        }

        http.Response.Headers.ETag = EndpointHelpers.Etag(result.Value!);
        return Results.Created($"/api/v1/work-items/{result.Value!.Id}", WorkItemDto.From(result.Value!));
    }

    public static async Task<IResult> ListAsync(string? tenantId, HttpContext http, WorkItemService svc, CancellationToken ct)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "WorkRequester", "Auditor", "ProjectManager"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!Auth.TryGetTenant(http, tenantId, out var scopedTenant))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return Results.Ok((await svc.ListAsync(scopedTenant, ct)).Select(WorkItemDto.From));
    }

    public static async Task<IResult> GetAsync(string id, HttpContext http, WorkItemService svc, CancellationToken ct)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "WorkRequester", "Auditor", "ProjectManager"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var item = Ulid.TryParse(id, out var uid) ? await svc.GetAsync(uid, ct) : null;
        if (item is null || !Auth.TryGetTenant(http, item.TenantId, out _))
        {
            return Results.Problem(statusCode: 404, title: "NotFound");
        }

        http.Response.Headers.ETag = EndpointHelpers.Etag(item);
        return Results.Ok(WorkItemDto.From(item));
    }

    public static async Task<IResult> TimelineAsync(string id, HttpContext http, WorkItemService svc, CancellationToken ct)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "WorkRequester", "Auditor", "ProjectManager"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var item = Ulid.TryParse(id, out var uid) ? await svc.GetAsync(uid, ct) : null;
        return item is not null && Auth.TryGetTenant(http, item.TenantId, out _)
            ? Results.Ok(await svc.TimelineAsync(uid, ct))
            : Results.Problem(statusCode: 404, title: "NotFound");
    }

    public static async Task<IResult> SubmitAsync(string id, HttpContext http, WorkItemService svc, CancellationToken ct)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "WorkRequester"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return await EndpointHelpers.Act(id, http, svc, (uid, version, actor) => svc.SubmitAsync(uid, version, actor, ct));
    }

    public static async Task<IResult> CancelAsync(string id, CancelRequest? body, HttpContext http, WorkItemService svc, CancellationToken ct)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "WorkRequester"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return await EndpointHelpers.Act(id, http, svc, (uid, version, actor) => svc.CancelAsync(uid, version, actor, body?.Reason, ct));
    }

    public static async Task<IResult> ResubmitAsync(string id, HttpContext http, WorkItemService svc, CancellationToken ct)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "WorkRequester"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return await EndpointHelpers.Act(id, http, svc, (uid, version, actor) => svc.TransitionAsync(uid, WorkItemTrigger.Resubmit, version, actor, null, ct));
    }

    public static async Task<IResult> AttachProjectAsync(string id, AttachProjectRequest body, HttpContext http, WorkItemService svc, ProjectService projects, CancellationToken ct)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "ProjectManager"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return await EndpointHelpers.Act(id, http, svc, async (uid, version, _) =>
        {
            if (!Ulid.TryParse(body.ProjectId, out var projectId))
            {
                return Result.Failure<WorkItem>("InvalidInput", "ProjectId must be a ULID.");
            }

            var project = await projects.GetAsync(projectId, ct).ConfigureAwait(false);
            var item = await svc.GetAsync(uid, ct).ConfigureAwait(false);
            if (project is null || item is null || item.TenantId != project.TenantId)
            {
                return Result.Failure<WorkItem>("NotFound", "Project not found.");
            }

            return await svc.AttachProjectAsync(uid, projectId, version, ct).ConfigureAwait(false);
        });
    }
}