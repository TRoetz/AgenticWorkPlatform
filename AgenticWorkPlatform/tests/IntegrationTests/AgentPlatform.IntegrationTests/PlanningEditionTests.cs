using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace AgentPlatform.IntegrationTests;

/// <summary>
/// Edition-aware planning project registry and administration status: standalone keeps projects
/// under AWP control, crewConnected sources them from Windshift workspaces (falling back to the
/// AWP registry when the service token is missing), and the CrewAI endpoint flags track live
/// configuration — unset is informational, half-configured is not "configured".
/// </summary>
public sealed class PlanningEditionTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static readonly object[] ProjectAgents = [new { profileName = "arch", version = "1" }];
    private static readonly object[] ProjectPackages = [new { id = "p1", objective = "audit", agentProfile = "arch" }];
    private static readonly string[] ProjectCriteria = ["done"];
    private const string WindshiftBaseUrl = "http://windshift.test";

    private static (string TokenVar, string CrewKeyVar) UniqueVars() =>
        ($"AWP_EDITION_IT_TOKEN_{Guid.NewGuid():N}", $"AWP_EDITION_IT_CREWKEY_{Guid.NewGuid():N}");

    private static void WriteEdition(string directory, string edition, string tokenVar, string crewKeyVar)
    {
        Directory.CreateDirectory(directory);
        var payload = new
        {
            edition,
            windshift = new
            {
                baseUrl = (string?)WindshiftBaseUrl,
                serviceTokenEnvironmentVariable = tokenVar,
                tenantId = "default",
            },
            crew = new
            {
                apiBaseUrl = (string?)null,
                mcpUrl = (string?)null,
                apiKeyEnvironmentVariable = crewKeyVar,
            },
        };
        File.WriteAllText(
            Path.Combine(directory, "edition.json"),
            JsonSerializer.Serialize(payload, JsonOptions));
    }

    private sealed class EditionApiFactory(StubWindshift windshift) : WebApplicationFactory<Program>
    {
        public string DataDirectory { get; } = Path.Combine(Path.GetTempPath(), "awp-tests", Guid.NewGuid().ToString("N"));

        protected override void ConfigureWebHost(IWebHostBuilder builder) =>
            builder.UseSetting("Auth:DevHeaders", "true")
                .UseSetting("Orchestration:EnableFakeRuntime", "true")
                .UseSetting("Platform:DataDirectory", DataDirectory)
                .ConfigureTestServices(services => services.AddSingleton<IHttpClientFactory>(windshift));
    }

    private static HttpClient Client(EditionApiFactory factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Actor-Id", "planner");
        client.DefaultRequestHeaders.Add("X-Tenant-Id", "t-edition");
        return client;
    }

    private static async Task<string> CreateProjectAsync(HttpClient client, string tenant)
    {
        var response = await client.PostAsJsonAsync("/api/v1/projects", new
        {
            tenantId = tenant,
            name = "Edition Project",
            description = "d",
            agents = ProjectAgents,
            plan = new
            {
                packages = ProjectPackages,
                maxParallelism = 1,
            },
            acceptanceCriteria = ProjectCriteria,
        });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var dto = await response.Content.ReadFromJsonAsync<JsonElement>();
        return dto.GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task StandaloneEditionSourcesAwpProjectsAndRejectsWindshiftTags()
    {
        var windshift = StubWindshift.Default();
        var (tokenVar, crewKeyVar) = UniqueVars();
        using var factory = new EditionApiFactory(windshift);
        WriteEdition(factory.DataDirectory, "standalone", tokenVar, crewKeyVar);
        // A service token in the environment must not flip a standalone deployment to Windshift.
        Environment.SetEnvironmentVariable(tokenVar, "ws-pat");
        try
        {
            var client = Client(factory);
            var projectId = await CreateProjectAsync(client, "t-edition");

            var options = await client.GetFromJsonAsync<JsonElement>("/api/v1/planning/project-options");
            options.GetProperty("edition").GetString().Should().Be("standalone");
            options.GetProperty("activeSource").GetString().Should().Be("awp");
            options.GetProperty("items").EnumerateArray()
                .Select(item => item.GetProperty("id").GetString())
                .Should().Contain(projectId);

            var created = await client.PostAsJsonAsync("/api/v1/planning/sessions", new
            {
                title = "Standalone discovery",
                detail = "standard",
                projectId,
                projectSource = "awp",
            });
            created.StatusCode.Should().Be(HttpStatusCode.Created);
            var session = await created.Content.ReadFromJsonAsync<JsonElement>();
            session.GetProperty("projectId").GetString().Should().Be(projectId);
            session.GetProperty("projectSource").GetString().Should().Be("awp");

            var rejected = await client.PostAsJsonAsync("/api/v1/planning/sessions", new
            {
                title = "Windshift tagged",
                detail = "standard",
                projectId = "7",
                projectSource = "windshift",
            });
            rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        finally
        {
            Environment.SetEnvironmentVariable(tokenVar, null);
        }
    }

    [Fact]
    public async Task CrewLinkedEditionSourcesWindshiftWorkspacesAndValidatesTags()
    {
        var windshift = StubWindshift.Default();
        var (tokenVar, crewKeyVar) = UniqueVars();
        using var factory = new EditionApiFactory(windshift);
        WriteEdition(factory.DataDirectory, "crewConnected", tokenVar, crewKeyVar);
        Environment.SetEnvironmentVariable(tokenVar, "ws-pat");
        try
        {
            var client = Client(factory);

            var options = await client.GetFromJsonAsync<JsonElement>("/api/v1/planning/project-options");
            options.GetProperty("edition").GetString().Should().Be("crewConnected");
            options.GetProperty("activeSource").GetString().Should().Be("windshift");
            options.GetProperty("windshiftConfigured").GetBoolean().Should().BeTrue();
            options.GetProperty("items").EnumerateArray().Single().GetProperty("name").GetString()
                .Should().Be("Crew Workspace");

            var created = await client.PostAsJsonAsync("/api/v1/planning/sessions", new
            {
                title = "Crew discovery",
                detail = "standard",
                projectId = "7",
                projectSource = "windshift",
            });
            created.StatusCode.Should().Be(HttpStatusCode.Created);
            var session = await created.Content.ReadFromJsonAsync<JsonElement>();
            var sessionId = session.GetProperty("id").GetString()!;
            session.GetProperty("projectId").GetString().Should().Be("7");

            var retagged = await client.PutAsJsonAsync($"/api/v1/planning/sessions/{sessionId}/project", new { projectId = "7" });
            retagged.StatusCode.Should().Be(HttpStatusCode.OK);

            var unknown = await client.PutAsJsonAsync($"/api/v1/planning/sessions/{sessionId}/project", new { projectId = "99" });
            unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var body = await unknown.Content.ReadFromJsonAsync<JsonElement>();
            body.GetProperty("detail").GetString().Should().Contain("not found");

            var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/admin/edition");
            status.GetProperty("windshiftConfigured").GetBoolean().Should().BeTrue();
            status.GetProperty("identityBridgeActive").GetBoolean().Should().BeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable(tokenVar, null);
        }
    }

    [Fact]
    public async Task CrewLinkedEditionFallsBackToAwpWithoutServiceToken()
    {
        var windshift = StubWindshift.Default();
        var (tokenVar, crewKeyVar) = UniqueVars();
        using var factory = new EditionApiFactory(windshift);
        WriteEdition(factory.DataDirectory, "crewConnected", tokenVar, crewKeyVar);
        try
        {
            var client = Client(factory);

            var options = await client.GetFromJsonAsync<JsonElement>("/api/v1/planning/project-options");
            options.GetProperty("activeSource").GetString().Should().Be("awp");
            options.GetProperty("windshiftConfigured").GetBoolean().Should().BeFalse();

            var status = await client.GetFromJsonAsync<JsonElement>("/api/v1/admin/edition");
            status.GetProperty("identityBridgeActive").GetBoolean().Should().BeFalse();

            var rejected = await client.PostAsJsonAsync("/api/v1/planning/sessions", new
            {
                title = "Windshift tagged",
                detail = "standard",
                projectId = "7",
                projectSource = "windshift",
            });
            rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        finally
        {
            Environment.SetEnvironmentVariable(tokenVar, null);
        }
    }

    [Fact]
    public async Task CrewEndpointStatusCountsHalfConfiguredConnectionsAsMissing()
    {
        var windshift = StubWindshift.Default();
        var (tokenVar, crewKeyVar) = UniqueVars();
        using var factory = new EditionApiFactory(windshift);
        WriteEdition(factory.DataDirectory, "crewConnected", tokenVar, crewKeyVar);
        try
        {
            var client = Client(factory);

            var initial = await client.GetFromJsonAsync<JsonElement>("/api/v1/admin/edition");
            initial.GetProperty("crewConfigured").GetBoolean().Should().BeFalse();

            var partial = await client.PutAsJsonAsync("/api/v1/admin/edition", new
            {
                crewApiBaseUrl = "http://crew.test",
                crewMcpUrl = "http://crew.test/mcp",
            });
            partial.StatusCode.Should().Be(HttpStatusCode.OK);
            var partialStatus = await partial.Content.ReadFromJsonAsync<JsonElement>();
            // URLs without the API-key environment cannot authenticate; not "configured".
            partialStatus.GetProperty("crewConfigured").GetBoolean().Should().BeFalse();
            partialStatus.GetProperty("crewApiKeyConfigured").GetBoolean().Should().BeFalse();

            Environment.SetEnvironmentVariable(crewKeyVar, "crew-key");
            var complete = await client.GetFromJsonAsync<JsonElement>("/api/v1/admin/edition");
            complete.GetProperty("crewConfigured").GetBoolean().Should().BeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable(crewKeyVar, null);
        }
    }
}