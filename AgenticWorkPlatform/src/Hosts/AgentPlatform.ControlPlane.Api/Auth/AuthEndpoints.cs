using System.Security.Claims;
using System.Text.Json.Serialization;
using AgentPlatform.ControlPlane.Api.Admin;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace AgentPlatform.ControlPlane.Api.Auth;

/// <summary>
/// Authentication and access management. The standalone edition authenticates against the local
/// identity store (users and groups mirroring the Windshift model) and issues self-contained
/// session tokens; the crewConnected edition delegates entirely to Windshift: the portal signs in
/// with a Windshift personal access token, which the identity bridge introspects on every request
/// (Windshift's password login is cookie-only by design, so no password-to-bearer path exists).
/// User and group management is standalone-only and system-admin-gated; in crewConnected mode
/// access is managed in Windshift.
/// </summary>
internal static class AuthEndpoints
{
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/auth/login", LoginAsync);
        api.MapGet("/auth/session", GetSessionAsync);
        api.MapPost("/auth/logout", () => Results.NoContent());
        api.MapGet("/auth/users", ListUsersAsync);
        api.MapPost("/auth/users", CreateUserAsync);
        api.MapPut("/auth/users/{id:int}", UpdateUserAsync);
        api.MapDelete("/auth/users/{id:int}", DeleteUserAsync);
        api.MapGet("/auth/groups", ListGroupsAsync);
        api.MapPost("/auth/groups", CreateGroupAsync);
        api.MapDelete("/auth/groups/{name}", DeleteGroupAsync);
        api.MapPost("/auth/change-password", ChangePasswordAsync);
        api.MapPut("/auth/groups/{name}", UpdateGroupAsync);
    }

    private static async Task<IResult> LoginAsync(
        LoginRequest body,
        LocalIdentityStore store,
        SessionTokens tokens,
        EditionStore editions,
        WindshiftIdentityResolver resolver,
        IOptions<WindshiftOptions> windshift,
        CancellationToken ct)
    {
        var edition = editions.Get();
        if (edition.IsCrewConnected)
        {
            // Windshift never returns a bearer token from its password login (cookie sessions
            // only), so crew sign-in carries the user's own Windshift PAT; the bridge introspects
            // it on every subsequent request, making Windshift the single source of truth.
            if (string.IsNullOrWhiteSpace(body.Token))
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "ValidationError",
                    detail: "crewConnected edition requires a Windshift personal access token (create one in Windshift under API tokens).");
            }

            var principal = await resolver.ResolveAsync(body.Token.Trim(), ct);
            if (principal is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "InvalidCredentials",
                    detail: "Windshift rejected the token or the introspection surface is unavailable.");
            }

            return Results.Ok(new LoginResponse(
                body.Token.Trim(),
                principal.Username,
                principal.Username,
                principal.Roles,
                principal.SystemAdmin,
                "windshift",
                windshift.Value.Windshift.TenantId,
                null));
        }

        var user = store.Authenticate(body.Username ?? "", body.Password ?? "");
        if (user is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "InvalidCredentials",
                detail: "Invalid username or password.");
        }

        var tenant = string.IsNullOrWhiteSpace(body.Tenant) ? "default" : body.Tenant.Trim();
        var token = tokens.Issue(user, tenant, store.RolesFor(user), store.HasSystemAdmin(user));
        return Results.Ok(new LoginResponse(
            token,
            user.Username,
            user.DisplayName,
            store.RolesFor(user),
            store.HasSystemAdmin(user),
            "local",
            tenant,
            DateTimeOffset.UtcNow.Add(SessionTokens.Lifetime)));
    }

    private static IResult GetSessionAsync(
        HttpContext http,
        EditionStore editions,
        IOptions<WindshiftOptions> windshift)
    {
        var status = editions.Status();
        var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
        var devHeader = configuration.GetValue<bool>("Auth:DevHeaders");
        var devActor = devHeader ? http.Request.Headers["X-Actor-Id"].FirstOrDefault() : null;
        if (!string.IsNullOrWhiteSpace(devActor))
        {
            return Results.Ok(new SessionResponse(
                true, false, devActor, devActor, [], true,
                "dev-header", status.Edition, windshift.Value.IsWindshift ? "windshift" : EditionSettings.StandaloneEdition, true));
        }

        var identity = http.User.Identity;
        if (identity?.IsAuthenticated != true)
        {
            return Results.Ok(new SessionResponse(
                false, true, null, null, [], false,
                "anonymous", status.Edition, windshift.Value.IsWindshift ? "windshift" : EditionSettings.StandaloneEdition, false));
        }

        var source = identity.AuthenticationType switch
        {
            "Windshift" => "windshift",
            SessionAuthenticationMiddleware.AuthenticationScheme => "local",
            _ => identity.AuthenticationType ?? "unknown",
        };
        var roles = http.User.FindAll(ClaimTypes.Role).Select(c => c.Value).Distinct(StringComparer.Ordinal).ToArray();
        var systemAdmin = http.User.HasClaim("awp_system_admin", "true") || http.User.HasClaim("windshift_system_admin", "true");
        var actor = http.User.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? http.User.FindFirst(ClaimTypes.Name)?.Value;
        var displayName = http.User.FindFirst(ClaimTypes.Name)?.Value ?? actor;
        return Results.Ok(new SessionResponse(
            true, false, actor, displayName, roles, systemAdmin,
            source, status.Edition, windshift.Value.IsWindshift ? "windshift" : EditionSettings.StandaloneEdition,
            CanManageAccess(http, editions)));
    }

    private static IResult ListUsersAsync(HttpContext http, LocalIdentityStore store, EditionStore editions)
    {
        var denied = RequireManageAccess(http, editions);
        if (denied is not null)
        {
            return denied;
        }

        return Results.Ok(store.ListUsers().Select(UserDto).ToArray());
    }

    private static IResult CreateUserAsync(HttpContext http, CreateUserRequest body, LocalIdentityStore store, EditionStore editions)
    {
        var denied = RequireManageAccess(http, editions);
        if (denied is not null)
        {
            return denied;
        }

        try
        {
            var user = store.CreateUser(body.Username, body.DisplayName ?? body.Username, body.Password, body.Groups ?? []);
            return Results.Ok(UserDto(user));
        }
        catch (ArgumentException e)
        {
            return ValidationProblem(e);
        }
    }

    private static IResult UpdateUserAsync(int id, HttpContext http, UpdateUserRequest body, LocalIdentityStore store, EditionStore editions)
    {
        var denied = RequireManageAccess(http, editions);
        if (denied is not null)
        {
            return denied;
        }

        try
        {
            var user = store.UpdateUser(id, body.DisplayName, body.Enabled, body.Groups, body.Password);
            return Results.Ok(UserDto(user));
        }
        catch (ArgumentException e)
        {
            return ValidationProblem(e);
        }
    }

    private static IResult DeleteUserAsync(int id, HttpContext http, LocalIdentityStore store, EditionStore editions)
    {
        var denied = RequireManageAccess(http, editions);
        if (denied is not null)
        {
            return denied;
        }

        var user = store.ListUsers().FirstOrDefault(u => u.Id == id);
        if (user is not null && user.Enabled && store.HasSystemAdmin(user))
        {
            var admins = store.ListUsers().Count(u => u.Enabled && store.HasSystemAdmin(u));
            if (admins <= 1)
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "ValidationError",
                    detail: "Cannot remove the last enabled system administrator.");
            }
        }

        try
        {
            store.DeleteUser(id);
            return Results.NoContent();
        }
        catch (ArgumentException e)
        {
            return ValidationProblem(e);
        }
    }

    private static IResult ListGroupsAsync(HttpContext http, LocalIdentityStore store, EditionStore editions)
    {
        var denied = RequireManageAccess(http, editions);
        if (denied is not null)
        {
            return denied;
        }

        return Results.Ok(store.ListGroups().Select(GroupDto).ToArray());
    }

    private static IResult CreateGroupAsync(HttpContext http, CreateGroupRequest body, LocalIdentityStore store, EditionStore editions)
    {
        var denied = RequireManageAccess(http, editions);
        if (denied is not null)
        {
            return denied;
        }

        try
        {
            return Results.Ok(GroupDto(store.CreateGroup(body.Name, body.Roles ?? [])));
        }
        catch (ArgumentException e)
        {
            return ValidationProblem(e);
        }
    }

    private static IResult DeleteGroupAsync(string name, HttpContext http, LocalIdentityStore store, EditionStore editions)
    {
        var denied = RequireManageAccess(http, editions);
        if (denied is not null)
        {
            return denied;
        }

        var group = store.ListGroups().FirstOrDefault(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase));
        if (group is not null
            && group.Roles.Contains("system.admin", StringComparer.OrdinalIgnoreCase)
            && !store.KeepsSystemAdminAfterRemovingGroup(name))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "ValidationError",
                detail: $"Deleting '{name}' would leave no enabled system administrator.");
        }

        try
        {
            store.DeleteGroup(name);
            return Results.NoContent();
        }
        catch (ArgumentException e)
        {
            return ValidationProblem(e);
        }
    }

    /// <summary>
    /// Self-service password change for the standalone store, mirroring Windshift's
    /// /auth/change-password: the current password must be presented. crewConnected deployments
    /// manage passwords in Windshift, so the endpoint refuses there.
    /// </summary>
    private static IResult ChangePasswordAsync(
        HttpContext http,
        ChangePasswordRequest body,
        LocalIdentityStore store,
        EditionStore editions)
    {
        if (editions.Get().IsCrewConnected)
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Forbidden",
                detail: "Passwords are managed in Windshift in the crewConnected edition.");
        }

        var username = http.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (http.User.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(username))
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(body.NewPassword))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "ValidationError",
                detail: "A new password is required.");
        }

        try
        {
            store.ChangePassword(username, body.CurrentPassword ?? "", body.NewPassword);
            return Results.NoContent();
        }
        catch (ArgumentException e)
        {
            return ValidationProblem(e);
        }
    }

    /// <summary>Replaces a group's role list, keeping the last-system-admin invariant intact.</summary>
    private static IResult UpdateGroupAsync(
        string name,
        HttpContext http,
        UpdateGroupRequest body,
        LocalIdentityStore store,
        EditionStore editions)
    {
        var denied = RequireManageAccess(http, editions);
        if (denied is not null)
        {
            return denied;
        }

        var group = store.ListGroups().FirstOrDefault(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase));
        if (group is not null
            && group.Roles.Contains("system.admin", StringComparer.OrdinalIgnoreCase)
            && !(body.Roles ?? []).Contains("system.admin", StringComparer.OrdinalIgnoreCase)
            && !store.KeepsSystemAdminAfterRemovingGroup(name))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "ValidationError",
                detail: $"Removing system.admin from '{name}' would leave no enabled system administrator.");
        }

        try
        {
            return Results.Ok(GroupDto(store.UpdateGroup(name, body.Roles ?? [])));
        }
        catch (ArgumentException e)
        {
            return ValidationProblem(e);
        }
    }

    /// <summary>
    /// Access management lives in the standalone identity store and is reserved for system
    /// administrators (or the development header); in crewConnected mode Windshift owns users and
    /// groups, so the endpoints refuse instead of shadowing an external directory.
    /// </summary>
    private static IResult? RequireManageAccess(HttpContext http, EditionStore editions)
    {
        if (CanManageAccess(http, editions))
        {
            return null;
        }

        if (editions.Get().IsCrewConnected)
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Forbidden",
                detail: "Access is managed by Windshift in the crewConnected edition.");
        }

        // Authenticated but not a system administrator: 403, not 401, so the portal keeps the
        // session instead of bouncing the user back to the sign-in dialog.
        return http.User.Identity?.IsAuthenticated == true
            ? Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Forbidden",
                detail: "Access management requires a system administrator.")
            : Results.Unauthorized();
    }

    private static bool CanManageAccess(HttpContext http, EditionStore editions)
    {
        var configuration = http.RequestServices.GetRequiredService<IConfiguration>();
        if (configuration.GetValue<bool>("Auth:DevHeaders") && http.Request.Headers.ContainsKey("X-Actor-Id"))
        {
            return true;
        }

        if (editions.Get().IsCrewConnected)
        {
            return false;
        }

        return http.User.Identity?.IsAuthenticated == true
            && (http.User.HasClaim("awp_system_admin", "true") || http.User.HasClaim("windshift_system_admin", "true"));
    }

    private static IResult ValidationProblem(ArgumentException e) =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "ValidationError", detail: e.Message);

    private static UserDto UserDto(LocalUser user) => new(
        user.Id, user.Username, user.DisplayName, user.Enabled, user.Groups, user.CreatedAt);

    private static GroupDto GroupDto(LocalGroup group) => new(group.Name, group.Roles);
}

/// <summary>Sign-in payload: username/password for the local store, or a Windshift PAT in crewConnected mode.</summary>
internal sealed record LoginRequest(
    [property: JsonPropertyName("username")] string? Username,
    [property: JsonPropertyName("password")] string? Password,
    [property: JsonPropertyName("token")] string? Token,
    [property: JsonPropertyName("tenant")] string? Tenant = null);

internal sealed record LoginResponse(
    [property: JsonPropertyName("token")] string Token,
    [property: JsonPropertyName("actor")] string Actor,
    [property: JsonPropertyName("displayName")] string DisplayName,
    [property: JsonPropertyName("roles")] IReadOnlyList<string> Roles,
    [property: JsonPropertyName("systemAdmin")] bool SystemAdmin,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("tenant")] string Tenant,
    [property: JsonPropertyName("expiresAt")] DateTimeOffset? ExpiresAt);

internal sealed record SessionResponse(
    [property: JsonPropertyName("authenticated")] bool Authenticated,
    [property: JsonPropertyName("requiresLogin")] bool RequiresLogin,
    [property: JsonPropertyName("actor")] string? Actor,
    [property: JsonPropertyName("displayName")] string? DisplayName,
    [property: JsonPropertyName("roles")] IReadOnlyList<string> Roles,
    [property: JsonPropertyName("systemAdmin")] bool SystemAdmin,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("edition")] string Edition,
    [property: JsonPropertyName("authMode")] string AuthMode,
    [property: JsonPropertyName("canManageAccess")] bool CanManageAccess);

internal sealed record CreateUserRequest(
    [property: JsonPropertyName("username")] string Username,
    [property: JsonPropertyName("displayName")] string? DisplayName,
    [property: JsonPropertyName("password")] string Password,
    [property: JsonPropertyName("groups")] List<string>? Groups);

internal sealed record UpdateUserRequest(
    [property: JsonPropertyName("displayName")] string? DisplayName,
    [property: JsonPropertyName("enabled")] bool? Enabled,
    [property: JsonPropertyName("groups")] List<string>? Groups,
    [property: JsonPropertyName("password")] string? Password);

internal sealed record CreateGroupRequest(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("roles")] List<string>? Roles);

internal sealed record ChangePasswordRequest(
    [property: JsonPropertyName("currentPassword")] string? CurrentPassword,
    [property: JsonPropertyName("newPassword")] string NewPassword);

internal sealed record UpdateGroupRequest(
    [property: JsonPropertyName("roles")] List<string>? Roles);

internal sealed record UserDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("username")] string Username,
    [property: JsonPropertyName("displayName")] string DisplayName,
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("groups")] List<string> Groups,
    [property: JsonPropertyName("createdAt")] DateTimeOffset CreatedAt);

internal sealed record GroupDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("roles")] List<string> Roles);

/// <summary>Startup logging helper kept as a LoggerMessage delegate (CA1848) for the host's hot path.</summary>
internal static class StartupLog
{
    private static readonly Action<Microsoft.Extensions.Logging.ILogger, string?, Exception?> LogSeededAdmin =
        Microsoft.Extensions.Logging.LoggerMessage.Define<string?>(
            Microsoft.Extensions.Logging.LogLevel.Warning, new Microsoft.Extensions.Logging.EventId(100, "SeededAdminPassword"),
            "Standalone identity store seeded user 'admin' with generated password {Password}; sign in and change it under Administration > Access.");

    public static void LogSeededAdminPassword(Microsoft.Extensions.Logging.ILogger logger, string password) =>
        LogSeededAdmin(logger, password, null);

    private static readonly Action<Microsoft.Extensions.Logging.ILogger, int, string?, Exception?> ModelsFileLoaded =
        Microsoft.Extensions.Logging.LoggerMessage.Define<int, string?>(
            Microsoft.Extensions.Logging.LogLevel.Information, new Microsoft.Extensions.Logging.EventId(101, "ModelsFileLoaded"),
            "Loaded {ProviderCount} AI model provider(s) from {Path}; agents may name these models directly.");

    private static readonly Action<Microsoft.Extensions.Logging.ILogger, string?, string?, Exception?> ModelsFileUnusable =
        Microsoft.Extensions.Logging.LoggerMessage.Define<string?, string?>(
            Microsoft.Extensions.Logging.LogLevel.Warning, new Microsoft.Extensions.Logging.EventId(102, "ModelsFileUnusable"),
            "AI models file {Path} unusable: {Error}");

    public static void LogModelsFileLoaded(Microsoft.Extensions.Logging.ILogger logger, int providerCount, string? path) =>
        ModelsFileLoaded(logger, providerCount, path, null);

    public static void LogModelsFileUnusable(Microsoft.Extensions.Logging.ILogger logger, string? path, string? error) =>
        ModelsFileUnusable(logger, path, error, null);
}