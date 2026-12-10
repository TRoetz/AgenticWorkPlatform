using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Application;
using AgentPlatform.WorkManagement.Domain;

/// <summary>Shared minimal-API helpers reused by REST handlers and the MCP tool surface.</summary>
internal static class EndpointHelpers
{
    public static string Etag(WorkItem item) => $"\"{item.RowVersion}\"";

    public static async Task<IResult> Act(
        string id, HttpContext http, WorkItemService service, Func<Ulid, long, Actor, Task<Result<WorkItem>>> action)
    {
        var actor = Auth.Resolve(http);
        if (actor is null)
        {
            return Results.Unauthorized();
        }

        if (!Ulid.TryParse(id, out var uid))
        {
            return Results.Problem(statusCode: 404, title: "NotFound");
        }

        var current = await service.GetAsync(uid, http.RequestAborted);
        if (current is null || !Auth.TryGetTenant(http, current.TenantId, out _))
        {
            return Results.Problem(statusCode: 404, title: "NotFound");
        }

        var ifMatch = http.Request.Headers.IfMatch.FirstOrDefault()?.Trim('"');
        if (!long.TryParse(ifMatch, out var version))
        {
            return Results.Problem(statusCode: 428, title: "PreconditionRequired", detail: "If-Match header with the current ETag is required.");
        }

        var result = await action(uid, version, actor);
        if (!result.IsSuccess)
        {
            return Problems.From(result.Error!);
        }

        http.Response.Headers.ETag = Etag(result.Value!);
        return Results.Ok(WorkItemDto.From(result.Value!));
    }
}