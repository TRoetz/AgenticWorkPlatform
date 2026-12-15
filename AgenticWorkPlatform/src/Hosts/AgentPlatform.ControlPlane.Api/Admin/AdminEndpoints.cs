using AgentPlatform.ControlPlane.Api.Admin;
using AgentPlatform.ControlPlane.Api.AgentCatalog;
using AgentCatalogEntry = AgentPlatform.ControlPlane.Api.AgentCatalog.AgentCatalogEntry;
using Microsoft.AspNetCore.Routing;

/// <summary>
/// Administration surface: the platform-wide default AI connection shared by all agents, plus
/// per-agent effective connection inspection. Per-agent overrides are edited through the agent
/// catalog endpoints (PUT /agents/definitions/{key}); this group manages the default they fall
/// back to. API keys are never stored or returned — only the environment variable that holds them.
/// </summary>
internal static class AdminEndpoints
{
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/admin/ai-connection", GetAsync);
        api.MapPut("/admin/ai-connection", PutAsync);
        api.MapGet("/admin/agents/{key}/ai-connection", GetForAgentAsync);
        api.MapGet("/admin/edition", GetEditionAsync);
        api.MapPut("/admin/edition", PutEditionAsync);
    }

    internal static IResult GetEditionAsync(HttpContext http, EditionStore store, Microsoft.Extensions.Options.IOptions<AgentPlatform.ControlPlane.Api.Auth.WindshiftOptions> windshift)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        return Results.Ok(store.Status() with { IdentityBridgeActive = windshift.Value.IsWindshift });
    }

    internal static IResult PutEditionAsync(HttpContext http, EditionUpdateRequest body, EditionStore store, Microsoft.Extensions.Options.IOptions<AgentPlatform.ControlPlane.Api.Auth.WindshiftOptions> windshift)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "ProjectManager"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        try
        {
            store.Update(body);
        }
        catch (ArgumentException e)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "ValidationError", detail: e.Message);
        }

        // Push the stored edition into the live identity-bridge options so the switch takes effect now.
        store.ApplyTo(windshift.Value);
        return Results.Ok(store.Status() with { IdentityBridgeActive = windshift.Value.IsWindshift });
    }

    internal static IResult GetAsync(HttpContext http, AiConnectionStore store)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        var settings = store.Get();
        return Results.Ok(new
        {
            endpoint = settings.Endpoint,
            model = settings.Model,
            apiKeyEnvironmentVariable = settings.ApiKeyEnvironmentVariable,
            timeoutSeconds = settings.TimeoutSeconds,
            keyConfigured = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(settings.ApiKeyEnvironmentVariable)),
        });
    }

    internal static IResult PutAsync(HttpContext http, AiConnectionUpdateRequest body, AiConnectionStore store)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "ProjectManager"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (body.TimeoutSeconds is <= 0)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "ValidationError",
                detail: "timeoutSeconds must be positive.");
        }

        var settings = store.Update(body);
        return Results.Ok(new
        {
            endpoint = settings.Endpoint,
            model = settings.Model,
            apiKeyEnvironmentVariable = settings.ApiKeyEnvironmentVariable,
            timeoutSeconds = settings.TimeoutSeconds,
            keyConfigured = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(settings.ApiKeyEnvironmentVariable)),
        });
    }

    internal static IResult GetForAgentAsync(string key, HttpContext http, AiConnectionStore store, AgentCatalogStore catalog)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        var entry = catalog.Get(key);
        var connection = store.ResolveFor(entry);
        return Results.Ok(new
        {
            agentKey = entry?.Key ?? AgentCatalogStore.NormalizeKey(key),
            inCatalog = entry is not null,
            endpoint = connection.Endpoint,
            model = connection.Model,
            apiKeyEnvironmentVariable = connection.ApiKeyEnvironmentVariable,
            keyConfigured = connection.KeyConfigured,
            endpointOverridden = connection.EndpointOverridden,
            modelOverridden = connection.ModelOverridden,
            keyVariableOverridden = connection.KeyVariableOverridden,
        });
    }
}