using System.Net;
using System.Net.Http.Headers;
using AgentPlatform.ControlPlane.Api.Auth;
using Microsoft.AspNetCore.TestHost;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace AgentPlatform.IntegrationTests;

/// <summary>
/// Covers portal authentication end to end: the standalone local identity store (login, session
/// introspection, RBAC, user/group CRUD with last-admin guards) and the crewConnected edition
/// delegating identity to Windshift personal access tokens.
/// </summary>
public sealed class AuthApiTests
{
    private static readonly string[] ViewersRoles = ["WorkRequester"];

    private static readonly string[] OperatorsRoles = ["ProjectManager"];

    private static readonly List<string> PlannersGroup = ["planners"];

    private static readonly string[] AuditorsAndPlanners = ["Auditor", "ProjectManager"];

    private static readonly string[] AuditorsOnly = ["Auditor"];

    [Fact]
    public async Task AnonymousRequestsAreRejectedAndLoginIssuesWorkingSession()
    {
        using var factory = new AuthApiFactory();
        var client = factory.CreateClient();

        (await client.GetAsync("/api/v1/work-items")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var anonymousSession = await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/session");
        anonymousSession.GetProperty("authenticated").GetBoolean().Should().BeFalse();
        anonymousSession.GetProperty("requiresLogin").GetBoolean().Should().BeTrue();

        (await client.PostAsJsonAsync("/api/v1/auth/login", new { username = "admin", password = "wrong" }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var password = factory.Services.GetRequiredService<LocalIdentityStore>().SeedAdminPassword;
        password.Should().NotBeNullOrWhiteSpace();

        var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { username = "admin", password });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await login.Content.ReadFromJsonAsync<JsonElement>();
        var token = body.GetProperty("token").GetString()!;
        token.Should().StartWith("awp1.");

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        (await client.GetAsync("/api/v1/work-items")).StatusCode.Should().Be(HttpStatusCode.OK);

        var session = await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/session");
        session.GetProperty("authenticated").GetBoolean().Should().BeTrue();
        session.GetProperty("source").GetString().Should().Be("local");
        session.GetProperty("actor").GetString().Should().Be("admin");
        session.GetProperty("systemAdmin").GetBoolean().Should().BeTrue();
        session.GetProperty("canManageAccess").GetBoolean().Should().BeTrue();

        // A tampered token fails closed instead of authenticating.
        var tampered = factory.CreateClient();
        tampered.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token + "x");
        (await tampered.GetAsync("/api/v1/work-items")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task NonAdminSessionIsDeniedAccessManagementWithForbidden()
    {
        using var factory = new AuthApiFactory();
        var admin = await SignedInClientAsync(factory, "admin");
        await admin.PostAsJsonAsync("/api/v1/auth/groups", new { name = "viewers", roles = ViewersRoles });
        await admin.PostAsJsonAsync("/api/v1/auth/users", new
        {
            username = "viewer",
            displayName = "Viewer",
            password = "Str0ng!Passw0rd",
            groups = ViewersRoles,
        });

        var viewer = await SignedInClientAsync(factory, "viewer");
        (await viewer.GetAsync("/api/v1/auth/users")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.GetAsync("/api/v1/auth/groups")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var session = await viewer.GetFromJsonAsync<JsonElement>("/api/v1/auth/session");
        session.GetProperty("authenticated").GetBoolean().Should().BeTrue();
        session.GetProperty("canManageAccess").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task UserGroupCrudLifecycleRespectsLastAdminGuards()
    {
        using var factory = new AuthApiFactory();
        var admin = await SignedInClientAsync(factory, "admin");

        var group = await admin.PostAsJsonAsync("/api/v1/auth/groups", new { name = "planners", roles = OperatorsRoles });
        group.StatusCode.Should().Be(HttpStatusCode.OK);

        var user = await admin.PostAsJsonAsync("/api/v1/auth/users", new
        {
            username = "opal",
            displayName = "Opal",
            password = "Str0ng!Passw0rd",
            groups = PlannersGroup,
        });
        user.StatusCode.Should().Be(HttpStatusCode.OK);
        var created = await user.Content.ReadFromJsonAsync<JsonElement>();
        var userId = created.GetProperty("id").GetInt32();

        var users = await admin.GetFromJsonAsync<JsonElement[]>("/api/v1/auth/users");
        users.Should().Contain(u => u.GetProperty("username").GetString() == "opal");

        var disable = await admin.PutAsJsonAsync($"/api/v1/auth/users/{userId}", new { enabled = false });
        disable.StatusCode.Should().Be(HttpStatusCode.OK);
        (await disable.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("enabled").GetBoolean().Should().BeFalse();

        // The seeded platform-admins group is the only system-admin source: removing it would
        // lock everyone out, so the store refuses.
        (await admin.DeleteAsync("/api/v1/auth/groups/platform-admins")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.DeleteAsync($"/api/v1/auth/users/{userId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await admin.DeleteAsync("/api/v1/auth/groups/planners")).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task SelfPasswordChangeRequiresCurrentPasswordThenReplacesCredential()
    {
        using var factory = new AuthApiFactory();
        var store = factory.Services.GetRequiredService<LocalIdentityStore>();
        var admin = await SignedInClientAsync(factory, "admin");

        (await admin.PostAsJsonAsync("/api/v1/auth/change-password",
            new { currentPassword = "wrong", newPassword = "N3w!Passw0rd" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await admin.PostAsJsonAsync("/api/v1/auth/change-password",
            new { currentPassword = store.SeedAdminPassword, newPassword = "N3w!Passw0rd" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/login",
            new { username = "admin", password = store.SeedAdminPassword }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/login",
            new { username = "admin", password = "N3w!Passw0rd" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task CrewConnectedEditionRefusesLocalPasswordChange()
    {
        using var factory = new AuthApiFactory(crewConnected: true);
        var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { token = "crw-user-pat" });
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        (await client.PostAsJsonAsync("/api/v1/auth/change-password",
            new { currentPassword = "anything", newPassword = "whatever" }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task GroupRoleUpdateKeepsLastAdminGuardAndRejectsNonAdmins()
    {
        using var factory = new AuthApiFactory();
        var admin = await SignedInClientAsync(factory, "admin");

        // platform-admins is the only system-admin source: stripping it would lock everyone out.
        (await admin.PutAsJsonAsync("/api/v1/auth/groups/platform-admins", new { roles = Array.Empty<string>() }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var planners = await admin.PostAsJsonAsync("/api/v1/auth/groups", new { name = "planners", roles = OperatorsRoles });
        planners.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await admin.PutAsJsonAsync("/api/v1/auth/groups/planners", new { roles = AuditorsAndPlanners });
        updated.StatusCode.Should().Be(HttpStatusCode.OK);
        (await updated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("roles").EnumerateArray()
            .Select(e => e.GetString()).Should().BeEquivalentTo(["Auditor", "ProjectManager"]);

        await admin.PostAsJsonAsync("/api/v1/auth/users", new
        {
            username = "viewer",
            displayName = "Viewer",
            password = "Str0ng!Passw0rd",
            groups = PlannersGroup,
        });
        var viewer = await SignedInClientAsync(factory, "viewer");
        (await viewer.PutAsJsonAsync("/api/v1/auth/groups/planners", new { roles = AuditorsOnly }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task EnvSuppliedAdminPasswordSeedsWorkingCredential()
    {
        Environment.SetEnvironmentVariable("AWP_ADMIN_PASSWORD", "Env!Passw0rd");
        try
        {
            using var factory = new AuthApiFactory();
            var store = factory.Services.GetRequiredService<LocalIdentityStore>();
            store.SeedAdminPassword.Should().BeNull();

            (await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/login",
                new { username = "admin", password = "Env!Passw0rd" }))
                .StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            Environment.SetEnvironmentVariable("AWP_ADMIN_PASSWORD", null);
        }
    }

    [Fact]
    public async Task CrewConnectedEditionDelegatesIdentityToWindshift()
    {
        using var factory = new AuthApiFactory(crewConnected: true);
        var client = factory.CreateClient();

        // Windshift's password login never returns a bearer token, so credentials are refused
        // outright in crew mode; a personal access token is the sign-in path.
        (await client.PostAsJsonAsync("/api/v1/auth/login", new { username = "admin", password = "whatever" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var login = await client.PostAsJsonAsync("/api/v1/auth/login", new { token = "crw-user-pat" });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await login.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("source").GetString().Should().Be("windshift");
        body.GetProperty("token").GetString().Should().Be("crw-user-pat");

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "crw-user-pat");
        var session = await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/session");
        session.GetProperty("source").GetString().Should().Be("windshift");
        session.GetProperty("canManageAccess").GetBoolean().Should().BeFalse();
        session.GetProperty("roles").EnumerateArray().Select(e => e.GetString())
            .Should().Contain("ProjectManager");

        (await client.GetAsync("/api/v1/auth/users")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task CrewConnectedRejectsTokensWindshiftWillNotVouchFor()
    {
        var windshift = StubWindshift.Default();
        windshift.ValidateStatus = HttpStatusCode.InternalServerError;
        using var factory = new AuthApiFactory(crewConnected: true, windshift);

        (await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/login", new { token = "crw-bad" }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private static async Task<HttpClient> SignedInClientAsync(AuthApiFactory factory, string username)
    {
        var loginClient = factory.CreateClient();
        var password = username == "admin"
            ? factory.Services.GetRequiredService<LocalIdentityStore>().SeedAdminPassword!
            : "Str0ng!Passw0rd";

        var login = await loginClient.PostAsJsonAsync("/api/v1/auth/login", new { username, password });
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }
}

/// <summary>
/// Boots the real host with an isolated data directory and a chosen edition file. The stubbed
/// Windshift HttpClient keeps crew-mode tests hermetic.
/// </summary>
public sealed class AuthApiFactory : WebApplicationFactory<Program>
{
    public string DataDirectory { get; } = Path.Combine(Path.GetTempPath(), "awp-tests", Guid.NewGuid().ToString("N"));

    public StubWindshift Windshift { get; }

    public bool CrewConnected { get; }

    public AuthApiFactory(bool crewConnected = false, StubWindshift? windshift = null)
    {
        CrewConnected = crewConnected;
        Windshift = windshift ?? StubWindshift.Default();
        Directory.CreateDirectory(DataDirectory);
        File.WriteAllText(
            Path.Combine(DataDirectory, "edition.json"),
            JsonSerializer.Serialize(new { edition = crewConnected ? "crewConnected" : "standalone" }));
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Auth:DevHeaders", "false")
            .UseSetting("Orchestration:EnableFakeRuntime", "true")
            .UseSetting("Platform:DataDirectory", DataDirectory);

        if (CrewConnected)
        {
            builder.UseSetting("Identity:Mode", "windshift")
                .UseSetting("Identity:Windshift:BaseUrl", "http://windshift.test")
                .UseSetting("Identity:Windshift:ServiceToken", "svc-pat")
                .UseSetting("Identity:Windshift:TenantId", "default");
        }

        builder.ConfigureTestServices(services => services.AddSingleton<IHttpClientFactory>(Windshift));
    }
}