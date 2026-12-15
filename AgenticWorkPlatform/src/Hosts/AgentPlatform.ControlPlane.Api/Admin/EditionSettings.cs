using System.Text.Json;
using System.Text.Json.Serialization;
using AgentPlatform.ControlPlane.Api.Auth;

namespace AgentPlatform.ControlPlane.Api.Admin;

/// <summary>
/// Platform deployment edition: <c>standalone</c> (this control plane runs on its own) or
/// <c>crewConnected</c> (the platform integrates with a CrewAI deployment and a Windshift
/// work-management instance). The stored settings drive the Windshift identity bridge and are
/// editable from the Administration page without a redeploy.
/// </summary>
public sealed record EditionSettings(
    string Edition,
    EditionWindshiftSettings Windshift,
    EditionCrewSettings Crew)
{
    public const string StandaloneEdition = "standalone";
    public const string CrewConnectedEdition = "crewConnected";

    [property: JsonIgnore]
    public bool IsCrewConnected => string.Equals(Edition, CrewConnectedEdition, StringComparison.OrdinalIgnoreCase);

    public static string NormalizeEdition(string? value) =>
        string.Equals(value, CrewConnectedEdition, StringComparison.OrdinalIgnoreCase)
            ? CrewConnectedEdition
            : StandaloneEdition;
}

/// <summary>Connection to the Windshift instance: identity bridge root, service PAT environment variable, tenant.</summary>
public sealed record EditionWindshiftSettings(
    string? BaseUrl,
    /// <summary>Name of the environment variable holding the Windshift service PAT; the token itself is never stored.</summary>
    string ServiceTokenEnvironmentVariable,
    string TenantId);

/// <summary>Connection to the CrewAI deployment: REST API base, MCP endpoint, and API-key environment variable.</summary>
public sealed record EditionCrewSettings(
    string? ApiBaseUrl,
    string? McpUrl,
    string ApiKeyEnvironmentVariable);

/// <summary>Body of PUT /api/v1/admin/edition; null or blank fields keep their current value.</summary>
public sealed record EditionUpdateRequest(
    [property: JsonPropertyName("edition")] string? Edition,
    [property: JsonPropertyName("windshiftBaseUrl")] string? WindshiftBaseUrl,
    [property: JsonPropertyName("windshiftServiceTokenEnvironmentVariable")] string? WindshiftServiceTokenEnvironmentVariable,
    [property: JsonPropertyName("windshiftTenantId")] string? WindshiftTenantId,
    [property: JsonPropertyName("crewApiBaseUrl")] string? CrewApiBaseUrl,
    [property: JsonPropertyName("crewMcpUrl")] string? CrewMcpUrl,
    [property: JsonPropertyName("crewApiKeyEnvironmentVariable")] string? CrewApiKeyEnvironmentVariable);

/// <summary>Resolved edition view for the Administration page, with live key-configured flags.</summary>
public sealed record EditionStatus(
    string Edition,
    bool CrewConnected,
    string? WindshiftBaseUrl,
    string WindshiftServiceTokenEnvironmentVariable,
    bool WindshiftServiceTokenConfigured,
    bool WindshiftConfigured,
    string WindshiftTenantId,
    string? CrewApiBaseUrl,
    string? CrewMcpUrl,
    string CrewApiKeyEnvironmentVariable,
    bool CrewApiKeyConfigured,
    bool CrewConfigured,
    /// <summary>True when the Windshift identity bridge is live (crewConnected with a complete connection).</summary>
    bool IdentityBridgeActive);

/// <summary>
/// File-backed edition and integration settings at &lt;Platform:DataDirectory&gt;/edition.json.
/// Appsettings bootstrap the Windshift defaults on a fresh data directory; afterwards the stored
/// file is the source of truth so the Administration page can switch editions without redeploying.
/// </summary>
public sealed class EditionStore
{
    private const string FileName = "edition.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _path;
    private readonly EditionSettings _bootstrap;
    private readonly object _gate = new();
    private EditionSettings? _settings;

    public EditionStore(string directory, EditionSettings bootstrap)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, FileName);
        _bootstrap = bootstrap;
    }

    public EditionSettings Get()
    {
        lock (_gate)
        {
            return _settings ??= Load();
        }
    }

    /// <summary>Applies a partial update; throws <see cref="ArgumentException"/> on an unknown edition value.</summary>
    public EditionSettings Update(EditionUpdateRequest body)
    {
        lock (_gate)
        {
            var current = _settings ??= Load();
            if (body.Edition is not null && !string.IsNullOrWhiteSpace(body.Edition)
                && !string.Equals(body.Edition, EditionSettings.CrewConnectedEdition, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(body.Edition, EditionSettings.StandaloneEdition, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Unknown edition '{body.Edition}'. Use 'standalone' or 'crewConnected'.");
            }

            _settings = new EditionSettings(
                body.Edition is null or "" ? current.Edition : EditionSettings.NormalizeEdition(body.Edition),
                new EditionWindshiftSettings(
                    BlankToNull(body.WindshiftBaseUrl) ?? current.Windshift.BaseUrl,
                    BlankToNull(body.WindshiftServiceTokenEnvironmentVariable) ?? current.Windshift.ServiceTokenEnvironmentVariable,
                    BlankToNull(body.WindshiftTenantId) ?? current.Windshift.TenantId),
                new EditionCrewSettings(
                    BlankToNull(body.CrewApiBaseUrl) ?? current.Crew.ApiBaseUrl,
                    BlankToNull(body.CrewMcpUrl) ?? current.Crew.McpUrl,
                    BlankToNull(body.CrewApiKeyEnvironmentVariable) ?? current.Crew.ApiKeyEnvironmentVariable));
            Save(_settings);
            return _settings;
        }
    }

    public EditionStatus Status()
    {
        var settings = Get();
        var tokenConfigured = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(settings.Windshift.ServiceTokenEnvironmentVariable));
        var windshiftConfigured = !string.IsNullOrWhiteSpace(settings.Windshift.BaseUrl) && tokenConfigured;
        var crewKeyConfigured = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(settings.Crew.ApiKeyEnvironmentVariable));
        // Crew calls cannot authenticate without the key the named variable points at, so a
        // half-configured crew connection is not "configured" (mirrors the Windshift pattern above).
        var crewConfigured = !string.IsNullOrWhiteSpace(settings.Crew.ApiBaseUrl)
            && !string.IsNullOrWhiteSpace(settings.Crew.McpUrl)
            && crewKeyConfigured;
        return new EditionStatus(
            settings.Edition,
            settings.IsCrewConnected,
            settings.Windshift.BaseUrl,
            settings.Windshift.ServiceTokenEnvironmentVariable,
            tokenConfigured,
            windshiftConfigured,
            settings.Windshift.TenantId,
            settings.Crew.ApiBaseUrl,
            settings.Crew.McpUrl,
            settings.Crew.ApiKeyEnvironmentVariable,
            crewKeyConfigured,
            crewConfigured,
            settings.IsCrewConnected && windshiftConfigured);
    }

    /// <summary>
    /// Pushes the stored edition into the live <see cref="WindshiftOptions"/> instance so the identity
    /// bridge follows the Administration page without a restart. The bridge is only enabled with a
    /// complete connection (base URL plus a set service-token environment variable); anything else
    /// leaves it inert instead of failing closed on a half-configured deployment.
    /// </summary>
    public void ApplyTo(WindshiftOptions options)
    {
        var settings = Get();
        var token = settings.IsCrewConnected
            ? Environment.GetEnvironmentVariable(settings.Windshift.ServiceTokenEnvironmentVariable)
            : null;
        var active = settings.IsCrewConnected
            && !string.IsNullOrWhiteSpace(settings.Windshift.BaseUrl)
            && !string.IsNullOrWhiteSpace(token);
        options.Mode = active ? "windshift" : EditionSettings.StandaloneEdition;
        if (active)
        {
            options.Windshift.BaseUrl = settings.Windshift.BaseUrl;
            options.Windshift.ServiceToken = token;
            options.Windshift.TenantId = settings.Windshift.TenantId;
        }
    }

    private EditionSettings Load()
    {
        if (File.Exists(_path))
        {
            try
            {
                if (JsonSerializer.Deserialize<EditionSettings>(File.ReadAllText(_path), Json) is { } stored)
                {
                    return stored with
                    {
                        Edition = EditionSettings.NormalizeEdition(stored.Edition),
                        Windshift = stored.Windshift ?? new EditionWindshiftSettings(null, "WINDSHIFT_SERVICE_TOKEN", "default"),
                        Crew = stored.Crew ?? new EditionCrewSettings(null, null, "CREW_API_KEY"),
                    };
                }
            }
            catch (JsonException)
            {
                // Corrupt file: fall back to the appsettings bootstrap.
            }
        }

        return _bootstrap;
    }

    private void Save(EditionSettings settings) => File.WriteAllText(_path, JsonSerializer.Serialize(settings, Json));

    internal static string? BlankToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}