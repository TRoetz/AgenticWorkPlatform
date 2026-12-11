using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace AgentPlatform.IntegrationTests;

/// <summary>
/// Covers the Windshift identity bridge (IDENTITY-AND-AUTHORIZATION.md §3.2, ADR-0005):
/// bearer resolution, role/tenant mapping, fail-closed behavior, caching, and mode gating.
/// </summary>
public sealed class WindshiftBridgeTests
{
    private const string Token = "ws-pat-test-token";

    private static WindshiftApiFactory Factory(StubWindshift windshift) =>
        new windshift;

    [Fact]
    public async Task BridgedIdentityGetsMappedRolesAndTenant()
    {
        var windshift = StubWindshift.Default();
        using var factory = Factory(windshift);
        var client = factory.CreateClient();

        // support-supervisors maps to ActionApprover/DeliverableAcceptor -> autopilot toggle allowed.
        var response = await client.PutAsJsonAsync("/api/v1/autopilot", new { enabled = true });
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // Tenant claim is enforced: the configured tenant lists fine, another tenant is rejected.
        (await client.GetAsync("/api/v1/work-items")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/v1/work-items?tenantId=other-tenant")).StatusCode.Should().NotBe(HttpStatusCode.OK);

        windshift.ValidateCalls.Should().Be(1);
        windshift.Paths.Should().Contain(p => p.EndsWith("/api/users/42/permissions"));
        windshift.Paths.Should().Contain(p => p.EndsWith("/api/users/42/groups"));
    }

    [Fact]
    public async Task IdentityWithoutRolesIsAuthenticatedButDenies()
    {
        var windshift = StubWindshift.Default();
        windshift.PermissionsJson = """{"has_system_admin":false,"global_permissions":[]}""";
        windshift.GroupsJson = """{"groups":[]}""";
        using var factory = Factory(windshift);
        var client = AuthenticatedClient(factory);

        var response = await client.PutAsJsonAsync("/api/v1/autopilot", new { enabled = true });
        // Authenticated (not 401) but the role gate denies.
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task UnvalidatableTokenFailsClosed()
    {
        var windshift = StubWindshift.Default();
        windshift.ValidateStatus = HttpStatusCode.InternalServerError;
        using var factory = Factory(windshift);
        var client = AuthenticatedClient(factory);

        var response = await client.PutAsJsonAsync("/api/v1/autopilot", new { enabled = true });
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task StandaloneModeIgnoresWindshiftTokens()
    {
        var windshift = StubWindshift.Default();
        using var factory = new WindshiftApiFactory(windshift, mode: "standalone");
        var client = AuthenticatedClient(factory);

        var response = await client.PutAsJsonAsync("/api/v1/autopilot", new { enabled = true });
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        windshift.ValidateCalls.Should().Be(0);
    }

    [Fact]
    public async Task ResolutionIsCachedPerToken()
    {
        var windshift = StubWindshift.Default();
        using var factory = Factory(windshift);
        var client = AuthenticatedClient(factory);

        (await client.GetAsync("/api/v1/autopilot")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/v1/autopilot")).StatusCode.Should().Be(HttpStatusCode.OK);

        windshift.ValidateCalls.Should().Be(1);
    }

    private static HttpClient AuthenticatedClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return client;
    }
}

public sealed class WindshiftApiFactory(StubWindshift windshift, string mode = "windshift") : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder) =>
        builder.UseSetting("Auth:DevHeaders", "false")
            .UseSetting("Orchestration:EnableFakeRuntime", "true")
            .UseSetting("Platform:DataDirectory", Path.Combine(Path.GetTempPath(), "awp-tests", Guid.NewGuid().ToString("N")))
            .UseSetting("Identity:Mode", mode)
            .UseSetting("Identity:Windshift:BaseUrl", "http://windshift.test")
            .UseSetting("Identity:Windshift:ServiceToken", "svc-pat")
            .UseSetting("Identity:Windshift:TenantId", "default")
            .UseSetting("Identity:Windshift:CacheSeconds", "300")
            .ConfigureTestServices(services => services.AddSingleton<IHttpClientFactory>(windshift));
}

/// <summary>Stands in for the "windshift" HttpClient: routes by path, counts validate calls.</summary>
public sealed class StubWindshift : IHttpClientFactory
{
    public int ValidateCalls { get; private set; }

    public List<string> Paths { get; } = [];

    public HttpStatusCode ValidateStatus { get; set; } = HttpStatusCode.OK;

    public string PermissionsJson { get; set; } =
        """{"has_system_admin":false,"global_permissions":["workspace.admin"],"workspace_permissions":{}}""";

    public string GroupsJson { get; set; } =
        """{"groups":[{"id":1,"name":"support-supervisors"}]}""";

    public static StubWindshift Default() => new();

    public HttpClient CreateClient(string name) => new(new Handler(this));

    private sealed class Handler(StubWindshift owner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            owner.Paths.Add(path);

            string json;
            HttpStatusCode status;
            if (path.EndsWith("/api-tokens/validate"))
            {
                owner.ValidateCalls++;
                status = owner.ValidateStatus;
                json = status == HttpStatusCode.OK
                    ? """{"valid":true,"user_id":42,"username":"alice","auth_method":"pat"}"""
                    : "{}";
            }
            else if (path.Contains("/permissions"))
            {
                status = HttpStatusCode.OK;
                json = owner.PermissionsJson;
            }
            else if (path.Contains("/groups"))
            {
                status = HttpStatusCode.OK;
                json = owner.GroupsJson;
            }
            else
            {
                status = HttpStatusCode.NotFound;
                json = "{}";
            }

            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }
}