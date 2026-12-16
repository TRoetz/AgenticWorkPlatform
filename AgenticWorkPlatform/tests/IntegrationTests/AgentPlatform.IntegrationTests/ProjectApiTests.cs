using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;

namespace AgentPlatform.IntegrationTests;

public sealed class ProjectApiTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _factory;

    private static readonly string[] UnproducibleDeliverables = ["never-produced.json"];

    public ProjectApiTests(ApiFactory factory) => _factory = factory;

    private HttpClient Client(string actor = "alice", string? tenant = null)
    {
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Add("X-Actor-Id", actor);
        if (tenant is not null)
        {
            c.DefaultRequestHeaders.Add("X-Tenant-Id", tenant);
        }

        return c;
    }

    private static object Body(
        string tenantId = "t1",
        string name = "Portal rebuild",
        object[]? agents = null,
        object? plan = null,
        string[]? criteria = null,
        bool autopilot = false) => new
    {
        tenantId,
        name,
        description = "Rebuild the customer portal.",
        agents = agents ??
        [
            new { profileName = "planner", version = "1.0", systemPrompt = "You are the planner." },
            new { profileName = "developer", version = "1.0", systemPrompt = (string?)null },
        ],
        plan = plan ?? new
        {
            packages = new object[]
            {
                new { id = "planner", objective = "Draft the migration plan.", agentProfile = "planner" },
                new { id = "developer", objective = "Implement the migration.", agentProfile = "developer", dependsOn = new[] { "planner" } },
            },
            maxParallelism = 1,
        },
        acceptanceCriteria = criteria ?? ["Migration plan and code delivered."],
        autopilot,
    };

    private static async Task<string> CreateProjectAsync(HttpClient client, object? body = null)
    {
        var response = await client.PostAsJsonAsync("/api/v1/projects", body ?? Body());
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var dto = await response.Content.ReadFromJsonAsync<JsonElement>();
        return dto.GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task Autopilot_flag_round_trips_through_create_and_update()
    {
        var client = Client();
        var created = await client.PostAsJsonAsync("/api/v1/projects", Body(autopilot: true));
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var dto = await created.Content.ReadFromJsonAsync<JsonElement>();
        dto.GetProperty("autopilot").GetBoolean().Should().BeTrue();
        var id = dto.GetProperty("id").GetString()!;
        var version = dto.GetProperty("version").GetInt64();

        var update = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/projects/{id}")
        {
            Content = JsonContent.Create(Body(autopilot: false)),
        };
        update.Headers.TryAddWithoutValidation("If-Match", version.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var updated = await client.SendAsync(update);
        updated.StatusCode.Should().Be(HttpStatusCode.OK);
        var after = await updated.Content.ReadFromJsonAsync<JsonElement>();
        after.GetProperty("autopilot").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Unauthenticated_requests_are_rejected()
    {
        var response = await _factory.CreateClient().PostAsJsonAsync("/api/v1/projects", Body());
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Create_get_list_roundtrip_works()
    {
        var c = Client(tenant: "t1");
        var id = await CreateProjectAsync(c);

        var get = await c.GetAsync($"/api/v1/projects/{id}");
        get.StatusCode.Should().Be(HttpStatusCode.OK);
        get.Headers.ETag!.Tag.Should().NotBeNullOrEmpty();
        var dto = await get.Content.ReadFromJsonAsync<JsonElement>();
        dto.GetProperty("name").GetString().Should().Be("Portal rebuild");
        dto.GetProperty("version").GetInt64().Should().Be(0);
        dto.GetProperty("agents").GetArrayLength().Should().Be(2);

        var list = await c.GetFromJsonAsync<JsonElement[]>("/api/v1/projects?tenantId=t1");
        list.Should().Contain(p => p.GetProperty("id").GetString() == id);
    }

    [Fact]
    public async Task Update_requires_if_match_and_rejects_stale_versions()
    {
        var c = Client(tenant: "t1");
        var id = await CreateProjectAsync(c);

        var noEtag = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/projects/{id}") { Content = JsonContent.Create(Body(name: "Renamed")) };
        (await c.SendAsync(noEtag)).StatusCode.Should().Be((HttpStatusCode)428);

        var stale = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/projects/{id}")
        {
            Content = JsonContent.Create(Body(name: "Stale")),
        };
        stale.Headers.Add("If-Match", "\"0\"");
        (await c.SendAsync(stale)).StatusCode.Should().Be(HttpStatusCode.OK);

        var again = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/projects/{id}")
        {
            Content = JsonContent.Create(Body(name: "Even staler")),
        };
        again.Headers.Add("If-Match", "\"0\"");
        (await c.SendAsync(again)).StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);

        var current = await c.GetFromJsonAsync<JsonElement>($"/api/v1/projects/{id}");
        current.GetProperty("name").GetString().Should().Be("Stale");
        current.GetProperty("version").GetInt64().Should().Be(1);
    }

    [Fact]
    public async Task Cross_tenant_access_is_hidden()
    {
        var owner = Client(tenant: "t1");
        var id = await CreateProjectAsync(owner);

        var other = Client(actor: "bob", tenant: "t2");
        (await other.GetAsync($"/api/v1/projects/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var put = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/projects/{id}") { Content = JsonContent.Create(Body(tenantId: "t2")) };
        put.Headers.Add("If-Match", "\"0\"");
        (await other.SendAsync(put)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var list = await other.GetFromJsonAsync<JsonElement[]>("/api/v1/projects?tenantId=t2");
        list.Should().NotContain(p => p.GetProperty("id").GetString() == id);
    }

    [Theory]
    [InlineData("bad id!")]
    [InlineData("has.dot")]
    public async Task Invalid_package_configuration_is_rejected(string packageId)
    {
        var c = Client(tenant: "t1");
        var body = Body(plan: new
        {
            packages = new object[] { new { id = packageId, objective = "Do work.", agentProfile = "planner" } },
            maxParallelism = 1,
        });

        var response = await c.PostAsJsonAsync("/api/v1/projects", body);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Package_referencing_unknown_agent_profile_is_rejected()
    {
        var c = Client(tenant: "t1");
        var body = Body(plan: new
        {
            packages = new object[] { new { id = "p1", objective = "Do work.", agentProfile = "ghost" } },
            maxParallelism = 1,
        });

        var response = await c.PostAsJsonAsync("/api/v1/projects", body);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        payload.GetProperty("errors").GetProperty("agents").GetArrayLength().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task More_than_fifty_packages_is_rejected()
    {
        var c = Client(tenant: "t1");
        var agents = Enumerable.Range(0, 51).Select(i => (object)new { profileName = $"agent{i}", version = "1.0", systemPrompt = (string?)null }).ToArray();
        var packages = Enumerable.Range(0, 51)
            .Select(i => (object)new { id = $"pkg{i}", objective = "Do work.", agentProfile = $"agent{i}" })
            .ToArray();
        var body = Body(agents: agents, plan: new { packages, maxParallelism = 1 });

        var response = await c.PostAsJsonAsync("/api/v1/projects", body);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Empty_acceptance_criteria_is_rejected()
    {
        var c = Client(tenant: "t1");
        var response = await c.PostAsJsonAsync("/api/v1/projects", Body(criteria: Array.Empty<string>()));
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        payload.GetProperty("errors").GetProperty("acceptanceCriteria").GetArrayLength().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Required_deliverables_must_be_producible()
    {
        var c = Client(tenant: "t1");
        var body = Body(plan: new
        {
            packages = new object[] { new { id = "p1", objective = "Do work.", agentProfile = "planner" } },
            maxParallelism = 1,
            requiredDeliverables = UnproducibleDeliverables,
        });

        var response = await c.PostAsJsonAsync("/api/v1/projects", body);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Orchestrate_project_creates_work_item_and_completes_run()
    {
        var c = Client("bob", "t1");
        var id = await CreateProjectAsync(c);

        var response = await c.PostAsJsonAsync($"/api/v1/projects/{id}/orchestrate", new { });
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);

        // The run executes in the background; poll the work item list for the created item.
        var workItem = await WaitForProjectItemAsync(c, id);
        workItem.GetProperty("state").GetString().Should().Be("AwaitingAcceptance");
        workItem.GetProperty("version").GetInt64().Should().BeGreaterThan(0);

        var itemId = workItem.GetProperty("id").GetString()!;
        var runResponse = await c.GetAsync($"/api/v1/work-items/{itemId}/orchestration");
        runResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var run = await runResponse.Content.ReadFromJsonAsync<JsonElement>();
        run.GetProperty("run").GetProperty("outcome").GetString().Should().Be("completed");

        var itemResponse = await c.GetAsync($"/api/v1/work-items/{itemId}");
        itemResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Delete_project_cascades_work_items_and_pending_gates()
    {
        var c = Client("bob", "t1");
        var id = await CreateProjectAsync(c);
        (await c.PostAsJsonAsync($"/api/v1/projects/{id}/orchestrate", new { })).StatusCode.Should().Be(HttpStatusCode.Accepted);
        var itemId = (await WaitForProjectItemAsync(c, id)).GetProperty("id").GetString()!;

        var delete = await c.DeleteAsync($"/api/v1/projects/{id}");
        delete.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await delete.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("deletedWorkItems").GetInt32().Should().Be(1);

        (await c.GetAsync($"/api/v1/projects/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await c.GetAsync($"/api/v1/work-items/{itemId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Delete_project_requires_authentication()
    {
        var c = Client("bob", "t1");
        var id = await CreateProjectAsync(c);
        var anonymous = _factory.CreateClient();
        (await anonymous.DeleteAsync($"/api/v1/projects/{id}")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    /// <summary>Waits for the background project run to attach a completed work item to the project.</summary>
    private static async Task<JsonElement> WaitForProjectItemAsync(HttpClient client, string projectId)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var items = await (await client.GetAsync("/api/v1/work-items")).Content.ReadFromJsonAsync<JsonElement>();
            var match = items.EnumerateArray().FirstOrDefault(i => i.GetProperty("projectId").GetString() == projectId);
            if (match.ValueKind == JsonValueKind.Object && match.GetProperty("state").GetString() == "AwaitingAcceptance")
            {
                return match;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException($"Project {projectId} did not produce a completed work item in time.");
    }
}