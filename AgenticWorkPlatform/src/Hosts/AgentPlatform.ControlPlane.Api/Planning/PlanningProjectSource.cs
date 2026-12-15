using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using AgentPlatform.ControlPlane.Api.Admin;
using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Application;

namespace AgentPlatform.ControlPlane.Api.Planning;

/// <summary>
/// A project a planning session can be tagged under. <see cref="Source"/> names the registry the
/// project came from so a tag stays interpretable after the platform edition changes.
/// </summary>
public sealed record PlanningProjectOption(string Id, string Name, string Source);

/// <summary>
/// Edition-aware project registry for planning tags: standalone deployments keep projects under
/// AWP control, crew-connected deployments under Windshift (a Windshift workspace IS the project).
/// </summary>
public sealed record PlanningProjectOptions(
    string Edition,
    string ActiveSource,
    bool WindshiftConfigured,
    string? WindshiftBaseUrl,
    IReadOnlyList<PlanningProjectOption> Items);

public interface IPlanningProjectSource
{
    string Name { get; }

    Task<IReadOnlyList<PlanningProjectOption>> ListAsync(string tenantId, CancellationToken cancellationToken);

    Task<PlanningProjectOption?> FindAsync(string id, CancellationToken cancellationToken);
}

/// <summary>Projects owned by this control plane (standalone edition).</summary>
public sealed class AwpPlanningProjectSource : IPlanningProjectSource
{
    public const string SourceName = "awp";

    private readonly IServiceScopeFactory _scopes;

    public AwpPlanningProjectSource(IServiceScopeFactory scopes) => _scopes = scopes;

    public string Name => SourceName;

    // IProjectRepository is scoped under the EF provider, and this source is reachable from
    // singletons: resolve it inside a fresh scope per call.
    public async Task<IReadOnlyList<PlanningProjectOption>> ListAsync(string tenantId, CancellationToken cancellationToken)
    {
        using var scope = _scopes.CreateScope();
        var projects = scope.ServiceProvider.GetRequiredService<IProjectRepository>();
        var list = await projects.ListAsync(tenantId, cancellationToken).ConfigureAwait(false);
        return list.Select(p => new PlanningProjectOption(p.Id.ToString(), p.Name, SourceName)).ToList();
    }

    public async Task<PlanningProjectOption?> FindAsync(string id, CancellationToken cancellationToken)
    {
        if (!Ulid.TryParse(id, out var parsed))
        {
            return null;
        }

        using var scope = _scopes.CreateScope();
        var projects = scope.ServiceProvider.GetRequiredService<IProjectRepository>();
        var project = await projects.FindAsync(parsed, cancellationToken).ConfigureAwait(false);
        return project is null ? null : new PlanningProjectOption(project.Id.ToString(), project.Name, SourceName);
    }
}

/// <summary>
/// Projects owned by Windshift (crew-connected edition): every Windshift workspace is a project.
/// Read-only; authentication mirrors the pages client (service PAT from the configured environment
/// variable). An unconfigured or unreachable Windshift yields an empty list, never a host failure.
/// </summary>
public sealed class WindshiftPlanningProjectSource : IPlanningProjectSource
{
    public const string SourceName = "windshift";

    private readonly EditionStore _editions;
    private readonly IHttpClientFactory _httpFactory;
    private readonly ILogger<WindshiftPlanningProjectSource> _logger;

    private static readonly Action<ILogger, int, Exception?> LogListStatus = LoggerMessage.Define<int>(
        LogLevel.Warning, new EventId(101, "PlanningWindshiftListStatus"),
        "Windshift workspaces list returned {Status}.");

    private static readonly Action<ILogger, Exception?> LogListFailed = LoggerMessage.Define(
        LogLevel.Warning, new EventId(102, "PlanningWindshiftListFailed"),
        "Windshift workspaces list failed.");

    private static readonly Action<ILogger, string, Exception?> LogFindFailed = LoggerMessage.Define<string>(
        LogLevel.Warning, new EventId(103, "PlanningWindshiftFindFailed"),
        "Windshift workspace {Id} lookup failed.");

    public WindshiftPlanningProjectSource(EditionStore editions, IHttpClientFactory httpFactory, ILogger<WindshiftPlanningProjectSource> logger)
    {
        _editions = editions;
        _httpFactory = httpFactory;
        _logger = logger;
    }

    public string Name => SourceName;

    /// <summary>True when the stored edition is crewConnected with a base URL and a set service-token variable.</summary>
    public bool IsConfigured =>
        _editions.Get().IsCrewConnected
        && !string.IsNullOrWhiteSpace(_editions.Get().Windshift.BaseUrl)
        && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(_editions.Get().Windshift.ServiceTokenEnvironmentVariable));

    public async Task<IReadOnlyList<PlanningProjectOption>> ListAsync(string tenantId, CancellationToken cancellationToken)
    {
        var (baseUrl, token) = Connection();
        if (baseUrl is null || token is null)
        {
            return [];
        }

        try
        {
            var http = _httpFactory.CreateClient("windshift-pages");
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/rest/api/v1/workspaces");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                LogListStatus(_logger, (int)response.StatusCode, null);
                return [];
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseWorkspaces(json);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            LogListFailed(_logger, e);
            return [];
        }
    }

    public async Task<PlanningProjectOption?> FindAsync(string id, CancellationToken cancellationToken)
    {
        if (!int.TryParse(id, out _))
        {
            return null;
        }

        var (baseUrl, token) = Connection();
        if (baseUrl is null || token is null)
        {
            return null;
        }

        try
        {
            var http = _httpFactory.CreateClient("windshift-pages");
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/rest/api/v1/workspaces/{id}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var parsed = JsonDocument.Parse(json);
            var root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("id", out var idElement)
                || idElement.ValueKind != JsonValueKind.Number)
            {
                return null;
            }

            return new PlanningProjectOption(idElement.GetInt64().ToString(CultureInfo.InvariantCulture), WorkspaceName(root), SourceName);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            LogFindFailed(_logger, id, e);
            return null;
        }
    }

    private (string? BaseUrl, string? Token) Connection()
    {
        var settings = _editions.Get();
        if (!settings.IsCrewConnected || string.IsNullOrWhiteSpace(settings.Windshift.BaseUrl))
        {
            return (null, null);
        }

        var token = Environment.GetEnvironmentVariable(settings.Windshift.ServiceTokenEnvironmentVariable);
        return string.IsNullOrWhiteSpace(token) ? (settings.Windshift.BaseUrl, null) : (settings.Windshift.BaseUrl, token);
    }

    /// <summary>Paginated lists wrap rows in 'data' (falling back to 'items'); a bare object is a single workspace.</summary>
    private static List<PlanningProjectOption> ParseWorkspaces(string json)
    {
        using var parsed = JsonDocument.Parse(json);
        var root = parsed.RootElement;
        var rows = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
            ? data
            : root.ValueKind == JsonValueKind.Object && root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
                ? items
                : default;
        if (rows.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var options = new List<PlanningProjectOption>();
        foreach (var element in rows.EnumerateArray())
        {
            if (element.ValueKind == JsonValueKind.Object
                && element.TryGetProperty("id", out var idElement)
                && idElement.ValueKind == JsonValueKind.Number)
            {
                options.Add(new PlanningProjectOption(idElement.GetInt64().ToString(CultureInfo.InvariantCulture), WorkspaceName(element), SourceName));
            }
        }

        return options;
    }

    private static string WorkspaceName(JsonElement workspace)
    {
        if (workspace.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(name.GetString()))
        {
            return name.GetString()!;
        }

        if (workspace.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String)
        {
            return key.GetString()!;
        }

        return workspace.TryGetProperty("id", out var id) ? $"Workspace {id}" : "Workspace";
    }
}

/// <summary>
/// Picks the registry for the current edition at call time (the Administration page can switch it
/// without a restart): crewConnected with a configured Windshift owns the projects, otherwise AWP.
/// </summary>
public sealed class EditionPlanningProjectSource
{
    private readonly EditionStore _editions;
    private readonly AwpPlanningProjectSource _awp;
    private readonly WindshiftPlanningProjectSource _windshift;

    public EditionPlanningProjectSource(EditionStore editions, IServiceScopeFactory scopes, IHttpClientFactory httpFactory, ILogger<WindshiftPlanningProjectSource> logger)
    {
        _editions = editions;
        _awp = new AwpPlanningProjectSource(scopes);
        _windshift = new WindshiftPlanningProjectSource(editions, httpFactory, logger);
    }

    public async Task<PlanningProjectOptions> OptionsAsync(string tenantId, CancellationToken cancellationToken)
    {
        var settings = _editions.Get();
        IPlanningProjectSource active = settings.IsCrewConnected && _windshift.IsConfigured ? _windshift : _awp;
        var items = await active.ListAsync(tenantId, cancellationToken).ConfigureAwait(false);
        return new PlanningProjectOptions(
            settings.Edition,
            active.Name,
            _windshift.IsConfigured,
            settings.Windshift.BaseUrl,
            items);
    }

    /// <summary>
    /// Resolves a (source, id) tag against the named registry. Null/blank id clears the tag; an
    /// unknown source or missing project comes back as a user-facing validation message.
    /// </summary>
    public async Task<(PlanningProjectOption? Option, string? Error)> ResolveAsync(string? source, string? id, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return (null, null);
        }

        var normalizedSource = string.IsNullOrWhiteSpace(source) ? null : source.Trim().ToLowerInvariant();
        IPlanningProjectSource registry = normalizedSource switch
        {
            null => _editions.Get().IsCrewConnected && _windshift.IsConfigured ? _windshift : _awp,
            AwpPlanningProjectSource.SourceName => _awp,
            WindshiftPlanningProjectSource.SourceName => _windshift,
            _ => null!,
        };

        if (registry is null)
        {
            return (null, $"Unknown project source '{source}'. Use 'awp' or 'windshift'.");
        }

        var option = await registry.FindAsync(id.Trim(), cancellationToken).ConfigureAwait(false);
        return option is null
            ? (null, $"Project '{id}' was not found in the '{registry.Name}' registry.")
            : (option, null);
    }
}