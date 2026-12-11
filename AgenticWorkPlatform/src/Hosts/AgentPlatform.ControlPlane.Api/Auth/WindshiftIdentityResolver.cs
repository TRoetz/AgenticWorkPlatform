using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using System.Globalization;
using Microsoft.Extensions.Options;

namespace AgentPlatform.ControlPlane.Api.Auth;

/// <summary>Resolved Windshift principal mapped onto AWP claims.</summary>
/// <param name="UserId">Windshift user id.</param>
/// <param name="Username">Windshift username.</param>
/// <param name="IsAgent">True for OAuth-minted (crw_) tokens: Windshift binds those to a per-(client,user) agent user.</param>
/// <param name="Roles">AWP app roles derived from Windshift permissions and group memberships.</param>
/// <param name="SystemAdmin">Windshift system.admin, emitted for auditing.</param>
public sealed record WindshiftPrincipal(
    long UserId,
    string Username,
    bool IsAgent,
    IReadOnlyList<string> Roles,
    bool SystemAdmin);

/// <summary>
/// Resolves a Windshift bearer token to an AWP principal by composing Windshift's existing
/// introspection surfaces (IDENTITY-AND-AUTHORIZATION.md §1.6, §2.2 Option A):
/// validate -> /users/{id}/permissions -> /users/{id}/groups. Fails closed: any transport or
/// parse error resolves to null, never to a partially-authenticated principal.
/// </summary>
public sealed class WindshiftIdentityResolver
{
    private static readonly Action<ILogger, Exception?> LogResolutionFailed = LoggerMessage.Define(
        LogLevel.Warning, new EventId(1, "WindshiftResolutionFailed"),
        "Windshift identity resolution failed; treating token as unauthenticated.");

    internal static readonly IReadOnlyDictionary<string, string[]> DefaultRoleMap =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["system.admin"] =
            [
                "WorkRequester", "ActionApprover", "PlanApprover", "DeliverableAcceptor",
                "Auditor", "ProjectManager", "AgentOperator", "AgentCatalogManager",
            ],
            ["workspace.admin"] = ["ProjectManager", "AgentOperator"],
            ["workspace.create"] = ["WorkRequester"],
            // IDENTITY-AND-AUTHORIZATION.md §4: supervisors are the approval-gate assignee pool.
            ["support-supervisors"] = ["ActionApprover", "DeliverableAcceptor"],
        };

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly WindshiftOptions _options;
    private readonly ILogger<WindshiftIdentityResolver> _logger;
    private readonly ConcurrentDictionary<string, (WindshiftPrincipal Principal, DateTimeOffset ExpiresAt)> _cache = new();

    public WindshiftIdentityResolver(
        IHttpClientFactory httpClientFactory,
        IOptions<WindshiftOptions> options,
        ILogger<WindshiftIdentityResolver> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<WindshiftPrincipal?> ResolveAsync(string token, CancellationToken ct)
    {
        var settings = _options.Windshift;
        var cacheKey = Hash(token);
        if (_cache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return cached.Principal;
        }

        try
        {
            var principal = await ResolveUncachedAsync(token, settings, ct);
            if (principal is not null)
            {
                _cache[cacheKey] = (principal, DateTimeOffset.UtcNow.AddSeconds(Math.Max(1, settings.CacheSeconds)));
            }

            return principal;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Fail closed: a broken or hostile Windshift must not widen access.
            LogResolutionFailed(_logger, ex);
            return null;
        }
    }

    public ClaimsPrincipal ToClaimsPrincipal(WindshiftPrincipal principal)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, principal.UserId.ToString(CultureInfo.InvariantCulture)),
            new(ClaimTypes.Name, principal.Username),
            new("windshift_user", principal.Username),
            new("platform_tenant", _options.Windshift.TenantId),
        };
        if (principal.IsAgent)
        {
            claims.Add(new Claim("actor_kind", "agent"));
        }

        if (principal.SystemAdmin)
        {
            claims.Add(new Claim("windshift_system_admin", "true"));
        }

        claims.AddRange(principal.Roles.Distinct().Select(role => new Claim(ClaimTypes.Role, role)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Windshift"));
    }

    private async Task<WindshiftPrincipal?> ResolveUncachedAsync(string token, WindshiftSettings settings, CancellationToken ct)
    {
        var validate = await GetJsonAsync<ValidatePayload>("/api/api-tokens/validate", token, settings, ct);
        if (validate is null || !validate.Valid)
        {
            return null;
        }

        long userId = validate.UserId;
        var username = validate.Username ?? $"user-{userId}";
        // crw_ access tokens are bound to a per-(client,user) agent user (spec §1.4 caveat).
        var isAgent = token.StartsWith("crw_", StringComparison.Ordinal) ||
            string.Equals(validate.AuthMethod, "oauth", StringComparison.OrdinalIgnoreCase);

        var perms = await GetJsonAsync<PermissionsPayload>($"/api/users/{userId}/permissions", settings.ServiceToken!, settings, ct);
        var groups = await GetJsonAsync<GroupsPayload>($"/api/users/{userId}/groups", settings.ServiceToken!, settings, ct);
        if (perms is null || groups is null)
        {
            // The service credential cannot see this user's grants; refuse rather than
            // authenticate someone whose authorization we could not read.
            return null;
        }

        var keys = new List<string>(perms.GlobalPermissions ?? []);

        if (perms.HasSystemAdmin && !keys.Contains("system.admin", StringComparer.OrdinalIgnoreCase))
        {
            keys.Add("system.admin");
        }

        if (groups.Groups is { Count: > 0 })
        {
            keys.AddRange(groups.Groups.Select(g => g.Name));
        }

        return new WindshiftPrincipal(userId, username, isAgent, MapRoles(keys), perms.HasSystemAdmin);
    }

    private string[] MapRoles(IEnumerable<string> keys)
    {
        var map = new Dictionary<string, string[]>(DefaultRoleMap, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, roles) in _options.Windshift.RoleMap)
        {
            map[key] = roles;
        }

        return keys.Where(map.ContainsKey).SelectMany(key => map[key]).Distinct(StringComparer.Ordinal).ToArray();
    }

    private async Task<T?> GetJsonAsync<T>(string path, string bearerToken, WindshiftSettings settings, CancellationToken ct)
        where T : class
    {
        var client = _httpClientFactory.CreateClient("windshift");
        using var request = new HttpRequestMessage(HttpMethod.Get, settings.BaseUrl!.TrimEnd('/') + path);
        request.Headers.Authorization = new("Bearer", bearerToken);
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonSerializer.DeserializeAsync<T>(stream, Json, ct);
    }

    private static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private sealed record ValidatePayload(
        [property: JsonPropertyName("valid")] bool Valid,
        [property: JsonPropertyName("user_id")] long UserId,
        [property: JsonPropertyName("username")] string? Username,
        [property: JsonPropertyName("auth_method")] string? AuthMethod);

    private sealed record PermissionsPayload(
        [property: JsonPropertyName("has_system_admin")] bool HasSystemAdmin,
        [property: JsonPropertyName("global_permissions")] List<string>? GlobalPermissions);

    private sealed record GroupsPayload(
        [property: JsonPropertyName("groups")] List<GroupEntry>? Groups);

    internal sealed record GroupEntry(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("name")] string Name);
}