using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AgentPlatform.ControlPlane.Api.Auth;

/// <summary>
/// Applies Windshift-issued bearer credentials to the request principal when
/// <c>Identity:Mode</c> is <c>windshift</c> (IDENTITY-AND-AUTHORIZATION.md §3.2): the resolved
/// Windshift identity becomes the tenant-claim-bearing principal the existing RBAC helpers read.
/// Inert in standalone mode, so the Entra/dev-header paths are untouched. Fails closed: a token
/// Windshift cannot vouch for leaves the request anonymous.
/// </summary>
public sealed class WindshiftAuthenticationMiddleware
{
    private readonly RequestDelegate _next;

    public WindshiftAuthenticationMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context)
    {
        var options = context.RequestServices.GetRequiredService<IOptions<WindshiftOptions>>().Value;
        if (options.IsWindshift &&
            context.User.Identity?.IsAuthenticated != true &&
            TryReadBearer(context.Request, out var token))
        {
            var resolver = context.RequestServices.GetRequiredService<WindshiftIdentityResolver>();
            var principal = await resolver.ResolveAsync(token!, context.RequestAborted);
            if (principal is not null)
            {
                context.User = resolver.ToClaimsPrincipal(principal);
            }
        }

        await _next(context);
    }

    private static bool TryReadBearer(HttpRequest request, out string? token)
    {
        token = null;
        var header = request.Headers.Authorization.FirstOrDefault();
        if (header is null || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        token = header["Bearer ".Length..].Trim();
        return token.Length > 0;
    }
}

public static class WindshiftAuthenticationExtensions
{
    public static IApplicationBuilder UseWindshiftAuthentication(this IApplicationBuilder app) =>
        app.UseMiddleware<WindshiftAuthenticationMiddleware>();
}