using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace AgentPlatform.ControlPlane.Api.Admin;

/// <summary>One model offered by a provider in the models file.</summary>
/// <param name="Id">The exact model id the inference server expects (case-sensitive).</param>
/// <param name="Name">Human-friendly name, when the file provides one.</param>
public sealed record AiModelInfo(string Id, string? Name, long? ContextWindow, long? MaxTokens);

/// <summary>One OpenAI-compatible provider entry from the models file.</summary>
/// <param name="ApiKey">The provider's inline key, or null when the file carries none.</param>
public sealed record AiModelProvider(string Name, string BaseUrl, string? Auth, string? ApiKey, IReadOnlyList<AiModelInfo> Models)
{
    /// <summary>True when the provider carries a usable key (explicit or an auth-free placeholder).</summary>
    public bool HasKey => !string.IsNullOrWhiteSpace(ApiKey);
}

/// <summary>A model string resolved against the models file: the provider to talk to and the bare model id to send.</summary>
public sealed record AiModelsFileMatch(string ProviderName, string Endpoint, string? ApiKey, string ModelId);

/// <summary>
/// Read-only view of an omp-format model registry (providers → baseUrl/apiKey/models), sourced from the
/// Administration-saved <c>modelsFile</c> setting, else <c>Ai:ModelsFile</c>, else
/// <c>%USERPROFILE%\.omp\agent\models.yml</c> when present. The AI connection resolver consults it so
/// agents can name a registry model (bare id when unique, or <c>provider/modelId</c>) and inherit that
/// provider's endpoint and key instead of wiring an environment variable per server. The file is never
/// written and keys are never returned by the API.
/// </summary>
public sealed class AiModelsFileStore
{
    private readonly object _gate = new();
    private IReadOnlyList<AiModelProvider> _providers = [];

    /// <summary>The file that was (or would be) read; null when no registry is configured or the default is absent.</summary>
    public string? Path { get; private set; }

    /// <summary>Parse failure detail when the file exists but could not be read; null on success or when disabled.</summary>
    public string? LoadError { get; private set; }

    public IReadOnlyList<AiModelProvider> Providers
    {
        get { lock (_gate) { return _providers; } }
    }

    public AiModelsFileStore(Microsoft.Extensions.Configuration.IConfiguration configuration)
        => Reload(configuration["Ai:ModelsFile"]);

    /// <summary>
    /// Re-points at a registry file and reparses; a blank path falls back to the default omp registry
    /// location. Called at startup and whenever the Administration page saves a new path, so the change
    /// takes effect without a restart.
    /// </summary>
    public void Reload(string? configuredPath)
    {
        lock (_gate)
        {
            LoadError = null;
            _providers = [];
            Path = null;

            var configured = configuredPath?.Trim();
            if (!string.IsNullOrWhiteSpace(configured))
            {
                Path = configured;
                if (!File.Exists(Path))
                {
                    LoadError = $"models file not found: {Path}";
                    return;
                }
            }
            else
            {
                // Zero-config pickup of the omp registry; absent file simply disables the feature.
                var candidate = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".omp", "agent", "models.yml");
                if (!File.Exists(candidate))
                {
                    return;
                }
                Path = candidate;
            }

            try
            {
                var deserializer = new DeserializerBuilder()
                    .IgnoreUnmatchedProperties()
                    .WithNamingConvention(CamelCaseNamingConvention.Instance)
                    .Build();
                var root = deserializer.Deserialize<ModelsFileDto>(File.ReadAllText(Path));
                _providers = (root?.Providers ?? [])
                    .Where(entry => !string.IsNullOrWhiteSpace(entry.Value?.BaseUrl) && entry.Value?.Models is { Count: > 0 })
                    .Select(entry => new AiModelProvider(
                        entry.Key,
                        entry.Value!.BaseUrl!.Trim(),
                        entry.Value.Auth,
                        string.IsNullOrWhiteSpace(entry.Value.ApiKey) ? null : entry.Value.ApiKey.Trim(),
                        entry.Value.Models!
                            .Where(m => !string.IsNullOrWhiteSpace(m.Id))
                            .Select(m => new AiModelInfo(m.Id!.Trim(), m.Name, m.ContextWindow, m.MaxTokens))
                            .ToList()))
                    .ToList();
            }
            catch (Exception e) when (e is YamlDotNet.Core.YamlException or IOException or UnauthorizedAccessException)
            {
                LoadError = e.Message;
                _providers = [];
            }
        }
    }

    /// <summary>
    /// Resolves a model string against the registry. A bare id matches only when unique across providers
    /// (ids served by several servers need the <c>provider/</c> prefix); a <c>provider/modelId</c> string
    /// matches that provider's entry and resolves to the bare id the server expects. Returns null when the
    /// model is unknown or ambiguous — callers then fall back to the explicitly configured connection.
    /// </summary>
    public AiModelsFileMatch? TryResolve(string? model)
    {
        IReadOnlyList<AiModelProvider> providers;
        lock (_gate) { providers = _providers; }
        if (string.IsNullOrWhiteSpace(model) || providers.Count == 0)
        {
            return null;
        }

        model = model.Trim();
        var exact = providers
            .Where(p => p.Models.Any(m => string.Equals(m.Id, model, StringComparison.Ordinal)))
            .ToList();
        if (exact.Count == 1)
        {
            return MatchFor(exact[0], model);
        }

        var slash = model.IndexOf('/');
        if (slash > 0)
        {
            var providerName = model[..slash];
            var rest = model[(slash + 1)..];
            var provider = providers.FirstOrDefault(p => string.Equals(p.Name, providerName, StringComparison.Ordinal));
            if (provider is not null && provider.Models.Any(m => string.Equals(m.Id, rest, StringComparison.Ordinal)))
            {
                return MatchFor(provider, rest);
            }
        }

        return null;
    }

    private static AiModelsFileMatch MatchFor(AiModelProvider provider, string modelId)
    {
        // OpenAI-compatible clients require a non-empty credential; auth-free local servers ignore it.
        var key = provider.ApiKey;
        if (string.IsNullOrWhiteSpace(key) && string.Equals(provider.Auth, "none", StringComparison.OrdinalIgnoreCase))
        {
            key = "EMPTY";
        }
        return new AiModelsFileMatch(provider.Name, provider.BaseUrl, key, modelId);
    }

    private sealed class ModelsFileDto
    {
        public Dictionary<string, ProviderDto>? Providers { get; set; }
    }

    private sealed class ProviderDto
    {
        public string? BaseUrl { get; set; }
        public string? Api { get; set; }
        public string? Auth { get; set; }
        public string? ApiKey { get; set; }
        public List<ModelDto>? Models { get; set; }
    }

    private sealed class ModelDto
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public long? ContextWindow { get; set; }
        public long? MaxTokens { get; set; }
    }
}