using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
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
/// <param name="UserId">Windshift user id — the token's own user (an agent user for crw_ tokens).</param>
/// <param name="Username">Windshift username.</param>
/// <param name="IsAgent">True for OAuth-minted (crw_) tokens: Windshift binds those to a per-(client,user) agent user.</param>
/// <param name="Roles">AWP app roles derived from Windshift permissions and group memberships.</param>
/// <param name="SystemAdmin">Windshift system.admin, emitted for auditing.</param>
/// <param name="HumanUserId">Agent callers only: the Windshift user id of the human behind the token (spec §7 OAuth audit attribution), else null.</param>
/// <param name="HumanUsername">Agent callers only: the username of the human behind the token, else null.</param>
public sealed record WindshiftPrincipal(
    long UserId,
    string Username,
    bool IsAgent,
    IReadOnlyList<string> Roles,
    bool SystemAdmin,
    long? HumanUserId = null,
    string? HumanUsername = null);

/// <summary>
/// Resolves a Windshift bearer token to an AWP principal through the single introspection
/// surface (design §3.3 item 1): POST /rest/api/v2/auth/introspect on the bearer mount,
/// authenticated with the service PAT (identity:introspect scope) and carrying the token to
/// resolve in the body — identity, agent/human linkage, effective permissions and groups in
/// one call (IDENTITY-AND-AUTHORIZATION.md §1.6, §2.2 Option A). Fails closed: any transport
/// or parse error resolves to null, never to a partially-authenticated principal.
/// </summary>
public sealed class WindshiftIdentityResolver
{
    private static readonly Action<ILogger, Exception?> LogResolutionFailed = LoggerMessage.Define(
        LogLevel.Warning, new EventId(1, "WindshiftResolutionFailed"),
        "Windshift identity resolution failed; treating token as unauthenticated.");

    private static readonly Action<ILogger, Exception?> LogIntrospectUnavailable = LoggerMessage.Define(
        LogLevel.Debug, new EventId(2, "WindshiftIntrospectUnavailable"),
        "Windshift introspection surface unavailable; denying authentication.");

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
            // The Windshift default group for this platform (seeded by the Windshift migration
            // 20261216_default_agenticworkplatform_group): membership is the baseline platform
            // authorization; governance roles stay gated by the Windshift permissions above.
            // Deployments with a differently named group map it through Identity:Windshift:RoleMap.
            ["AgenticWorkPlatform"] = ["WorkRequester", "ProjectManager", "AgentOperator"],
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
            var principal = await TryIntrospectAsync(token, settings, ct);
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

        // Spec §7 (OAuth audit attribution): crw_ access tokens ride on a per-(client,user)
        // agent user; assert the human behind the token so audit can join agent -> human.
        if (principal.HumanUserId is long humanUserId)
        {
            claims.Add(new Claim("windshift_human_id", humanUserId.ToString(CultureInfo.InvariantCulture)));
        }

        if (!string.IsNullOrEmpty(principal.HumanUsername))
        {
            claims.Add(new Claim("windshift_human", principal.HumanUsername));
        }

        if (principal.SystemAdmin)
        {
            claims.Add(new Claim("windshift_system_admin", "true"));
        }

        claims.AddRange(principal.Roles.Distinct().Select(role => new Claim(ClaimTypes.Role, role)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Windshift"));
    }

    /// <summary>
    /// Calls the single introspection surface (POST /rest/api/v2/auth/introspect, design
    /// §3.3 item 1) with the service credential; the token to resolve rides in the body.
    /// Returns null when the surface is absent (404/405), answers something that is not the
    /// contract's envelope, is unreachable, or vouches that the token is inactive — every
    /// one of those denies authentication rather than widening it.
    /// </summary>
    private async Task<WindshiftPrincipal?> TryIntrospectAsync(
        string token, WindshiftSettings settings, CancellationToken ct)
    {
        try
        {
            var client = _httpClientFactory.CreateClient("windshift");
            using var request = new HttpRequestMessage(
                HttpMethod.Post, settings.BaseUrl!.TrimEnd('/') + "/rest/api/v2/auth/introspect");
            request.Headers.Authorization = new("Bearer", settings.ServiceToken);
            request.Content = JsonContent.Create(new { token });
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                LogIntrospectUnavailable(_logger, new HttpRequestException(
                    $"introspect answered {(int)response.StatusCode} {response.StatusCode}"));
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            IntrospectEnvelope envelope;
            try
            {
                envelope = await JsonSerializer.DeserializeAsync<IntrospectEnvelope>(stream, Json, ct)
                    ?? throw new JsonException("empty introspection envelope");
            }
            catch (JsonException)
            {
                // Not JSON, or not shaped like the contract (proxy error page, older build):
                // treat as unavailable.
                return null;
            }

            var payload = envelope.Data;
            if (payload is null || payload.Active is not true)
            {
                // The surface vouched that the token is not active: fail closed.
                return null;
            }

            if (payload.UserId is not long userId)
            {
                // An active token without a user id is unusable; refuse rather than guess.
                return null;
            }

            var username = payload.Username ?? $"user-{userId}";
            // Trust Windshift's is_agent, keeping the crw_ prefix heuristic as a belt-and-braces.
            var isAgent = payload.IsAgent || token.StartsWith("crw_", StringComparison.Ordinal);

            var keys = new List<string>(payload.Permissions ?? []);
            if (payload.HasSystemAdmin && !keys.Contains("system.admin", StringComparer.OrdinalIgnoreCase))
            {
                keys.Add("system.admin");
            }

            if (payload.Groups is { Count: > 0 })
            {
                keys.AddRange(payload.Groups.Select(g => g.Name));
            }

            // on_behalf_of carries the human behind an agent user (oauth_refresh_tokens join,
            // spec §1.4 caveat / §7 audit attribution); null for direct callers.
            var human = payload.OnBehalfOf;
            return new WindshiftPrincipal(
                userId,
                username,
                isAgent,
                MapRoles(keys),
                payload.HasSystemAdmin,
                human?.UserId,
                human?.Username);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Unreachable or broken introspection surface: deny, never fall through.
            LogResolutionFailed(_logger, ex);
            return null;
        }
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

    private static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private sealed record IntrospectEnvelope(
        [property: JsonPropertyName("data")] IntrospectPayload? Data);

    private sealed record IntrospectPayload(
        [property: JsonPropertyName("active")] bool? Active,
        [property: JsonPropertyName("user_id")] long? UserId,
        [property: JsonPropertyName("username")] string? Username,
        [property: JsonPropertyName("email")] string? Email,
        [property: JsonPropertyName("is_agent")] bool IsAgent,
        [property: JsonPropertyName("has_system_admin")] bool HasSystemAdmin,
        [property: JsonPropertyName("permissions")] List<string>? Permissions,
        [property: JsonPropertyName("groups")] List<GroupEntry>? Groups,
        [property: JsonPropertyName("on_behalf_of")] OnBehalfOfPayload? OnBehalfOf);

    private sealed record OnBehalfOfPayload(
        [property: JsonPropertyName("user_id")] long? UserId,
        [property: JsonPropertyName("username")] string? Username);

    internal sealed record GroupEntry(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("name")] string Name);
}