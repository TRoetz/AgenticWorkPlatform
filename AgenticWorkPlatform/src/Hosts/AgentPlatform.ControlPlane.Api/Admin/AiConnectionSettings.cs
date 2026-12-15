using System.Text.Json;
using System.Text.Json.Serialization;
using AgentPlatform.ControlPlane.Api.AgentCatalog;

namespace AgentPlatform.ControlPlane.Api.Admin;

/// <summary>
/// The platform-wide default AI connection. Per-agent overrides live in the agent catalog
/// (AgentCatalogEntry); resolution is per agent field, then this default, then appsettings.
/// </summary>
public sealed record AiConnectionSettings(
    string? Endpoint,
    string? Model,
    /// <summary>Name of the environment variable holding the API key. Keys are never stored here or returned by the API.</summary>
    string ApiKeyEnvironmentVariable,
    int TimeoutSeconds);

/// <summary>Body of PUT /api/v1/admin/ai-connection; null or blank fields keep their current value.</summary>
public sealed record AiConnectionUpdateRequest(
    [property: JsonPropertyName("endpoint")] string? Endpoint,
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("apiKeyEnvironmentVariable")] string? ApiKeyEnvironmentVariable,
    [property: JsonPropertyName("timeoutSeconds")] int? TimeoutSeconds);

/// <summary>Effective connection for one agent: per-agent overrides resolved over the platform default.</summary>
/// <param name="Endpoint">Endpoint in use, or null when none is configured anywhere.</param>
/// <param name="Model">Model in use, or null.</param>
/// <param name="ApiKeyEnvironmentVariable">Environment variable expected to hold the key.</param>
/// <param name="KeyConfigured">True when that environment variable is set in the server process.</param>
/// <param name="EndpointOverridden">True when the endpoint comes from a per-agent override.</param>
/// <param name="ModelOverridden">True when the model comes from a per-agent override.</param>
/// <param name="KeyVariableOverridden">True when the key variable name comes from a per-agent override.</param>
public sealed record EffectiveAiConnection(
    string? Endpoint,
    string? Model,
    string ApiKeyEnvironmentVariable,
    bool KeyConfigured,
    bool EndpointOverridden,
    bool ModelOverridden,
    bool KeyVariableOverridden);

/// <summary>
/// File-backed platform default AI connection at &lt;Platform:DataDirectory&gt;/ai-connection.json.
/// Appsettings (Ai:Endpoint, Ai:Model, Ai:ApiKeyEnvironmentVariable, Ai:TimeoutSeconds) bootstrap the
/// stored values on a fresh data directory; afterwards the stored file is the source of truth so the
/// Administration page can manage the default without redeploying configuration.
/// </summary>
public sealed class AiConnectionStore
{
    private const string FileName = "ai-connection.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _path;
    private readonly AiConnectionSettings _bootstrap;
    private readonly object _gate = new();
    private AiConnectionSettings? _settings;

    public AiConnectionStore(string directory, AiConnectionSettings bootstrap)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, FileName);
        _bootstrap = bootstrap;
    }

    public AiConnectionSettings Get()
    {
        lock (_gate)
        {
            return _settings ??= Load();
        }
    }

    public AiConnectionSettings Update(AiConnectionUpdateRequest body)
    {
        lock (_gate)
        {
            var current = _settings ??= Load();
            _settings = new AiConnectionSettings(
                BlankToNull(body.Endpoint) ?? current.Endpoint,
                BlankToNull(body.Model) ?? current.Model,
                BlankToNull(body.ApiKeyEnvironmentVariable) ?? current.ApiKeyEnvironmentVariable,
                body.TimeoutSeconds is > 0 ? body.TimeoutSeconds.Value : current.TimeoutSeconds);
            Save(_settings);
            return _settings;
        }
    }

    /// <summary>Resolves the effective connection for one agent: per-agent override fields win over the platform default.</summary>
    public EffectiveAiConnection ResolveFor(AgentPlatform.ControlPlane.Api.AgentCatalog.AgentCatalogEntry? agent)
    {
        var settings = Get();
        var endpoint = FirstNonBlank(agent?.AiEndpoint, settings.Endpoint);
        var model = FirstNonBlank(agent?.AiModel, settings.Model);
        var keyVariable = FirstNonBlank(agent?.ApiKeyEnvironmentVariable, settings.ApiKeyEnvironmentVariable)
            ?? "OPENAI_API_KEY";
        return new EffectiveAiConnection(
            endpoint,
            model,
            keyVariable,
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(keyVariable)),
            !string.IsNullOrWhiteSpace(agent?.AiEndpoint),
            !string.IsNullOrWhiteSpace(agent?.AiModel),
            !string.IsNullOrWhiteSpace(agent?.ApiKeyEnvironmentVariable));
    }

    private AiConnectionSettings Load()
    {
        if (File.Exists(_path))
        {
            try
            {
                if (JsonSerializer.Deserialize<AiConnectionSettings>(File.ReadAllText(_path), Json) is { } stored)
                {
                    return stored;
                }
            }
            catch (JsonException)
            {
                // Corrupt file: fall back to the appsettings bootstrap.
            }
        }

        return _bootstrap;
    }

    private void Save(AiConnectionSettings settings) => File.WriteAllText(_path, JsonSerializer.Serialize(settings, Json));

    private static string? BlankToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? FirstNonBlank(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}