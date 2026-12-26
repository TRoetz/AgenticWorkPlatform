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
    /// <summary>Name of the environment variable holding the API key; consulted when no inline key is set.</summary>
    string ApiKeyEnvironmentVariable,
    /// <summary>Inline API key for the default connection. Stored in ai-connection.json (App_Data, gitignored); returned only by the manager-gated admin GET, and wins over the environment-variable lookup.</summary>
    string? ApiKey,
    /// <summary>Path to an omp-format models file (providers + models); blank falls back to Ai:ModelsFile, then %USERPROFILE%\.omp\agent\models.yml when present.</summary>
    string? ModelsFile,
    int TimeoutSeconds);

/// <summary>Body of PUT /api/v1/admin/ai-connection; null or blank fields keep their current value.</summary>
public sealed record AiConnectionUpdateRequest(
    [property: JsonPropertyName("endpoint")] string? Endpoint,
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("apiKeyEnvironmentVariable")] string? ApiKeyEnvironmentVariable,
    [property: JsonPropertyName("apiKey")] string? ApiKey,
    [property: JsonPropertyName("modelsFile")] string? ModelsFile,
    [property: JsonPropertyName("timeoutSeconds")] int? TimeoutSeconds);

/// <summary>Effective connection for one agent: per-agent overrides resolved over the platform default, then the models file.</summary>
/// <param name="Endpoint">Endpoint in use, or null when none is configured anywhere.</param>
/// <param name="Model">Model id to send; a models-file provider-qualified id resolves to the bare id, or null.</param>
/// <param name="ApiKey">Resolved key (inline default, environment variable, or matched provider), or null when unconfigured.</param>
/// <param name="ApiKeyEnvironmentVariable">Environment variable expected to hold the key when no inline key exists.</param>
/// <param name="KeyConfigured">True when a usable key resolved from any source.</param>
/// <param name="EndpointOverridden">True when the endpoint comes from a per-agent override.</param>
/// <param name="ModelOverridden">True when the model comes from a per-agent override.</param>
/// <param name="KeyVariableOverridden">True when the key variable name comes from a per-agent override.</param>
public sealed record EffectiveAiConnection(
    string? Endpoint,
    string? Model,
    string? ApiKey,
    string ApiKeyEnvironmentVariable,
    bool KeyConfigured,
    bool EndpointOverridden,
    bool ModelOverridden,
    bool KeyVariableOverridden);

/// <summary>
/// File-backed platform default AI connection at &lt;Platform:DataDirectory&gt;/ai-connection.json.
/// Appsettings (Ai:Endpoint, Ai:Model, Ai:ApiKeyEnvironmentVariable, Ai:ApiKey, Ai:ModelsFile, Ai:TimeoutSeconds) bootstrap
/// the stored values on a fresh data directory; afterwards the stored file is the source of truth so the
/// Administration page can manage the default without redeploying configuration. The models file
/// (Ai:ModelsFile) is consulted at resolution time and never stored here.
/// </summary>
public sealed class AiConnectionStore
{
    private const string FileName = "ai-connection.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _path;
    private readonly AiConnectionSettings _bootstrap;
    private readonly AiModelsFileStore? _modelsFile;
    private readonly object _gate = new();
    private AiConnectionSettings? _settings;

    public AiConnectionStore(string directory, AiConnectionSettings bootstrap, AiModelsFileStore? modelsFile = null)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, FileName);
        _bootstrap = bootstrap;
        _modelsFile = modelsFile;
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
                BlankToNull(body.ApiKey) ?? current.ApiKey,
                BlankToNull(body.ModelsFile) ?? current.ModelsFile,
                body.TimeoutSeconds is > 0 ? body.TimeoutSeconds.Value : current.TimeoutSeconds);
            Save(_settings);
            // Re-read the registry immediately so a path saved here takes effect without a restart.
            _modelsFile?.Reload(_settings.ModelsFile);
            return _settings;
        }
    }

    /// <summary>
    /// Resolves the effective connection for one agent: per-agent override fields win over the platform
    /// default. A model matched in the models file (Ai:ModelsFile) pins the provider endpoint and — unless
    /// the agent pinned its own endpoint — the provider's key, because that key belongs to that endpoint.
    /// </summary>
    public EffectiveAiConnection ResolveFor(AgentPlatform.ControlPlane.Api.AgentCatalog.AgentCatalogEntry? agent)
    {
        var settings = Get();
        var model = FirstNonBlank(agent?.AiModel, settings.Model);
        var keyVariable = FirstNonBlank(agent?.ApiKeyEnvironmentVariable, settings.ApiKeyEnvironmentVariable)
            ?? "OPENAI_API_KEY";
        var agentEndpoint = BlankToNull(agent?.AiEndpoint);
        var match = model is not null ? _modelsFile?.TryResolve(model) : null;
        string? apiKey;
        string? endpoint;
        var modelId = model;
        if (match is not null)
        {
            modelId = match.ModelId;
            var operatorKeys = FirstNonBlank(settings.ApiKey, Environment.GetEnvironmentVariable(keyVariable));
            apiKey = agentEndpoint is not null
                ? FirstNonBlank(operatorKeys, match.ApiKey)
                : FirstNonBlank(match.ApiKey, operatorKeys);
            endpoint = agentEndpoint ?? match.Endpoint;
        }
        else
        {
            apiKey = FirstNonBlank(settings.ApiKey, Environment.GetEnvironmentVariable(keyVariable));
            endpoint = agentEndpoint ?? settings.Endpoint;
        }
        return new EffectiveAiConnection(
            endpoint,
            modelId,
            apiKey,
            keyVariable,
            apiKey is not null,
            agentEndpoint is not null,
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