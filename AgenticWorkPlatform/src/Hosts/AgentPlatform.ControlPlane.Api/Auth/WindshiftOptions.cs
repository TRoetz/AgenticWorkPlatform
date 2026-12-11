namespace AgentPlatform.ControlPlane.Api.Auth;

/// <summary>
/// Identity mode switch from the Windshift identity design (IDENTITY-AND-AUTHORIZATION.md §2):
/// <c>standalone</c> keeps Entra/dev-header auth as today; <c>windshift</c> accepts Windshift-issued
/// credentials through the bridge. See ADR-0005.
/// </summary>
public sealed class WindshiftOptions
{
    public const string SectionName = "Identity";

    public string Mode { get; set; } = "standalone";

    public WindshiftSettings Windshift { get; set; } = new();

    public bool IsWindshift => string.Equals(Mode, "windshift", StringComparison.OrdinalIgnoreCase);
}

public sealed class WindshiftSettings
{
    /// <summary>Root URL of the Windshift instance, e.g. https://windshift.internal.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// PAT of the AWP service (agent) user. Windshift gates /users/{id}/permissions and
    /// /users/{id}/groups to self-or-admin callers, so this identity needs system.admin there.
    /// </summary>
    public string? ServiceToken { get; set; }

    /// <summary>Tenant claimed for every bridged identity, preserving row-filtered isolation.</summary>
    public string TenantId { get; set; } = "default";

    /// <summary>TTL for resolved-principal caching, keyed by token hash.</summary>
    public int CacheSeconds { get; set; } = 60;

    /// <summary>
    /// Windshift key (global permission key or group name) to AWP app roles, additive over
    /// <see cref="WindshiftIdentityResolver.DefaultRoleMap"/>.
    /// </summary>
    public Dictionary<string, string[]> RoleMap { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}