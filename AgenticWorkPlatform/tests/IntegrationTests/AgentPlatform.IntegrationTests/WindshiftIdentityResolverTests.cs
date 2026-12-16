using System.Net;
using System.Security.Claims;
using System.Text;
using AgentPlatform.ControlPlane.Api.Auth;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentPlatform.IntegrationTests;

/// <summary>
/// Resolver-level coverage of the single introspection surface
/// (IDENTITY-AND-AUTHORIZATION.md §3.3 item 1, §7 OAuth audit attribution):
/// POST /rest/api/v2/auth/introspect is called with the service credential and the
/// token to resolve in the body; every failure mode denies authentication.
/// </summary>
public sealed class WindshiftIdentityResolverTests
{
    private const string UserToken = "crw_user_access_token";
    private const string PatToken = "ws_pat_token";
    private const string ServiceToken = "svc-pat";

    private const string IntrospectWithHuman = """
        {"data":{"active":true,"user_id":100,"username":"client-agent-100","email":null,"is_agent":true,
         "on_behalf_of":{"user_id":42,"username":"alice","email":"alice@example.com"},
         "has_system_admin":false,
         "permissions":["workspace.admin"],
         "groups":[{"id":1,"name":"support-supervisors"}]}}
        """;

    private const string IntrospectDirect = """
        {"data":{"active":true,"user_id":42,"username":"alice","is_agent":false,
         "has_system_admin":false,"permissions":[],"groups":[]}}
        """;

    private const string IntrospectGroupMember = """
        {"data":{"active":true,"user_id":7,"username":"bob","is_agent":false,
         "has_system_admin":false,"permissions":[],"groups":[{"id":2,"name":"AgenticWorkPlatform"}]}}
        """;

    [Fact]
    public async Task IntrospectionAnswerYieldsPrincipalWithHumanAndMappedRoles()
    {
        var handler = new ResolverStubHandler
        {
            IntrospectResponse = ResolverStubHandler.Json(HttpStatusCode.OK, IntrospectWithHuman),
        };
        var resolver = Resolver(handler);

        var principal = await resolver.ResolveAsync(UserToken, CancellationToken.None);

        principal.Should().NotBeNull();
        principal!.UserId.Should().Be(100);
        principal.Username.Should().Be("client-agent-100");
        principal.IsAgent.Should().BeTrue();
        principal.HumanUserId.Should().Be(42);
        principal.HumanUsername.Should().Be("alice");
        principal.SystemAdmin.Should().BeFalse();
        // workspace.admin -> ProjectManager/AgentOperator; support-supervisors -> ActionApprover/DeliverableAcceptor.
        principal.Roles.Should().Contain("ProjectManager");
        principal.Roles.Should().Contain("AgentOperator");
        principal.Roles.Should().Contain("ActionApprover");
        principal.Roles.Should().Contain("DeliverableAcceptor");

        // One call on the bearer mount, authenticated with the service credential, with the
        // token to resolve in the body.
        handler.IntrospectCalls.Should().Be(1);
        handler.Requests.Should().Contain(r =>
            r.Path == "/rest/api/v2/auth/introspect" &&
            r.Authorization == $"Bearer {ServiceToken}" &&
            r.Body.Contains(UserToken, StringComparison.Ordinal));
    }

    [Fact]
    public async Task DefaultPlatformGroupMembershipYieldsBaselineRoles()
    {
        var handler = new ResolverStubHandler
        {
            IntrospectResponse = ResolverStubHandler.Json(HttpStatusCode.OK, IntrospectGroupMember),
        };
        var resolver = Resolver(handler);

        var principal = await resolver.ResolveAsync(PatToken, CancellationToken.None);

        principal.Should().NotBeNull();
        // Membership in the Windshift default group is the baseline platform authorization;
        // governance (approver) roles stay gated by Windshift permissions, not by the group.
        principal!.Roles.Should().BeEquivalentTo(["WorkRequester", "ProjectManager", "AgentOperator"]);
    }

    [Fact]
    public async Task IntrospectionNotFoundDeniesAuthentication()
    {
        // Stub default: the introspection surface answers 404, like a Windshift build without it.
        var handler = new ResolverStubHandler();
        var resolver = Resolver(handler);

        var principal = await resolver.ResolveAsync(PatToken, CancellationToken.None);

        principal.Should().BeNull();
        handler.IntrospectCalls.Should().Be(1);
    }

    [Fact]
    public async Task NonJsonIntrospectionDeniesAuthentication()
    {
        var handler = new ResolverStubHandler
        {
            IntrospectResponse = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html>proxy error page</html>", Encoding.UTF8, "text/html"),
            },
        };
        var resolver = Resolver(handler);

        var principal = await resolver.ResolveAsync(PatToken, CancellationToken.None);

        principal.Should().BeNull();
    }

    [Fact]
    public async Task InactiveIntrospectionFailsClosed()
    {
        var handler = new ResolverStubHandler
        {
            IntrospectResponse = ResolverStubHandler.Json(HttpStatusCode.OK, """{"data":{"active":false}}"""),
        };
        var resolver = Resolver(handler);

        var principal = await resolver.ResolveAsync("crw_revoked_token", CancellationToken.None);

        principal.Should().BeNull();
    }

    [Fact]
    public async Task UnreachableWindshiftFailsClosed()
    {
        var handler = new ResolverStubHandler { ThrowOnAll = true };
        var resolver = Resolver(handler);

        var principal = await resolver.ResolveAsync(UserToken, CancellationToken.None);

        principal.Should().BeNull();
    }

    [Fact]
    public async Task ToClaimsPrincipalEmitsHumanClaimsForAgentCallers()
    {
        var handler = new ResolverStubHandler
        {
            IntrospectResponse = ResolverStubHandler.Json(HttpStatusCode.OK, IntrospectWithHuman),
        };
        var resolver = Resolver(handler);

        var principal = await resolver.ResolveAsync(UserToken, CancellationToken.None);
        var claims = resolver.ToClaimsPrincipal(principal!);

        claims.FindFirst("windshift_human")?.Value.Should().Be("alice");
        claims.FindFirst("windshift_human_id")?.Value.Should().Be("42");
        claims.FindFirst("actor_kind")?.Value.Should().Be("agent");
        claims.FindFirst("windshift_user")?.Value.Should().Be("client-agent-100");
        claims.FindFirst("platform_tenant")?.Value.Should().Be("default");
        claims.FindFirst(ClaimTypes.NameIdentifier)?.Value.Should().Be("100");
    }

    [Fact]
    public async Task ToClaimsPrincipalOmitsHumanClaimsForDirectCallers()
    {
        var handler = new ResolverStubHandler
        {
            IntrospectResponse = ResolverStubHandler.Json(HttpStatusCode.OK, IntrospectDirect),
        };
        var resolver = Resolver(handler);

        var principal = await resolver.ResolveAsync(PatToken, CancellationToken.None);
        var claims = resolver.ToClaimsPrincipal(principal!);

        claims.FindFirst("windshift_human").Should().BeNull();
        claims.FindFirst("windshift_human_id").Should().BeNull();
        claims.FindFirst("actor_kind").Should().BeNull();
    }

    private static WindshiftIdentityResolver Resolver(ResolverStubHandler handler) =>
        new(new StubHttpClientFactory(handler), Options.Create(new WindshiftOptions
        {
            Mode = "windshift",
            Windshift = new WindshiftSettings
            {
                BaseUrl = "http://windshift.test",
                ServiceToken = "svc-pat",
                TenantId = "default",
                CacheSeconds = 300,
            },
        }), NullLogger<WindshiftIdentityResolver>.Instance);
}

/// <summary>Stubs the Windshift bearer mount for resolver tests.</summary>
internal sealed class ResolverStubHandler : HttpMessageHandler
{
    public List<(string Path, string? Authorization, string Body)> Requests { get; } = [];

    public int IntrospectCalls { get; private set; }

    /// <summary>Response for POST /rest/api/v2/auth/introspect; null = 404 (Windshift without the surface).</summary>
    public HttpResponseMessage? IntrospectResponse { get; set; }

    /// <summary>Simulates Windshift being unreachable (transport error on every call).</summary>
    public bool ThrowOnAll { get; set; }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
        Requests.Add((path, request.Headers.Authorization?.ToString(), body));

        if (ThrowOnAll)
        {
            throw new HttpRequestException("windshift unreachable");
        }

        if (path.EndsWith("/rest/api/v2/auth/introspect", StringComparison.Ordinal))
        {
            IntrospectCalls++;
            return IntrospectResponse ?? Json(HttpStatusCode.NotFound, "{}");
        }

        return Json(HttpStatusCode.NotFound, "{}");
    }
}

internal sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler);
}