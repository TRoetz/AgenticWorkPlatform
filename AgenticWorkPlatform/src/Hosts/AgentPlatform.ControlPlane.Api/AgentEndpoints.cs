using AgentPlatform.ControlPlane.Api.AgentCatalog;

/// <summary>
/// REST surface for the agent role catalog. Crew syncs its roles through the
/// sync_agents MCP tool; these endpoints exist for listing (GET) and manual
/// configuration (PUT/DELETE) of the same catalog.
/// </summary>
internal static class AgentEndpoints
{
    internal static IResult ListAsync(HttpContext http, AgentCatalogStore store)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }
        if (!Auth.HasRole(http, "ProjectManager", "Auditor", "WorkRequester"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        return Results.Ok(store.Entries());
    }

    internal static IResult UpsertAsync(string key, AgentCatalogUpsertRequest body, HttpContext http, AgentCatalogStore store)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }
        if (!Auth.HasRole(http, "ProjectManager"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        if (body is null || string.IsNullOrWhiteSpace(body.Name) || string.IsNullOrWhiteSpace(body.SystemPrompt))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "ValidationError",
                detail: "name and systemPrompt are required.");
        }
        try
        {
            return Results.Ok(store.Upsert(key, body, "api"));
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "ValidationError", detail: ex.Message);
        }
    }

    internal static IResult DeleteAsync(string key, HttpContext http, AgentCatalogStore store)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }
        if (!Auth.HasRole(http, "ProjectManager"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        return store.Delete(key)
            ? Results.Ok(new { deleted = true, key = AgentCatalogStore.NormalizeKey(key) })
            : Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "NotFound",
                detail: $"Agent '{key}' is not in the catalog.");
    }
}