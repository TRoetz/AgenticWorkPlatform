using System.ComponentModel;
using System.Text.Json;
using AgentPlatform.ControlPlane.Api.AgentCatalog;
using ModelContextProtocol.Server;

/// <summary>
/// MCP tool surface for the agent role catalog, mirroring the REST endpoints in
/// AgentEndpoints. Crew syncs its embedded role profiles through sync_agents; the
/// SDK constructs a fresh instance per invocation, so the constructor takes only
/// singletons and every method opens its own DI scope.
/// </summary>
[McpServerToolType]
public sealed class AgentTools(IServiceProvider services, IHttpContextAccessor httpContextAccessor)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [McpServerTool(Name = "list_agent_definitions")]
    [Description("Lists the configured agent roles (key, name, description, source, per-persona budget caps, updatedAt); system prompts are not included. Requires the ProjectManager, Auditor or WorkRequester role.")]
    public string ListAgents()
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        _ = Auth.Resolve(http) ?? throw new UnauthorizedAccessException("Unauthenticated.");
        if (!Auth.HasRole(http, "ProjectManager", "Auditor", "WorkRequester"))
        {
            throw new InvalidOperationException("Forbidden: one of ProjectManager, Auditor or WorkRequester is required to list agent definitions.");
        }
        var entries = scope.ServiceProvider.GetRequiredService<AgentCatalogStore>().Entries();
        return JsonSerializer.Serialize(
            entries.Select(e => new { key = e.Key, name = e.Name, description = e.Description, source = e.Source, maxTokens = e.MaxTokens, maxToolCalls = e.MaxToolCalls, maxCost = e.MaxCost, updatedAt = e.UpdatedAt }), Json);
    }

    [McpServerTool(Name = "sync_agents")]
    [Description("Replaces the platform's crew-synced agent catalog: upserts every given role (key, name, description, systemPrompt, optional budget caps) and removes crew-source entries not listed. Budgets omitted on a sync keep the previously synced caps. Requires the ProjectManager role. Returns JSON {upserted, removed}.")]
    public string SyncAgents(SyncAgentsArgs args)
    {
        using var scope = services.CreateScope();
        var http = McpResults.NewContext(scope.ServiceProvider, RequireIncoming());
        _ = Auth.Resolve(http) ?? throw new UnauthorizedAccessException("Unauthenticated.");
        if (!Auth.HasRole(http, "ProjectManager"))
        {
            throw new InvalidOperationException("Forbidden: the ProjectManager role is required to sync agents.");
        }
        if (args?.Agents is null || args.Agents.Count == 0)
        {
            throw new InvalidOperationException("ValidationFailed: at least one agent is required.");
        }
        var agents = args.Agents.Select(a => (
            Key: a.Key,
            Name: a.Name ?? string.Empty,
            Description: a.Description ?? string.Empty,
            SystemPrompt: a.SystemPrompt ?? string.Empty,
            MaxTokens: a.MaxTokens,
            MaxToolCalls: a.MaxToolCalls,
            MaxCost: a.MaxCost)).ToList();
        var (upserted, removed) = scope.ServiceProvider.GetRequiredService<AgentCatalogStore>().Sync("crew", agents);
        return JsonSerializer.Serialize(new { upserted, removed }, Json);
    }

    private HttpContext RequireIncoming() => httpContextAccessor.HttpContext
        ?? throw new InvalidOperationException("No incoming HTTP context.");

    public sealed class SyncAgentsArgs
    {
        [Description("The full crew role catalog to sync into AWP.")]
        public List<AgentSpec> Agents { get; set; } = [];
    }

    public sealed class AgentSpec
    {
        [Description("Agent role key, e.g. solution_architect (normalized to solution-architect).")]
        public string Key { get; set; } = string.Empty;

        [Description("Display name, e.g. 'Solution Architect'.")]
        public string Name { get; set; } = string.Empty;

        [Description("Short description of the role.")]
        public string? Description { get; set; }

        [Description("The full system prompt: the shared team protocol plus the role persona.")]
        public string SystemPrompt { get; set; } = string.Empty;

        [Description("Optional per-persona token cap for this role; omit or null for unlimited.")]
        public long? MaxTokens { get; set; }

        [Description("Optional per-persona tool-call cap; omit or null for unlimited.")]
        public int? MaxToolCalls { get; set; }

        [Description("Optional per-persona cost cap; omit or null for unlimited.")]
        public decimal? MaxCost { get; set; }
    }
}