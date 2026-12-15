using System.Text;
using System.Text.Json;

namespace AgentPlatform.ControlPlane.Api.AgentCatalog;

/// <summary>
/// One configurable agent role: the persona (system prompt) the orchestration runtime
/// can assign to a work package. Keys are normalized (lower-cased, separator runs
/// collapsed to '-') so crew-style snake_case keys and AWP-style hyphenated keys
/// address the same agent (solution_architect == solution-architect).
/// </summary>
public sealed record AgentCatalogEntry(
    string Key,
    string Name,
    string Description,
    string SystemPrompt,
    string Source,
    /// <summary>Optional per-persona caps; null means unlimited. The orchestrator gives each package its persona's budget.</summary>
    long? MaxTokens,
    int? MaxToolCalls,
    decimal? MaxCost,
    DateTimeOffset UpdatedAt,
    /// <summary>Playbook volumes assigned to this persona; the runtime grounds the agent in them when playbook tools are live.</summary>
    IReadOnlyList<string>? PlaybookVolumes = null,
    /// <summary>Optional per-agent AI connection overrides; blank fields fall back to the platform default (AiConnectionStore).</summary>
    string? AiEndpoint = null,
    string? AiModel = null,
    /// <summary>Name of the environment variable holding this agent's API key; blank falls back to the platform default variable.</summary>
    string? ApiKeyEnvironmentVariable = null);

/// <summary>Body of PUT /api/v1/agents/{key}; the sync_agents MCP tool carries the same fields per agent.</summary>
public sealed record AgentCatalogUpsertRequest(
    string Name,
    string? Description,
    string SystemPrompt,
    string? Source,
    long? MaxTokens = null,
    int? MaxToolCalls = null,
    decimal? MaxCost = null,
    IReadOnlyList<string>? PlaybookVolumes = null,
    string? AiEndpoint = null,
    string? AiModel = null,
    string? ApiKeyEnvironmentVariable = null);

/// <summary>
/// File-backed catalog of agent roles at &lt;Platform:DataDirectory&gt;/agent-catalog.json.
/// Crew syncs its embedded role profiles through the sync_agents MCP tool (source
/// "crew"); operators configure entries through the REST API (source "api");
/// Ai:AgentInstructions config seeds entries the catalog does not define yet
/// (source "config"). The MAF runtime resolves per-profile system prompts here —
/// a catalog entry wins over the static config value.
/// </summary>
public sealed class AgentCatalogStore
{
    private const string FileName = "agent-catalog.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _path;
    private readonly object _gate = new();
    private Dictionary<string, AgentCatalogEntry>? _entries;

    public AgentCatalogStore(string directory)
    {
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, FileName);
    }

    /// <summary>Normalized lookup key: lower-case, runs of non-alphanumerics collapsed to a single '-'.</summary>
    public static string NormalizeKey(string key)
    {
        var builder = new StringBuilder(key.Length);
        var pendingDash = false;
        foreach (var c in key.Trim())
        {
            if (char.IsLetterOrDigit(c))
            {
                builder.Append(char.ToLowerInvariant(c));
                pendingDash = false;
            }
            else if (builder.Length > 0 && !pendingDash)
            {
                builder.Append('-');
                pendingDash = true;
            }
        }
        if (builder.Length == 0)
        {
            throw new ArgumentException("An agent key must contain at least one letter or digit.", nameof(key));
        }
        return builder.ToString();
    }

    public IReadOnlyList<AgentCatalogEntry> Entries()
    {
        lock (_gate)
        {
            return Load().Values.OrderBy(e => e.Key, StringComparer.Ordinal).ToList();
        }
    }

    public AgentCatalogEntry? Get(string key)
    {
        lock (_gate)
        {
            return Load().TryGetValue(NormalizeKey(key), out var entry) ? entry : null;
        }
    }

    /// <summary>The catalog-defined system prompt for a profile, or null when the catalog does not define it.</summary>
    public string? InstructionsFor(string profileName) => Get(profileName)?.SystemPrompt;

    public AgentCatalogEntry Upsert(string key, AgentCatalogUpsertRequest body, string defaultSource)
    {
        lock (_gate)
        {
            var entries = Load();
            var entry = new AgentCatalogEntry(
                NormalizeKey(key),
                body.Name.Trim(),
                (body.Description ?? string.Empty).Trim(),
                body.SystemPrompt,
                string.IsNullOrWhiteSpace(body.Source) ? defaultSource : body.Source.Trim().ToLowerInvariant(),
                body.MaxTokens,
                body.MaxToolCalls,
                body.MaxCost,
                DateTimeOffset.UtcNow,
                body.PlaybookVolumes,
                BlankToNull(body.AiEndpoint),
                BlankToNull(body.AiModel),
                BlankToNull(body.ApiKeyEnvironmentVariable));
            entries[entry.Key] = entry;
            Save(entries);
            return entry;
        }
    }

    /// <summary>
    /// Replaces every <paramref name="source"/>-owned entry: upserts the given agents and
    /// removes same-source entries that are no longer listed, so a role removed from the
    /// crew catalog drops out of AWP. Config- and API-owned entries are never touched.
    /// </summary>
    public (int Upserted, IReadOnlyList<string> Removed) Sync(
        string source,
        IEnumerable<(string Key, string Name, string Description, string SystemPrompt, long? MaxTokens, int? MaxToolCalls, decimal? MaxCost)> agents)
    {
        lock (_gate)
        {
            var entries = Load();
            var wanted = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, name, description, prompt, maxTokens, maxToolCalls, maxCost) in agents)
            {
                // Budgets omitted by the sync keep the previously synced values so a crew refresh never wipes operator caps.
                var previous = entries.TryGetValue(NormalizeKey(key), out var prior) && prior.Source == source ? prior : null;
                var entry = new AgentCatalogEntry(
                    NormalizeKey(key), name.Trim(), description.Trim(), prompt, source,
                    maxTokens ?? previous?.MaxTokens, maxToolCalls ?? previous?.MaxToolCalls, maxCost ?? previous?.MaxCost,
                    DateTimeOffset.UtcNow, previous?.PlaybookVolumes);
                wanted.Add(entry.Key);
                entries[entry.Key] = entry;
            }
            var removed = entries
                .Where(pair => pair.Value.Source == source && !wanted.Contains(pair.Key))
                .Select(pair => pair.Key)
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToList();
            foreach (var key in removed)
            {
                entries.Remove(key);
            }
            Save(entries);
            return (wanted.Count, removed);
        }
    }

    public bool Delete(string key)
    {
        lock (_gate)
        {
            var entries = Load();
            if (!entries.Remove(NormalizeKey(key)))
            {
                return false;
            }
            Save(entries);
            return true;
        }
    }

    /// <summary>Seeds config-defined instructions into the catalog (source "config") for keys it does not define yet.</summary>
    public int SeedFromConfig(IEnumerable<KeyValuePair<string, string>> configEntries)
    {
        lock (_gate)
        {
            var entries = Load();
            var seeded = 0;
            foreach (var pair in configEntries)
            {
                if (string.IsNullOrWhiteSpace(pair.Value) || !TryNormalize(pair.Key, out var key) || entries.ContainsKey(key))
                {
                    continue;
                }
                entries[key] = new AgentCatalogEntry(key, DisplayName(key), string.Empty, pair.Value, "config", null, null, null, DateTimeOffset.UtcNow);
                seeded++;
            }
            if (seeded > 0)
            {
                Save(entries);
            }
            return seeded;
        }
    }

    /// <summary>
    /// Seeds entries missing from the live catalog from the bundled out-of-box default
    /// (AgentCatalog/agent-catalog.defaults.json, copied next to the app): a fresh install
    /// or a wiped data directory starts with the full persona set. Live entries always win.
    /// </summary>
    public int SeedFromDefault(string defaultCatalogPath)
    {
        if (!File.Exists(defaultCatalogPath))
        {
            return 0;
        }
        List<AgentCatalogEntry>? defaults;
        try
        {
            defaults = JsonSerializer.Deserialize<List<AgentCatalogEntry>>(File.ReadAllText(defaultCatalogPath), Json);
        }
        catch (JsonException)
        {
            return 0;
        }
        if (defaults is null || defaults.Count == 0)
        {
            return 0;
        }
        lock (_gate)
        {
            var entries = Load();
            var seeded = 0;
            foreach (var entry in defaults)
            {
                if (!TryNormalize(entry.Key, out var key) || entries.ContainsKey(key))
                {
                    continue;
                }
                entries[key] = entry with { Key = key };
                seeded++;
            }
            if (seeded > 0)
            {
                Save(entries);
            }
            return seeded;
        }
    }

    private static string? BlankToNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool TryNormalize(string key, out string normalized)
    {
        try
        {
            normalized = NormalizeKey(key);
            return true;
        }
        catch (ArgumentException)
        {
            normalized = string.Empty;
            return false;
        }
    }

    /// <summary>"solution-architect" → "Solution Architect" for config-seeded entries.</summary>
    private static string DisplayName(string normalizedKey) =>
        string.Join(' ', normalizedKey.Split('-', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => char.ToUpperInvariant(word[0]) + word[1..]));

    private Dictionary<string, AgentCatalogEntry> Load()
    {
        if (_entries is not null)
        {
            return _entries;
        }
        var loaded = new Dictionary<string, AgentCatalogEntry>(StringComparer.Ordinal);
        if (File.Exists(_path))
        {
            try
            {
                var file = JsonSerializer.Deserialize<List<AgentCatalogEntry>>(File.ReadAllText(_path), Json);
                if (file is not null)
                {
                    foreach (var entry in file)
                    {
                        if (TryNormalize(entry.Key, out var key))
                        {
                            loaded[key] = entry with { Key = key };
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // A corrupt catalog file starts empty rather than failing the host; config
                // seeds and crew syncs rebuild it.
            }
        }
        _entries = loaded;
        return _entries;
    }

    private void Save(Dictionary<string, AgentCatalogEntry> entries)
    {
        _entries = entries;
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(entries.Values, Json));
        File.Move(temporary, _path, overwrite: true);
    }
}