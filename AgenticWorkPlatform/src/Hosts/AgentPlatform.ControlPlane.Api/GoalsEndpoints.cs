using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Project goals: what a project is trying to accomplish. The autopilot goal driver turns open goals into
/// governed work; these endpoints are how humans set and inspect them.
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

    internal static IResult ListAsync(string projectId, HttpContext http, GoalStore goals)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }
        return Results.Ok(goals.All().Where(g => g.ProjectId == projectId));
    }

    internal static IResult CreateAsync(string projectId, HttpContext http, GoalStore goals, CreateGoalRequest body)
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
        return Results.Ok(goals.Add(projectId, body.Title, body.Description, body.SuccessCriteria));
    }

    internal static IResult UpdateAsync(string goalId, HttpContext http, GoalStore goals, UpdateGoalRequest body)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }
        if (!Auth.HasRole(http, "ProjectManager"))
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

    internal static IResult DeleteAsync(string goalId, HttpContext http, GoalStore goals)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }
        if (!Auth.HasRole(http, "ProjectManager"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        return goals.Remove(goalId) ? Results.NoContent() : Results.NotFound();
    }

    /// <summary>Runs one goal now instead of waiting for the driver tick; useful right after saving criteria.</summary>
    internal static async Task<IResult> RunAsync(string goalId, HttpContext http, CancellationToken cancellationToken)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }
        if (!Auth.HasRole(http, "PlanApprover"))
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