using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AgentPlatform.ControlPlane.Api.Auth;

/// <summary>
/// Turns a standalone-edition session bearer token into the request principal, using the same claim
/// shape the Windshift identity bridge produces (<c>platform_tenant</c>, role claims, actor kind) so the
/// existing <c>Auth</c> helpers and RBAC checks treat local and Windshift sessions identically. Tokens
/// the store cannot vouch for leave the request untouched, which downstream reads as anonymous.
/// </summary>
public sealed class SessionAuthenticationMiddleware
{
    public const string AuthenticationScheme = "AwpSession";

    private readonly RequestDelegate _next;

    public SessionAuthenticationMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context, SessionTokens tokens)
    {
        var header = context.Request.Headers.Authorization.FirstOrDefault();
        if (header is not null && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = header["Bearer ".Length..].Trim();
            if (token.StartsWith(SessionTokens.Prefix, StringComparison.Ordinal)
                && tokens.TryValidate(token, out var principal)
                && context.User.Identity?.IsAuthenticated != true)
            {
                var claims = new List<Claim>
                {
                    new(ClaimTypes.NameIdentifier, principal.Subject),
                    new(ClaimTypes.Name, principal.DisplayName),
                    new("platform_tenant", principal.Tenant),
                };
                claims.AddRange(principal.Roles.Select(role => new Claim(ClaimTypes.Role, role)));
                if (principal.SystemAdmin)
                {
                    claims.Add(new Claim("awp_system_admin", "true"));
                }

                context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, AuthenticationScheme));
            }
        }

        await _next(context);
    }
}

public static class SessionAuthenticationExtensions
{
    public static IApplicationBuilder UseSessionAuthentication(this IApplicationBuilder app) =>
        app.UseMiddleware<SessionAuthenticationMiddleware>();
}