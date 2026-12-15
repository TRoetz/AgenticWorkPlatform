using AgentPlatform.SharedKernel;
using Microsoft.AspNetCore.Routing;

namespace AgentPlatform.ControlPlane.Api.Planning;

/// <summary>
/// The planning REST surface (PLANNING-CONTRACT.md §2) on the /api/v1 group: sessions, turns,
/// image attachments, finalize artifacts. Development dev headers work like every other API here.
/// </summary>
public static class PlanningEndpoints
{
    private const string ValidationTitle = "Validation";

    public static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/planning/sessions", (CreatePlanningSessionRequest body, HttpContext http, PlanningSessionService service, CancellationToken ct) =>
            CreateAsync(body, http, service, ct));

        api.MapGet("/planning/sessions", (HttpContext http, PlanningSessionService service) =>
            ListAsync(http, service));

        api.MapGet("/planning/sessions/{id}", (string id, HttpContext http, PlanningSessionService service) =>
            GetAsync(id, http, service));

        api.MapGet("/planning/project-options", (HttpContext http, EditionPlanningProjectSource projects, CancellationToken ct) =>
            ProjectOptionsAsync(http, projects, ct));

        api.MapPut("/planning/sessions/{id}/project", (string id, UpdatePlanningSessionProjectRequest body, HttpContext http, PlanningSessionService service, CancellationToken ct) =>
            SetProjectAsync(id, body, http, service, ct));

        api.MapPost("/planning/sessions/{id}/turn", (string id, PlanningTurnRequest body, HttpContext http, PlanningSessionService service, CancellationToken ct) =>
            TurnAsync(id, body, http, service, ct));

        api.MapPost("/planning/sessions/{id}/attachments", (string id, HttpContext http, PlanningSessionService service, CancellationToken ct) =>
            UploadAsync(id, http, service, ct));

        api.MapGet("/planning/sessions/{id}/attachments/{name}", (string id, string name, HttpContext http, PlanningSessionService service) =>
            DownloadAttachmentAsync(id, name, http, service));

        api.MapPost("/planning/sessions/{id}/finalize", (string id, HttpContext http, PlanningSessionService service, CancellationToken ct) =>
            FinalizeAsync(id, http, service, ct));

        api.MapGet("/planning/sessions/{id}/artifacts", (string id, HttpContext http, PlanningSessionService service) =>
            ListArtifactsAsync(id, http, service));

        api.MapGet("/planning/sessions/{id}/artifacts/{name}", (string id, string name, HttpContext http, PlanningSessionService service) =>
            DownloadArtifactAsync(id, name, http, service));
    }

    private static async Task<IResult> CreateAsync(CreatePlanningSessionRequest body, HttpContext http, PlanningSessionService service, CancellationToken ct)
    {
        if (global::Auth.Resolve(http) is null || !TryTenant(http, out var tenantId))
        {
            return UnauthorizedOrForbidden(http);
        }

        var result = await service.CreateAsync(tenantId, body.Title, body.Detail, body.ProblemStatement, body.ProjectId, body.ProjectSource, ct).ConfigureAwait(false);
        return result.IsSuccess
            ? Results.Created($"/api/v1/planning/sessions/{result.Value!.Id}", result.Value)
            : Problems.From(result.Error!);
    }

    private static IResult ListAsync(HttpContext http, PlanningSessionService service)
    {
        if (global::Auth.Resolve(http) is null || !TryTenant(http, out var tenantId))
        {
            return UnauthorizedOrForbidden(http);
        }

        return Results.Ok(service.List(tenantId));
    }

    private static IResult GetAsync(string id, HttpContext http, PlanningSessionService service)
    {
        if (global::Auth.Resolve(http) is null || !TryTenant(http, out var tenantId))
        {
            return UnauthorizedOrForbidden(http);
        }

        var result = service.Get(id, tenantId);
        return result.IsSuccess ? Results.Ok(result.Value) : Problems.From(result.Error!);
    }

    private static async Task<IResult> TurnAsync(string id, PlanningTurnRequest body, HttpContext http, PlanningSessionService service, CancellationToken ct)
    {
        if (global::Auth.Resolve(http) is null || !TryTenant(http, out var tenantId))
        {
            return UnauthorizedOrForbidden(http);
        }

        var result = await service.TurnAsync(id, tenantId, body.Op, body.ItemId, body.Text, body.ProposalId, ct).ConfigureAwait(false);
        return result.IsSuccess ? Results.Ok(result.Value) : Problems.From(result.Error!);
    }

    /// <summary>
    /// Multipart upload (PLANNING-CONTRACT.md §5): a 'file' part plus an optional 'caption' field.
    /// The stream is read against the 10 MiB ceiling so an oversized part is rejected before it is buffered.
    /// </summary>
    private static async Task<IResult> UploadAsync(string id, HttpContext http, PlanningSessionService service, CancellationToken ct)
    {
        if (global::Auth.Resolve(http) is null || !TryTenant(http, out var tenantId))
        {
            return UnauthorizedOrForbidden(http);
        }

        if (!http.Request.HasFormContentType)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["file"] = ["A multipart/form-data request with a 'file' part is required."],
            });
        }

        var form = await http.Request.ReadFormAsync(ct).ConfigureAwait(false);
        var file = form.Files["file"];
        if (file is null)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["file"] = ["A 'file' part is required."],
            });
        }

        if (file.Length > PlanningSessionService.MaxAttachmentBytes)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: ValidationTitle,
                detail: $"Attachments are limited to {PlanningSessionService.MaxAttachmentBytes / (1024 * 1024)} MiB each.");
        }

        await using var buffer = new MemoryStream();
        await using var source = file.OpenReadStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > PlanningSessionService.MaxAttachmentBytes)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: ValidationTitle,
                    detail: $"Attachments are limited to {PlanningSessionService.MaxAttachmentBytes / (1024 * 1024)} MiB each.");
            }
        }

        var caption = form["caption"].FirstOrDefault();
        var result = service.AddAttachment(id, tenantId, file.FileName, file.ContentType, caption, buffer.ToArray());
        return result.IsSuccess
            ? Results.Created($"/api/v1/planning/sessions/{id}/attachments/{Uri.EscapeDataString(result.Value!.Name)}", result.Value)
            : Problems.From(result.Error!);
    }

    private static IResult DownloadAttachmentAsync(string id, string name, HttpContext http, PlanningSessionService service)
    {
        if (global::Auth.Resolve(http) is null || !TryTenant(http, out var tenantId))
        {
            return UnauthorizedOrForbidden(http);
        }

        var result = service.GetAttachment(id, tenantId, name);
        return result.IsSuccess
            ? Results.File(result.Value.Content, result.Value.Attachment.MediaType, fileDownloadName: result.Value.Attachment.Name)
            : Problems.From(result.Error!);
    }

    private static async Task<IResult> FinalizeAsync(string id, HttpContext http, PlanningSessionService service, CancellationToken ct)
    {
        if (global::Auth.Resolve(http) is null || !TryTenant(http, out var tenantId))
        {
            return UnauthorizedOrForbidden(http);
        }

        var result = await service.FinalizeAsync(id, tenantId, ct).ConfigureAwait(false);
        return result.IsSuccess ? Results.Ok(result.Value) : Problems.From(result.Error!);
    }

    private static IResult ListArtifactsAsync(string id, HttpContext http, PlanningSessionService service)
    {
        if (global::Auth.Resolve(http) is null || !TryTenant(http, out var tenantId))
        {
            return UnauthorizedOrForbidden(http);
        }

        var result = service.Get(id, tenantId);
        return result.IsSuccess ? Results.Ok(result.Value!.Artifacts) : Problems.From(result.Error!);
    }

    private static IResult DownloadArtifactAsync(string id, string name, HttpContext http, PlanningSessionService service)
    {
        if (global::Auth.Resolve(http) is null || !TryTenant(http, out var tenantId))
        {
            return UnauthorizedOrForbidden(http);
        }

        var result = service.GetArtifact(id, tenantId, name);
        return result.IsSuccess
            ? Results.File(result.Value.Content, result.Value.Artifact.MediaType, fileDownloadName: result.Value.Artifact.Name)
            : Problems.From(result.Error!);
    }

    private static async Task<IResult> ProjectOptionsAsync(HttpContext http, EditionPlanningProjectSource projects, CancellationToken ct)
    {
        if (global::Auth.Resolve(http) is null || !TryTenant(http, out var tenantId))
        {
            return UnauthorizedOrForbidden(http);
        }

        return Results.Ok(await projects.OptionsAsync(tenantId, ct).ConfigureAwait(false));
    }

    private static async Task<IResult> SetProjectAsync(string id, UpdatePlanningSessionProjectRequest body, HttpContext http, PlanningSessionService service, CancellationToken ct)
    {
        if (global::Auth.Resolve(http) is null || !TryTenant(http, out var tenantId))
        {
            return UnauthorizedOrForbidden(http);
        }

        var result = await service.SetProjectAsync(id, tenantId, body.ProjectId, body.ProjectSource, ct).ConfigureAwait(false);
        return result.IsSuccess ? Results.Ok(result.Value) : Problems.From(result.Error!);
    }

    private static IResult UnauthorizedOrForbidden(HttpContext http) =>
        global::Auth.Resolve(http) is null ? Results.Unauthorized() : Results.StatusCode(StatusCodes.Status403Forbidden);

    private static bool TryTenant(HttpContext http, out string tenantId)
    {
        if (global::Auth.TryGetTenant(http, null, out var resolved))
        {
            tenantId = resolved ?? "dev";
            return true;
        }

        tenantId = string.Empty;
        return false;
    }
}
