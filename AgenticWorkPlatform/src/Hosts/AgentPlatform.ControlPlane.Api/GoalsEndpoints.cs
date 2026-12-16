using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Application;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Project goals: what a project is trying to accomplish. The autopilot goal driver turns open goals into
/// governed work; these endpoints are how humans set and inspect them. Tenant access is derived from the
/// goal's project: the caller must match the project's tenant.
/// </summary>
public static class GoalsEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/projects/{projectId}/goals", ListAsync);
        api.MapPost("/projects/{projectId}/goals", CreateAsync);
        api.MapPut("/goals/{goalId}", UpdateAsync);
        api.MapDelete("/goals/{goalId}", DeleteAsync);
        api.MapPost("/projects/{projectId}/goals/{goalId}/run", RunAsync);
    }

    internal static async Task<IResult> ListAsync(string projectId, HttpContext http, GoalStore goals, ProjectService projects)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }
        if (!Ulid.TryParse(projectId, out var projectUid))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "ValidationError", detail: "projectId must be a ULID.");
        }
        var project = await projects.GetAsync(projectUid, http.RequestAborted).ConfigureAwait(false);
        if (project is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "NotFound", detail: "Project not found.");
        }
        if (!Auth.TryGetTenant(http, project.TenantId, out _))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        return Results.Ok(goals.All().Where(g => g.ProjectId == projectId));
    }

    internal static async Task<IResult> CreateAsync(string projectId, HttpContext http, GoalStore goals, ProjectService projects, CreateGoalRequest body)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }
        if (!Auth.HasRole(http, "ProjectManager"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        if (string.IsNullOrWhiteSpace(body.Title))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["title"] = ["A goal title is required."] });
        }
        if (!Ulid.TryParse(projectId, out var projectUid))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "ValidationError", detail: "projectId must be a ULID.");
        }
        var project = await projects.GetAsync(projectUid, http.RequestAborted).ConfigureAwait(false);
        if (project is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "NotFound", detail: "Project not found.");
        }
        if (!Auth.TryGetTenant(http, project.TenantId, out _))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        return Results.Ok(goals.Add(projectId, body.Title, body.Description, body.SuccessCriteria));
    }

    internal static async Task<IResult> UpdateAsync(string goalId, HttpContext http, GoalStore goals, ProjectService projects, UpdateGoalRequest body)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }
        if (!Auth.HasRole(http, "ProjectManager"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        var goal = goals.Get(goalId);
        if (goal is null)
        {
            return Results.NotFound();
        }
        if (!Ulid.TryParse(goal.ProjectId, out var projectUid))
        {
            return Results.NotFound();
        }
        var project = await projects.GetAsync(projectUid, http.RequestAborted).ConfigureAwait(false);
        if (project is null)
        {
            return Results.NotFound();
        }
        if (!Auth.TryGetTenant(http, project.TenantId, out _))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        var updated = goals.Update(goalId, g => g with
        {
            Title = body.Title?.Trim() is { Length: > 0 } title ? title : g.Title,
            Description = body.Description?.Trim() ?? g.Description,
            SuccessCriteria = body.SuccessCriteria is not null ? [.. body.SuccessCriteria.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim())] : g.SuccessCriteria,
            // Editing the criteria reopens the goal so the driver runs the new shape.
            Status = body.Status ?? (body.SuccessCriteria is not null ? GoalStatus.Active : g.Status),
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        return updated is null ? Results.NotFound() : Results.Ok(updated);
    }

    internal static async Task<IResult> DeleteAsync(string goalId, HttpContext http, GoalStore goals, ProjectService projects)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }
        if (!Auth.HasRole(http, "ProjectManager"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        var goal = goals.Get(goalId);
        if (goal is null)
        {
            return Results.NotFound();
        }
        if (!Ulid.TryParse(goal.ProjectId, out var projectUid))
        {
            return Results.NotFound();
        }
        var project = await projects.GetAsync(projectUid, http.RequestAborted).ConfigureAwait(false);
        if (project is null)
        {
            return Results.NotFound();
        }
        if (!Auth.TryGetTenant(http, project.TenantId, out _))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        return goals.Remove(goalId) ? Results.NoContent() : Results.NotFound();
    }

    /// <summary>Runs one goal now instead of waiting for the driver tick; useful right after saving criteria.</summary>
    internal static async Task<IResult> RunAsync(string goalId, HttpContext http, GoalStore goals, ProjectService projects, CancellationToken cancellationToken)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }
        if (!Auth.HasRole(http, "PlanApprover"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        var goal = goals.Get(goalId);
        if (goal is null)
        {
            return Results.NotFound();
        }
        if (!Ulid.TryParse(goal.ProjectId, out var projectUid))
        {
            return Results.NotFound();
        }
        var project = await projects.GetAsync(projectUid, cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            return Results.NotFound();
        }
        if (!Auth.TryGetTenant(http, project.TenantId, out _))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        try
        {
            return Results.Ok(await http.RequestServices.GetRequiredService<GoalDriver>().RunGoalAsync(goalId, cancellationToken).ConfigureAwait(false));
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "GoalRunConflict", detail: ex.Message);
        }
    }
}