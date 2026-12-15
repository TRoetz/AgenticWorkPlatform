using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentPlatform.Evidence.Domain;
using AgentPlatform.Governance.Domain;
using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Application;
using AgentPlatform.WorkManagement.Domain;
using Microsoft.AspNetCore.Routing;

public sealed record ApprovalSummary(
    string Id, string Type, string RequesterId, string ActionType, string TargetResource, string PayloadHash,
    IReadOnlyCollection<string> EligibleApprovers, DateTimeOffset ExpiresAt, string Status, string? Decision, long Version);

public sealed record AgentCatalogEntry(string Id, string Name, string Description, string Version, string Owner, string Status, DateTimeOffset UpdatedAt);

public sealed record EvidenceSummary(
    string Id, string Type, string SourceRef, string ContentHash, string? Locator, DateTimeOffset CapturedAt,
    string MediaType, string ArtifactUri, long Length);

public sealed class PlatformFeatureStore : IEvidenceSink
{
    private readonly ConcurrentDictionary<string, (ApprovalRequest Approval, string TenantId)> _approvals = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AgentCatalogEntry> _agents = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (EvidenceRecord Record, ArtifactRef? Artifact, string? MediaType, string TenantId)> _evidence = new(StringComparer.Ordinal);
    private readonly IArtifactStore _artifacts;
    private readonly string _approvalsFile;
    private readonly string _evidenceFile;
    private readonly object _gate = new();

    public PlatformFeatureStore(string dataDirectory, IArtifactStore artifacts)
    {
        _artifacts = artifacts;
        Directory.CreateDirectory(dataDirectory);
        _approvalsFile = Path.Combine(dataDirectory, "approvals.json");
        _evidenceFile = Path.Combine(dataDirectory, "evidence.json");
        Load();
    }

    public IEnumerable<ApprovalRequest> ApprovalsFor(string tenantId) =>
        _approvals.Values.Where(x => x.TenantId == tenantId).Select(x => x.Approval);

    public ApprovalRequest? FindApproval(string id, string tenantId) =>
        _approvals.TryGetValue(id, out var item) && item.TenantId == tenantId ? item.Approval : null;

    public void AddApproval(ApprovalRequest approval, string tenantId)
    {
        _approvals.TryAdd(approval.Id.ToString(), (approval, tenantId));
        SaveApprovals();
    }

    /// <summary>Persists in-place mutations (resolve) made to an already-stored approval.</summary>
    public void PersistApproval(ApprovalRequest approval) => SaveApprovals();

    public IEnumerable<AgentCatalogEntry> Agents => _agents.Values.OrderBy(x => x.Name, StringComparer.Ordinal);

    public AgentCatalogEntry? FindAgent(string id) => _agents.GetValueOrDefault(id);

    public void SaveAgent(AgentCatalogEntry entry) => _agents[entry.Id] = entry;

    public IEnumerable<EvidenceSummary> EvidenceFor(string tenantId) =>
        _evidence.Values.Where(x => x.TenantId == tenantId).Select(x => new EvidenceSummary(x.Record.EvidenceId, x.Record.Type.ToString(), x.Record.SourceRef,
            x.Record.ContentHash, x.Record.Locator, x.Record.CapturedAt, x.MediaType ?? string.Empty, x.Artifact?.Uri ?? string.Empty, x.Artifact?.Length ?? 0));

    public async Task<EvidenceSummary> AddEvidenceAsync(
        string tenantId, string name, string mediaType, string sourceRef, string? locator, byte[] content, IClock clock, CancellationToken ct)
    {
        var artifact = await _artifacts.PutAsync(name, content, ct).ConfigureAwait(false);
        var record = new EvidenceRecord(Ulid.New(clock.UtcNow).ToString(), EvidenceType.SourceDocument, sourceRef,
            ContentHash.Sha256(content), locator, clock.UtcNow);
        _evidence[record.EvidenceId] = (record, artifact, mediaType, tenantId);
        SaveEvidence();
        return new EvidenceSummary(record.EvidenceId, record.Type.ToString(), record.SourceRef, record.ContentHash, record.Locator,
            record.CapturedAt, mediaType, artifact.Uri, artifact.Length);
    }

    public async Task<byte[]?> GetEvidenceAsync(string id, string tenantId, CancellationToken ct) =>
        _evidence.TryGetValue(id, out var item) && item.TenantId == tenantId && item.Artifact is { } artifact
            ? await _artifacts.GetAsync(artifact, ct).ConfigureAwait(false)
            : null;

    /// <summary>Records evidence produced during an agent run: hash and source reference only, no payload artifact.</summary>
    public void Capture(string tenantId, EvidenceRecord record)
    {
        if (_evidence.ContainsKey(record.EvidenceId))
        {
            return;
        }

        _evidence[record.EvidenceId] = (record, null, null, tenantId);
        SaveEvidence();
    }

    private void Load()
    {
        foreach (var row in ReadAll<PersistedApproval>(_approvalsFile))
        {
            var approval = ApprovalRequest.Restore(row.Id, row.Type, row.RequesterId, row.ActionType, row.TargetResource, row.NormalizedArguments,
                row.EligibleApprovers, row.ExpiresAt, row.PolicyReason, row.Token, row.Status, row.Decision, row.RowVersion);
            _approvals.TryAdd(row.Id.ToString(), (approval, row.TenantId));
        }

        foreach (var row in ReadAll<PersistedEvidence>(_evidenceFile))
        {
            _evidence.TryAdd(row.EvidenceId, (new EvidenceRecord(row.EvidenceId, row.Type, row.SourceRef, row.ContentHash, row.Locator, row.CapturedAt),
                row.Artifact, row.MediaType, row.TenantId));
        }
    }

    private void SaveApprovals()
    {
        var rows = _approvals.Values.Select(x => new PersistedApproval(x.TenantId, x.Approval.Id, x.Approval.Type, x.Approval.RequesterId,
            x.Approval.ActionType, x.Approval.TargetResource, x.Approval.NormalizedArguments, x.Approval.EligibleApprovers, x.Approval.ExpiresAt,
            x.Approval.PolicyReason, x.Approval.Token, x.Approval.Status, x.Approval.Decision, x.Approval.RowVersion)).ToList();
        WriteAll(_approvalsFile, rows);
    }

    private void SaveEvidence()
    {
        var rows = _evidence.Values.Select(x => new PersistedEvidence(x.TenantId, x.Record.EvidenceId, x.Record.Type, x.Record.SourceRef,
            x.Record.ContentHash, x.Record.Locator, x.Record.CapturedAt, x.MediaType, x.Artifact)).ToList();
        WriteAll(_evidenceFile, rows);
    }

    private static List<T> ReadAll<T>(string path)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path), PlatformStoreJson.Options) ?? [];
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Platform store file '{path}' is corrupt and cannot be loaded.", ex);
        }
    }

    private void WriteAll<T>(string path, List<T> rows)
    {
        lock (_gate)
        {
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(rows, PlatformStoreJson.Options));
            File.Move(temp, path, overwrite: true);
        }
    }
}

internal sealed record PersistedApproval(
    string TenantId, Ulid Id, ApprovalType Type, string RequesterId, string ActionType, string TargetResource, string NormalizedArguments,
    IReadOnlyCollection<string> EligibleApprovers, DateTimeOffset ExpiresAt, string PolicyReason, string Token,
    ApprovalStatus Status, ApprovalEvent? Decision, long RowVersion);

internal sealed record PersistedEvidence(
    string TenantId, string EvidenceId, EvidenceType Type, string SourceRef, string ContentHash, string? Locator,
    DateTimeOffset CapturedAt, string? MediaType, ArtifactRef? Artifact);

internal static class PlatformStoreJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new UlidJsonConverter(), new JsonStringEnumConverter() },
    };
}

public static class PlatformEndpoints
{
    private const int MaxEvidenceBytes = 5 * 1024 * 1024;
    private static readonly Dictionary<string, HashSet<string>> AgentTransitions = new(StringComparer.Ordinal)
    {
        ["Draft"] = new(StringComparer.Ordinal) { "Testing" },
        ["Testing"] = new(StringComparer.Ordinal) { "Draft", "Approved" },
        ["Approved"] = new(StringComparer.Ordinal) { "Deprecated" },
        ["Deprecated"] = new(StringComparer.Ordinal) { "Approved", "Retired" },
        ["Retired"] = new(StringComparer.Ordinal),
    };

    public static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/work-items/{id}/accept", (string id, HttpContext http, WorkItemService svc, CancellationToken ct) =>
            AcceptAsync(id, http, svc, ct));

        api.MapGet("/approvals", (string? status, HttpContext http, PlatformFeatureStore store) =>
            ListApprovals(status, http, store));

        api.MapPost("/approvals", (CreateApprovalRequest body, HttpContext http, PlatformFeatureStore store, IClock clock) =>
            CreateApproval(body, http, store, clock));

        api.MapPost("/approvals/{id}/resolve", (string id, ResolveApprovalRequest body, HttpContext http, PlatformFeatureStore store, IClock clock) =>
            ResolveApproval(id, body, http, store, clock));

        api.MapGet("/agents", (HttpContext http, PlatformFeatureStore store) => ListAgents(http, store));

        api.MapPost("/agents", (CreateAgentRequest body, HttpContext http, PlatformFeatureStore store, IClock clock) =>
            CreateAgent(body, http, store, clock));

        api.MapPost("/agents/{id}/status", (string id, AgentStatusRequest body, HttpContext http, PlatformFeatureStore store, IClock clock) =>
            SetAgentStatus(id, body, http, store, clock));

        api.MapGet("/projects/{projectId}/dashboard", (string projectId, string? tenantId, HttpContext http, WorkItemService svc, CancellationToken ct) =>
            GetDashboard(projectId, tenantId, http, svc, ct));

        api.MapGet("/evidence", (HttpContext http, PlatformFeatureStore store) => ListEvidence(http, store));

        api.MapPost("/evidence", (UploadEvidenceRequest body, HttpContext http, PlatformFeatureStore store, IClock clock, CancellationToken ct) =>
            UploadEvidence(body, http, store, clock, ct));

        api.MapGet("/evidence/{id}/content", (string id, HttpContext http, PlatformFeatureStore store, CancellationToken ct) =>
            GetEvidenceContent(id, http, store, ct));

        api.MapGet("/audit/export", (string? tenantId, HttpContext http, WorkItemService svc, CancellationToken ct) =>
            ExportAudit(tenantId, http, svc, ct));
    }

    public static async Task<IResult> AcceptAsync(string id, HttpContext http, WorkItemService svc, CancellationToken ct)
    {
        if (Auth.Resolve(http) is not { } actor)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "DeliverableAcceptor"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return await TransitionAsync(id, http, svc, (uid, version) =>
            svc.TransitionAsync(uid, WorkItemTrigger.Accept, version, actor, null, ct)).ConfigureAwait(false);
    }

    public static IResult ListApprovals(string? status, HttpContext http, PlatformFeatureStore store)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "ActionApprover", "Auditor", "ProjectManager"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!TryTenant(http, out var tenantId))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var requests = store.ApprovalsFor(tenantId)
            .Where(x => status is null || x.Status.ToString().Equals(status, StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.ExpiresAt)
            .Select(ToSummary);
        return Results.Ok(requests);
    }

    public static IResult CreateApproval(CreateApprovalRequest body, HttpContext http, PlatformFeatureStore store, IClock clock)
    {
        if (Auth.Resolve(http) is not { } actor)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "WorkRequester", "AgentOperator"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!TryTenant(http, out var tenantId))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (body.EligibleApprovers is not { Count: > 0 } || body.ExpiresAt <= clock.UtcNow ||
            body.ExpiresAt > clock.UtcNow.AddDays(30) || string.IsNullOrWhiteSpace(body.ActionType) ||
            string.IsNullOrWhiteSpace(body.TargetResource))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["request"] = ["Approvers, action, target and expiry within 30 days are required."] });
        }

        var approval = new ApprovalRequest(Ulid.New(clock.UtcNow), body.Type, actor.Id, body.ActionType,
            body.TargetResource, body.NormalizedArguments ?? "{}", body.EligibleApprovers, body.ExpiresAt, body.PolicyReason ?? "Manual review.");
        store.AddApproval(approval, tenantId);
        return Results.Created($"/api/v1/approvals/{approval.Id}", ToSummary(approval));
    }

    public static IResult ResolveApproval(string id, ResolveApprovalRequest body, HttpContext http, PlatformFeatureStore store, IClock clock)
    {
        if (Auth.Resolve(http) is not { } actor)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "ActionApprover", "DeliverableAcceptor"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (string.Equals(actor.Id, AgentPlatform.Orchestration.Durable.WorkItemOrchestrator.AutopilotApproverId, StringComparison.Ordinal))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!TryTenant(http, out var tenantId))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var approval = store.FindApproval(id, tenantId);
        if (approval is null)
        {
            return Results.NotFound();
        }

        if (!Enum.TryParse<ApprovalStatus>(body.Decision, true, out var decision) ||
            decision is not (ApprovalStatus.Approved or ApprovalStatus.Rejected or ApprovalStatus.RevisionRequested))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["decision"] = ["Decision must be Approved, Rejected, or RevisionRequested."] });
        }

        var result = approval.Resolve(actor.Id, decision, body.Comment, body.Version, clock.UtcNow, DefaultPolicyDecisionPoint.Version);
        if (result.IsSuccess)
        {
            store.PersistApproval(approval);
        }
        return result.IsSuccess ? Results.Ok(ToSummary(approval)) : Problems.From(result.Error!);
    }

    public static IResult ListAgents(HttpContext http, PlatformFeatureStore store)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "AgentOperator", "ProjectManager", "Auditor"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return Results.Ok(store.Agents);
    }

    public static IResult CreateAgent(CreateAgentRequest body, HttpContext http, PlatformFeatureStore store, IClock clock)
    {
        if (Auth.Resolve(http) is not { } actor)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "AgentCatalogManager"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (string.IsNullOrWhiteSpace(body.Name) || string.IsNullOrWhiteSpace(body.Version) || string.IsNullOrWhiteSpace(body.Description))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["agent"] = ["Name, version, and description are required."] });
        }

        var entry = new AgentCatalogEntry(Ulid.New(clock.UtcNow).ToString(), body.Name.Trim(), body.Description.Trim(),
            body.Version.Trim(), actor.Id, "Draft", clock.UtcNow);
        store.SaveAgent(entry);
        return Results.Created($"/api/v1/agents/{entry.Id}", entry);
    }

    public static IResult SetAgentStatus(string id, AgentStatusRequest body, HttpContext http, PlatformFeatureStore store, IClock clock)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "AgentCatalogManager"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var entry = store.FindAgent(id);
        if (entry is null)
        {
            return Results.NotFound();
        }

        if (string.IsNullOrWhiteSpace(body.Status) ||
            !AgentTransitions.TryGetValue(entry.Status, out var nextStatuses) || !nextStatuses.Contains(body.Status))
        {
            return Results.Conflict(new { error = "InvalidStatusTransition", current = entry.Status, requested = body.Status });
        }

        var updated = entry with { Status = body.Status, UpdatedAt = clock.UtcNow };
        store.SaveAgent(updated);
        return Results.Ok(updated);
    }

    public static async Task<IResult> GetDashboard(string projectId, string? tenantId, HttpContext http, WorkItemService svc, CancellationToken ct)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "ProjectManager", "Auditor", "WorkRequester"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!Ulid.TryParse(projectId, out var projectUlid))
        {
            return Results.NotFound();
        }

        if (!Auth.TryGetTenant(http, tenantId, out var scopedTenant))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var items = (await svc.ListAsync(scopedTenant, ct).ConfigureAwait(false)).Where(x => x.ProjectId == projectUlid).ToList();
        return Results.Ok(new
        {
            projectId,
            total = items.Count,
            byState = items.GroupBy(x => x.State.ToString()).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal),
            workItems = items.Select(WorkItemDto.From),
        });
    }

    public static IResult ListEvidence(HttpContext http, PlatformFeatureStore store)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "Auditor", "DeliverableAcceptor", "ProjectManager"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!TryTenant(http, out var tenantId))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return Results.Ok(store.EvidenceFor(tenantId));
    }

    public static async Task<IResult> UploadEvidence(UploadEvidenceRequest body, HttpContext http, PlatformFeatureStore store, IClock clock, CancellationToken ct)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "AgentOperator", "DeliverableAcceptor"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!TryTenant(http, out var tenantId))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (string.IsNullOrWhiteSpace(body.Name) || string.IsNullOrWhiteSpace(body.MediaType) ||
            !MediaTypeHeaderValue.TryParse(body.MediaType, out _) || string.IsNullOrWhiteSpace(body.SourceRef) ||
            !TryDecode(body.Base64Content, out var content) || content.Length > MaxEvidenceBytes)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["evidence"] = ["Name, media type, source, and valid base64 content up to 5 MiB are required."] });
        }

        var evidence = await store.AddEvidenceAsync(tenantId, body.Name, body.MediaType, body.SourceRef, body.Locator, content, clock, ct)
            .ConfigureAwait(false);
        return Results.Created($"/api/v1/evidence/{evidence.Id}", evidence);
    }

    public static async Task<IResult> GetEvidenceContent(string id, HttpContext http, PlatformFeatureStore store, CancellationToken ct)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "Auditor", "DeliverableAcceptor"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!TryTenant(http, out var tenantId))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var item = store.EvidenceFor(tenantId).FirstOrDefault(e => e.Id == id);
        var bytes = await store.GetEvidenceAsync(id, tenantId, ct).ConfigureAwait(false);
        return bytes is null || item is null
            ? Results.NotFound()
            : Results.File(bytes, item.MediaType, fileDownloadName: $"{item.Id}.bin");
    }

    public static async Task<IResult> ExportAudit(string? tenantId, HttpContext http, WorkItemService svc, CancellationToken ct)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "Auditor"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        if (!Auth.TryGetTenant(http, tenantId, out var scopedTenant))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        var rows = new List<string> { "work_item_id,from,to,trigger,actor_id,occurred_at,reason" };
        foreach (var item in await svc.ListAsync(scopedTenant, ct).ConfigureAwait(false))
        {
            foreach (var entry in await svc.TimelineAsync(item.Id, ct).ConfigureAwait(false))
            {
                rows.Add(string.Join(',', new[]
                {
                    Csv(item.Id.ToString()), Csv(entry.From.ToString()), Csv(entry.To.ToString()), Csv(entry.Trigger.ToString()),
                    Csv(entry.ActorId), Csv(entry.At.ToString("O", CultureInfo.InvariantCulture)), Csv(entry.Reason ?? string.Empty),
                }));
            }
        }

        return Results.File(Encoding.UTF8.GetBytes(string.Join('\n', rows)), "text/csv", "audit-export.csv");
    }

    public static IResult GetAutopilot(HttpContext http, AutopilotService autopilot)
    {
        if (Auth.Resolve(http) is null)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "ActionApprover", "PlanApprover", "Auditor"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        return Results.Ok(new { enabled = autopilot.Enabled });
    }

    public static async Task<IResult> SetAutopilot(AutopilotToggle body, HttpContext http, AutopilotService autopilot)
    {
        if (Auth.Resolve(http) is not { } actor)
        {
            return Results.Unauthorized();
        }

        if (!Auth.HasRole(http, "ActionApprover", "PlanApprover"))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }

        autopilot.Set(body.Enabled);
        var swept = body.Enabled
            ? await OrchestrationEndpoints.SweepPendingGatesAsync(
                http.RequestServices.GetRequiredService<IServiceScopeFactory>(), http.RequestAborted).ConfigureAwait(false)
            : 0;
        return Results.Ok(new { enabled = autopilot.Enabled, setBy = actor.Id, sweptGates = swept });
    }

    private static async Task<IResult> TransitionAsync(
        string id, HttpContext http, WorkItemService service, Func<Ulid, long, Task<Result<WorkItem>>> transition)
    {
        if (!Ulid.TryParse(id, out var uid))
        {
            return Results.NotFound();
        }

        var current = await service.GetAsync(uid, http.RequestAborted).ConfigureAwait(false);
        if (current is null || !Auth.TryGetTenant(http, current.TenantId, out _))
        {
            return Results.NotFound();
        }

        if (!TryVersion(http, out var version, out var issue))
        {
            return issue!;
        }

        var result = await transition(uid, version).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            return Problems.From(result.Error!);
        }

        http.Response.Headers.ETag = $"\"{result.Value!.RowVersion}\"";
        return Results.Ok(WorkItemDto.From(result.Value!));
    }

    private static ApprovalSummary ToSummary(ApprovalRequest request) =>
        new(request.Id.ToString(), request.Type.ToString(), request.RequesterId, request.ActionType, request.TargetResource,
            request.PayloadHash, request.EligibleApprovers, request.ExpiresAt, request.Status.ToString(),
            request.Decision?.Decision.ToString(), request.RowVersion);

    private static bool TryVersion(HttpContext http, out long version, out IResult? issue)
    {
        var ifMatch = http.Request.Headers.IfMatch.FirstOrDefault()?.Trim('"');
        if (long.TryParse(ifMatch, out version))
        {
            issue = null;
            return true;
        }

        issue = Results.Problem(statusCode: 428, title: "PreconditionRequired", detail: "If-Match header with the current ETag is required.");
        return false;
    }

    private static bool TryDecode(string? value, out byte[] content)
    {
        try
        {
            content = Convert.FromBase64String(value ?? string.Empty);
            return content.Length > 0;
        }
        catch (FormatException)
        {
            content = [];
            return false;
        }
    }

    private static string Csv(string value)
    {
        var safeValue = value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r'
            ? "'" + value
            : value;
        return $"\"{safeValue.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    private static bool TryTenant(HttpContext http, out string tenantId)
    {
        if (Auth.TryGetTenant(http, null, out var resolved))
        {
            tenantId = resolved ?? "dev";
            return true;
        }

        tenantId = string.Empty;
        return false;
    }
}

public sealed record CreateApprovalRequest(
    ApprovalType Type, string ActionType, string TargetResource, string? NormalizedArguments,
    IReadOnlyCollection<string> EligibleApprovers, DateTimeOffset ExpiresAt, string? PolicyReason);

public sealed record ResolveApprovalRequest(string Decision, string? Comment, long Version);

public sealed record CreateAgentRequest(string Name, string Description, string Version);

public sealed record AgentStatusRequest(string Status);

public sealed record UploadEvidenceRequest(string Name, string MediaType, string SourceRef, string? Locator, string Base64Content);
