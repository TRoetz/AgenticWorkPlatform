using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Application;
using AgentPlatform.WorkManagement.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

public sealed record CreateProjectRequest(
    string TenantId,
    string Name,
    string Description,
    ProjectAgentConfig[] Agents,
    ProjectPlanTemplate Plan,
    long? MaxTokens = null,
    decimal? MaxCost = null,
    int? MaxToolCalls = null,
    IReadOnlyList<string>? AcceptanceCriteria = null,
    bool Autopilot = false);

public sealed record ProjectDto(
    string Id,
    string TenantId,
    string Name,
    string Description,
    ProjectAgentConfig[] Agents,
    ProjectPlanTemplate Plan,
    long? MaxTokens,
    decimal? MaxCost,
    int? MaxToolCalls,
    IReadOnlyList<string> AcceptanceCriteria,
    DateTimeOffset CreatedAt,
    bool Autopilot,
    long Version)
{
    public static ProjectDto From(Project p) => new(
        p.Id.ToString(), p.TenantId, p.Name, p.Description, [.. p.Agents], p.Plan,
        p.MaxTokens, p.MaxCost, p.MaxToolCalls, p.AcceptanceCriteria, p.CreatedAt, p.Autopilot, p.RowVersion);
}

public static class ProjectEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/projects", CreateAsync);
        api.MapGet("/projects", ListAsync);
        api.MapGet("/projects/{id}", GetAsync);
        api.MapPut("/projects/{id}", UpdateAsync);
        api.MapDelete("/projects/{id}", DeleteAsync);
    }

    internal static async Task<IResult> CreateAsync(CreateProjectRequest body, HttpContext http, ProjectService service, CancellationToken cancellationToken)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "ProjectManager"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!Auth.TryGetTenant(http, body.TenantId, out var tenantId))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var draft = ToDraft(body, tenantId ?? body.TenantId);
        if (ProjectConfigValidator.Validate(draft) is { } errors)
        {
            return Results.ValidationProblem(errors);
        }

        var result = await service.CreateAsync(draft, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return Problems.From(result.Error!);
        }

        http.Response.Headers.ETag = $"\"{result.Value!.RowVersion}\"";
        return Results.Created($"/api/v1/projects/{result.Value!.Id}", ProjectDto.From(result.Value!));
    }

    internal static async Task<IResult> ListAsync(HttpContext http, string? tenantId, ProjectService service, CancellationToken cancellationToken)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "ProjectManager", "Auditor", "WorkRequester"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!Auth.TryGetTenant(http, tenantId, out var scopedTenant))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return Results.Ok((await service.ListAsync(scopedTenant, cancellationToken).ConfigureAwait(false)).Select(ProjectDto.From));
    }

    internal static async Task<IResult> GetAsync(string id, HttpContext http, ProjectService service, CancellationToken cancellationToken)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "ProjectManager", "Auditor", "WorkRequester"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var project = Ulid.TryParse(id, out var uid) ? await service.GetAsync(uid, cancellationToken).ConfigureAwait(false) : null;
        if (project is null || !Auth.TryGetTenant(http, project.TenantId, out _))
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "NotFound");
        }

        http.Response.Headers.ETag = $"\"{project.RowVersion}\"";
        return Results.Ok(ProjectDto.From(project));
    }

    internal static async Task<IResult> UpdateAsync(string id, CreateProjectRequest body, HttpContext http, ProjectService service, CancellationToken cancellationToken)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "ProjectManager"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var etag = ReadExpectedVersion(http);
        if (etag.Error is not null)
        {
            return etag.Error;
        }

        var project = Ulid.TryParse(id, out var uid) ? await service.GetAsync(uid, cancellationToken).ConfigureAwait(false) : null;
        if (project is null || !Auth.TryGetTenant(http, project.TenantId, out _))
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "NotFound");
        }

        // Tenant is immutable on update; the stored value wins over any body value.
        var draft = ToDraft(body, project.TenantId);
        if (ProjectConfigValidator.Validate(draft) is { } errors)
        {
            return Results.ValidationProblem(errors);
        }

        var result = await service.UpdateAsync(uid, draft, etag.Version, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return Problems.From(result.Error!);
        }

        http.Response.Headers.ETag = $"\"{result.Value!.RowVersion}\"";
        return Results.Ok(ProjectDto.From(result.Value!));
    }

    /// <summary>Deletes a project and cascades its work items and pending approval gates; refuses while a run is in flight.</summary>
    internal static async Task<IResult> DeleteAsync(string id, HttpContext http, ProjectService service, CancellationToken cancellationToken)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "ProjectManager"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var project = Ulid.TryParse(id, out var uid) ? await service.GetAsync(uid, cancellationToken).ConfigureAwait(false) : null;
        if (project is null || !Auth.TryGetTenant(http, project.TenantId, out _))
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "NotFound");
        }

        var deleted = await service.DeleteAsync(uid, cancellationToken).ConfigureAwait(false);
        if (!deleted.IsSuccess)
        {
            return deleted.Error!.Code switch
            {
                "OrchestrationInProgress" => Results.Conflict(new { error = deleted.Error.Code, detail = deleted.Error.Message }),
                _ => Problems.From(deleted.Error),
            };
        }

        return Results.Ok(new { id, deletedWorkItems = deleted.Value });
    }

    private static ProjectDraft ToDraft(CreateProjectRequest body, string tenantId) => new(
        tenantId, body.Name, body.Description ?? string.Empty, body.Agents ?? [],
        body.Plan ?? new ProjectPlanTemplate([]), body.MaxTokens, body.MaxCost, body.MaxToolCalls, body.AcceptanceCriteria, body.Autopilot);

    private static (long Version, IResult? Error) ReadExpectedVersion(HttpContext http)
    {
        var ifMatch = http.Request.Headers.IfMatch.FirstOrDefault()?.Trim('"');
        return long.TryParse(ifMatch, out var version)
            ? (version, null)
            : (0, Results.Problem(statusCode: StatusCodes.Status428PreconditionRequired, title: "PreconditionRequired",
                detail: "If-Match header with the current ETag is required."));
    }
}