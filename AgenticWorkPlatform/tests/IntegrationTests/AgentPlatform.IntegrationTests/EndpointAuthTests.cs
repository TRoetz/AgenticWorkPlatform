using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;

namespace AgentPlatform.IntegrationTests;

/// <summary>Goals are scoped to the tenant of their project, and the StepFlow proxy never trusts anonymous callers.</summary>
public sealed class EndpointAuthTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory _api;

    public EndpointAuthTests(ApiFactory api) => _api = api;

    private static readonly string[] DoneCriteria = ["Done."];

    private static readonly object[] PlannerAgent = [new { profileName = "planner", version = "1.0", systemPrompt = "You are the planner." }];

    private static readonly object[] PlanPackages = [new { id = "planner", objective = "Plan.", agentProfile = "planner" }];

    private static readonly object ProjectBody = new
    {
        tenantId = "t1",
        name = "Tenant isolation probe",
        description = "Goal tenant scoping probe.",
        agents = PlannerAgent,
        plan = new { packages = PlanPackages, maxParallelism = 1 },
        acceptanceCriteria = DoneCriteria,
    };

    private HttpClient TenantClient(string actor, string tenant)
    {
        var client = _api.CreateClient();
        client.DefaultRequestHeaders.Add("X-Actor-Id", actor);
        client.DefaultRequestHeaders.Add("X-Tenant-Id", tenant);
        return client;
    }

    [Fact]
    public async Task Goals_are_scoped_to_the_project_tenant()
    {
        var owner = TenantClient("alice", "t1");
        var created = await owner.PostAsJsonAsync("/api/v1/projects", ProjectBody);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var projectId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        var goal = await owner.PostAsJsonAsync($"/api/v1/projects/{projectId}/goals",
            new { title = "Ship it", description = "Probe goal.", successCriteria = DoneCriteria });
        goal.StatusCode.Should().Be(HttpStatusCode.OK);
        var goalId = (await goal.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;

        var outsider = TenantClient("bob", "t2");
        (await outsider.GetAsync($"/api/v1/projects/{projectId}/goals")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await outsider.PutAsJsonAsync($"/api/v1/goals/{goalId}", new { title = "Hijacked" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var own = await owner.GetAsync($"/api/v1/projects/{projectId}/goals");
        own.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task StepFlow_proxy_rejects_anonymous_callers()
    {
        await using var auth = new AuthApiFactory();
        var response = await auth.CreateClient().GetAsync("/stepflow/api/flows");
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}