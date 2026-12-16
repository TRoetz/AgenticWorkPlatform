using System.Net;
using System.Net.Http.Json;
using AgentPlatform.Governance.Domain;
using AgentPlatform.Orchestration.Durable;
using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Application;
using AgentPlatform.WorkManagement.Domain;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using AgentPlatform.AgentRuntime.Abstractions;
using AgentPlatform.ToolGateway;
using Microsoft.AspNetCore.TestHost;

namespace AgentPlatform.IntegrationTests;

public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public string DataDirectory { get; } = Path.Combine(Path.GetTempPath(), "awp-tests", Guid.NewGuid().ToString("N"));

    protected override void ConfigureWebHost(IWebHostBuilder builder) =>
        builder.UseSetting("Auth:DevHeaders", "true")
            .UseSetting("Orchestration:EnableFakeRuntime", "true")
            .UseSetting("Platform:DataDirectory", DataDirectory);
}

/// <summary>Factory whose runtime proposes a gated action and whose gateway accepts the tool call.</summary>
internal sealed class ScriptedApiFactory : WebApplicationFactory<Program>
{
    public string DataDirectory { get; }

    public ScriptedApiFactory()
        : this(Path.Combine(Path.GetTempPath(), "awp-tests", Guid.NewGuid().ToString("N")))
    {
    }

    public ScriptedApiFactory(string dataDirectory)
    {
        DataDirectory = dataDirectory;
        Directory.CreateDirectory(dataDirectory);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder) =>
        builder.UseSetting("Auth:DevHeaders", "true")
            .UseSetting("Orchestration:EnableFakeRuntime", "true")
            .UseSetting("Orchestration:GrantedToolScopes:0:ToolName", "create_pr")
            .UseSetting("Orchestration:GrantedToolScopes:0:ResourcePrefix", "")
            .UseSetting("Platform:DataDirectory", DataDirectory)
            .UseSetting("Persistence:Provider", "Sqlite")
            .UseSetting("Persistence:EnsureCreated", "true")
            .UseSetting("ConnectionStrings:Platform", $"Data Source={Path.Combine(DataDirectory, "platform.db")}")
            .ConfigureTestServices(services =>
            {
                services.AddSingleton<IPlatformAgentRuntime>(new FakeAgentRuntime(r => FakeAgentRuntime.DefaultResult(r) with
                {
                    Status = AgentRunStatus.ProposedAction,
                    ProposedActions = [new ProposedAction("create_pr", ToolClass.CreateReversible, "repo/x", "{}", "open PR")],
                }));
                var registry = new ToolRegistry();
                registry.Register(new ToolRegistration("create_pr", ToolClass.CreateReversible, "gh", ToolReviewState.Approved, true));
                services.AddSingleton(registry);
                services.AddSingleton<IToolAdapter, AcceptingToolAdapter>();
            });
}

internal sealed class AcceptingToolAdapter : IToolAdapter
{
    public Task<string> InvokeAsync(string toolName, string normalizedArguments, string idempotencyKey, CancellationToken cancellationToken) =>
        Task.FromResult("{\"pr\":1}");
}

public sealed class WorkItemApiTests : IClassFixture<ApiFactory>
{
    private static readonly string[] MissingDependency = ["missing"];
    private static readonly string[] UnproducibleDeliverables = ["never-produced.json"];

    private readonly ApiFactory _factory;

    public WorkItemApiTests(ApiFactory factory) => _factory = factory;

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

    private static object Body(bool criteria = true, string tenantId = "t1") => new
    {
        tenantId,
        title = "Assess",
        objective = "Assess the architecture",
        expectedOutcome = "Report",
        acceptanceCriteria = criteria ? new[] { "Has report" } : Array.Empty<string>(),
    };

    [Fact]
    public async Task Unauthenticated_requests_are_rejected()
    {
        var response = await _factory.CreateClient().PostAsJsonAsync("/api/v1/work-items", Body());
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Create_is_idempotent_and_submit_requires_if_match()
    {
        var c = Client();
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/work-items") { Content = JsonContent.Create(Body()) };
        req.Headers.Add("Idempotency-Key", "k1");
        var r1 = await c.SendAsync(req);
        r1.StatusCode.Should().Be(HttpStatusCode.Created);
        var dto = await r1.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        var id = dto.GetProperty("id").GetString();

        var req2 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/work-items") { Content = JsonContent.Create(Body()) };
        req2.Headers.Add("Idempotency-Key", "k1");
        var dto2 = await (await c.SendAsync(req2)).Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        dto2.GetProperty("id").GetString().Should().Be(id);

        (await c.PostAsync($"/api/v1/work-items/{id}/submit", null)).StatusCode.Should().Be((HttpStatusCode)428);

        var submit = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{id}/submit");
        submit.Headers.Add("If-Match", "\"0\"");
        var ok = await c.SendAsync(submit);
        ok.StatusCode.Should().Be(HttpStatusCode.OK);
        ok.Headers.ETag!.Tag.Should().Be("\"1\"");

        var stale = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{id}/submit");
        stale.Headers.Add("If-Match", "\"0\"");
        (await c.SendAsync(stale)).StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);

        var timeline = await c.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/v1/work-items/{id}/timeline");
        timeline.GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task Submit_without_acceptance_criteria_returns_problem_details()
    {
        var c = Client();
        var created = await (await c.PostAsJsonAsync("/api/v1/work-items", Body(criteria: false))).Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        var submit = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{created.GetProperty("id").GetString()}/submit");
        submit.Headers.Add("If-Match", "\"0\"");
        var r = await c.SendAsync(submit);
        r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await r.Content.ReadAsStringAsync()).Should().Contain("InvalidInput");
    }

    [Fact]
    public async Task Approval_inbox_enforces_eligible_approver_and_records_resolution()
    {
        var alice = Client("alice");
        var create = await alice.PostAsJsonAsync("/api/v1/approvals", new
        {
            type = "ConsequentialAction",
            actionType = "create_pull_request",
            targetResource = "repo/contoso/project",
            normalizedArguments = "{\"title\":\"Review\"}",
            eligibleApprovers = new List<string> { "bob" },
            expiresAt = DateTimeOffset.UtcNow.AddHours(1),
            policyReason = "External publication",
        });
        create.StatusCode.Should().Be(HttpStatusCode.Created);
        var approval = await create.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        var id = approval.GetProperty("id").GetString();

        var resolve = await Client("bob").PostAsJsonAsync($"/api/v1/approvals/{id}/resolve",
            new { decision = "Approved", comment = "Reviewed", version = 0 });
        resolve.StatusCode.Should().Be(HttpStatusCode.OK);
        (await resolve.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("status").GetString().Should().Be("Approved");
    }

    [Fact]
    public async Task Agent_catalog_checks_lifecycle_and_portal_serves_index()
    {
        var client = Client();
        var page = await client.GetStringAsync("/");
        page.Should().Contain("Agent Work Platform");

        var create = await client.PostAsJsonAsync("/api/v1/agents", new
        {
            name = $"test-agent-{Guid.NewGuid():N}",
            description = "Review approved evidence.",
            version = "1.0",
        });
        create.StatusCode.Should().Be(HttpStatusCode.Created);
        var agent = await create.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        var id = agent.GetProperty("id").GetString();

        var testing = await client.PostAsJsonAsync($"/api/v1/agents/{id}/status", new { status = "Testing" });
        testing.StatusCode.Should().Be(HttpStatusCode.OK);
        var invalid = await client.PostAsJsonAsync($"/api/v1/agents/{id}/status", new { status = "Retired" });
        invalid.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Evidence_upload_is_hash_addressed_and_downloadable()
    {
        var client = Client();
        const string content = "captured evidence";
        var upload = await client.PostAsJsonAsync("/api/v1/evidence", new
        {
            name = "source.txt",
            mediaType = "text/plain",
            sourceRef = "https://example.test/source",
            locator = "paragraph 1",
            base64Content = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(content)),
        });
        upload.StatusCode.Should().Be(HttpStatusCode.Created);
        var evidence = await upload.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        var id = evidence.GetProperty("id").GetString();
        evidence.GetProperty("contentHash").GetString().Should().StartWith("sha256:");

        var downloaded = await client.GetAsync($"/api/v1/evidence/{id}/content");
        downloaded.StatusCode.Should().Be(HttpStatusCode.OK);
        downloaded.Content.Headers.ContentType!.MediaType.Should().Be("text/plain");
        (await downloaded.Content.ReadAsStringAsync()).Should().Be(content);
    }

    [Fact]
    public async Task Tenant_scope_prevents_cross_tenant_item_reads()
    {
        var client = Client("alice", "tenant-a");
        var created = await (await client.PostAsJsonAsync("/api/v1/work-items", Body(tenantId: "tenant-a")))
            .Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        var id = created.GetProperty("id").GetString();

        (await Client("bob", "tenant-b").GetAsync($"/api/v1/work-items/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Client("bob", "tenant-b").GetAsync("/api/v1/work-items?tenantId=tenant-a")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Invalid_approval_enum_is_a_bad_request_not_server_error()
    {
        var response = await Client().PostAsJsonAsync("/api/v1/approvals", new
        {
            type = "not-a-valid-approval",
            actionType = "publish",
            targetResource = "repo/x",
            normalizedArguments = "{}",
            eligibleApprovers = new List<string> { "bob" },
            expiresAt = DateTimeOffset.UtcNow.AddHours(1),
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Orchestration_endpoint_approves_plan_runs_it_and_updates_work_item_state()
    {
        var client = Client("alice");
        var createdResponse = await client.PostAsJsonAsync("/api/v1/work-items", Body());
        var created = await createdResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        var id = created.GetProperty("id").GetString()!;
        var submit = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{id}/submit");
        submit.Headers.Add("If-Match", "\"0\"");
        (await client.SendAsync(submit)).StatusCode.Should().Be(HttpStatusCode.OK);

        var run = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{id}/orchestrate")
        {
            Content = JsonContent.Create(new
            {
                packages = new[] { new { id = "research", objective = "Assess the architecture", agentProfile = "research-agent" } },
            }),
        };
        run.Headers.Add("If-Match", "\"1\"");
        var response = await Client("bob").SendAsync(run);

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var accepted = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        accepted.GetProperty("accepted").GetBoolean().Should().BeTrue();
        accepted.GetProperty("workItem").GetProperty("state").GetString().Should().Be("Running");

        // The run executes in the background; the control plane stays readable while it works.
        await WaitForStateAsync(client, id, "AwaitingAcceptance");

        var runResponse = await client.GetAsync($"/api/v1/work-items/{id}/orchestration");
        runResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await runResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        result.GetProperty("run").GetProperty("outcome").GetString().Should().Be("completed");
        var deliverableUrl = result.GetProperty("deliverables")[0].GetProperty("url").GetString();
        var deliverable = await client.GetAsync(deliverableUrl);
        deliverable.StatusCode.Should().Be(HttpStatusCode.OK);
        (await deliverable.Content.ReadAsStringAsync()).Should().Be("{\"ok\":true}");
    }

    [Fact]
    public async Task Orchestration_endpoint_rejects_requester_plan_self_approval_and_invalid_plans()
    {
        var client = Client("alice");
        var created = await (await client.PostAsJsonAsync("/api/v1/work-items", Body()))
            .Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        var id = created.GetProperty("id").GetString();
        var submit = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{id}/submit");
        submit.Headers.Add("If-Match", "\"0\"");
        await client.SendAsync(submit);

        var selfApproval = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{id}/orchestrate")
        {
            Content = JsonContent.Create(new
            {
                packages = new[] { new { id = "research", objective = "Assess", agentProfile = "research-agent" } },
            }),
        };
        selfApproval.Headers.Add("If-Match", "\"1\"");
        (await client.SendAsync(selfApproval)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var invalidPlan = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{id}/orchestrate")
        {
            Content = JsonContent.Create(new
            {
                packages = new[]
                {
                    new { id = "research", objective = "Assess", agentProfile = "research-agent", dependsOn = MissingDependency },
                },
            }),
        };
        invalidPlan.Headers.Add("If-Match", "\"1\"");
        (await Client("bob").SendAsync(invalidPlan)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Orchestration_endpoint_requires_a_current_etag()
    {
        var client = Client("alice");
        var created = await (await client.PostAsJsonAsync("/api/v1/work-items", Body()))
            .Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        var id = created.GetProperty("id").GetString();
        var response = await Client("bob").PostAsJsonAsync($"/api/v1/work-items/{id}/orchestrate", new
        {
            packages = new[] { new { id = "research", objective = "Assess", agentProfile = "research-agent" } },
        });

        response.StatusCode.Should().Be((HttpStatusCode)428);
    }

    [Fact]
    public async Task Orchestration_approval_endpoint_checks_versions_and_resumes_the_run()
    {
        var client = Client("alice");
        var created = await (await client.PostAsJsonAsync("/api/v1/work-items", Body()))
            .Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        var id = created.GetProperty("id").GetString()!;
        var submit = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{id}/submit");
        submit.Headers.Add("If-Match", "\"0\"");
        (await client.SendAsync(submit)).StatusCode.Should().Be(HttpStatusCode.OK);

        using (var scope = _factory.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<WorkItemService>();
            var clock = scope.ServiceProvider.GetRequiredService<IClock>();
            Ulid.TryParse(id, out var itemId).Should().BeTrue();
            var intake = await service.TransitionAsync(itemId, WorkItemTrigger.AcceptIntake, 1,
                new Actor("platform", ActorKind.System), null, CancellationToken.None);
            var review = await service.TransitionAsync(itemId, WorkItemTrigger.RequirePlanApproval, intake.Value!.RowVersion,
                new Actor("platform", ActorKind.System), null, CancellationToken.None);
            var approved = await service.TransitionAsync(itemId, WorkItemTrigger.ApprovePlan, review.Value!.RowVersion,
                new Actor("bob", ActorKind.Human), null, CancellationToken.None);
            var started = await service.TransitionAsync(itemId, WorkItemTrigger.StartOrchestration, approved.Value!.RowVersion,
                new Actor("platform", ActorKind.System), null, CancellationToken.None);
            var waiting = await service.TransitionAsync(itemId, WorkItemTrigger.ProposeGatedAction, started.Value!.RowVersion,
                new Actor("platform", ActorKind.System), null, CancellationToken.None);
            waiting.IsSuccess.Should().BeTrue();

            scope.ServiceProvider.GetRequiredService<IApprovalStore>().Save(id, new ApprovalRequest(
                Ulid.New(clock.UtcNow), ApprovalType.ConsequentialAction, "alice", "publish", "repo/test", "{}",
                ["bob"], clock.UtcNow.AddHours(1), "External publication"));
        }

        var pending = await Client("bob").GetAsync($"/api/v1/work-items/{id}/orchestration/approval");
        pending.StatusCode.Should().Be(HttpStatusCode.OK);
        var approval = await pending.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        approval.GetProperty("version").GetInt64().Should().Be(0);

        var stale = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{id}/orchestration/approval/resolve")
        {
            Content = JsonContent.Create(new { decision = "Approved", approvalVersion = 2 }),
        };
        stale.Headers.Add("If-Match", "\"6\"");
        (await Client("bob").SendAsync(stale)).StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);

        var resolve = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{id}/orchestration/approval/resolve")
        {
            Content = JsonContent.Create(new { decision = "Approved", approvalVersion = 0 }),
        };
        resolve.Headers.Add("If-Match", "\"6\"");
        var resolved = await Client("bob").SendAsync(resolve);
        resolved.StatusCode.Should().Be(HttpStatusCode.OK);
        resolved.Headers.ETag!.Tag.Should().Be("\"7\"");

        var resume = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{id}/orchestrate")
        {
            Content = JsonContent.Create(new
            {
                packages = new[] { new { id = "research", objective = "Assess", agentProfile = "research-agent" } },
            }),
        };
        resume.Headers.Add("If-Match", "\"7\"");
        var resumed = await Client("bob").SendAsync(resume);
        resumed.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var finalItem = await WaitForStateAsync(Client("bob"), id, "AwaitingAcceptance");
        finalItem.GetProperty("state").GetString().Should().Be("AwaitingAcceptance");
    }

    [Fact]
    public async Task Gated_action_suspends_resolves_and_resumes_through_the_api()
    {
        await using var factory = new ScriptedApiFactory();
        var alice = factory.CreateClient();
        alice.DefaultRequestHeaders.Add("X-Actor-Id", "alice");
        var bob = factory.CreateClient();
        bob.DefaultRequestHeaders.Add("X-Actor-Id", "bob");

        var created = await (await alice.PostAsJsonAsync("/api/v1/work-items", Body()))
            .Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        var id = created.GetProperty("id").GetString()!;
        var submit = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{id}/submit");
        submit.Headers.Add("If-Match", "\"0\"");
        (await alice.SendAsync(submit)).StatusCode.Should().Be(HttpStatusCode.OK);

        var run = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{id}/orchestrate")
        {
            Content = JsonContent.Create(new
            {
                packages = new[] { new { id = "research", objective = "Assess", agentProfile = "research-agent" } },
            }),
        };
        run.Headers.Add("If-Match", "\"1\"");
        var response = await bob.SendAsync(run);
        response.StatusCode.Should().Be(HttpStatusCode.Accepted);

        // The gate is proposed by the background run; poll until it appears.
        await WaitUntilAsync(bob, $"/api/v1/work-items/{id}/orchestration/approval", _ => true);
        var etag = (await bob.GetAsync($"/api/v1/work-items/{id}")).Headers.ETag!.Tag;

        var resolve = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{id}/orchestration/approval/resolve")
        {
            Content = JsonContent.Create(new { decision = "Approved", approvalVersion = 0 }),
        };
        resolve.Headers.Add("If-Match", etag);
        var resolved = await bob.SendAsync(resolve);
        resolved.StatusCode.Should().Be(HttpStatusCode.OK);

        var resume = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{id}/orchestrate")
        {
            Content = JsonContent.Create(new
            {
                packages = new[] { new { id = "research", objective = "Assess", agentProfile = "research-agent" } },
            }),
        };
        resume.Headers.Add("If-Match", resolved.Headers.ETag!.Tag);
        var resumed = await bob.SendAsync(resume);
        resumed.StatusCode.Should().Be(HttpStatusCode.Accepted);
        await WaitForStateAsync(bob, id, "AwaitingAcceptance");
        var runState = await bob.GetAsync($"/api/v1/work-items/{id}/orchestration");
        runState.StatusCode.Should().Be(HttpStatusCode.OK);
        var done = await runState.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        done.GetProperty("run").GetProperty("outcome").GetString().Should().Be("completed");
    }

    [Fact]
    public async Task Approval_decision_persists_across_restarts()
    {
        var dataDirectory = Path.Combine(Path.GetTempPath(), "awp-tests", Guid.NewGuid().ToString("N"));
        string id;
        await using (var factory = new ScriptedApiFactory(dataDirectory))
        {
            var alice = factory.CreateClient();
            alice.DefaultRequestHeaders.Add("X-Actor-Id", "alice");
            var bob = factory.CreateClient();
            bob.DefaultRequestHeaders.Add("X-Actor-Id", "bob");

            var created = await (await alice.PostAsJsonAsync("/api/v1/work-items", Body()))
                .Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            id = created.GetProperty("id").GetString()!;
            var submit = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{id}/submit");
            submit.Headers.Add("If-Match", "\"0\"");
            (await alice.SendAsync(submit)).StatusCode.Should().Be(HttpStatusCode.OK);

            var run = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{id}/orchestrate")
            {
                Content = JsonContent.Create(new
                {
                    packages = new[] { new { id = "research", objective = "Assess", agentProfile = "research-agent" } },
                }),
            };
            run.Headers.Add("If-Match", "\"1\"");
            var response = await bob.SendAsync(run);
            response.StatusCode.Should().Be(HttpStatusCode.Accepted);

            // The gate is proposed by the background run; poll until it appears, then resolve it.
            await WaitUntilAsync(bob, $"/api/v1/work-items/{id}/orchestration/approval", _ => true);
            var etag = (await bob.GetAsync($"/api/v1/work-items/{id}")).Headers.ETag!.Tag;

            var resolve = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{id}/orchestration/approval/resolve")
            {
                Content = JsonContent.Create(new { decision = "Approved", approvalVersion = 0 }),
            };
            resolve.Headers.Add("If-Match", etag);
            (await bob.SendAsync(resolve)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await using var restarted = new ScriptedApiFactory(dataDirectory);
        var viewer = restarted.CreateClient();
        viewer.DefaultRequestHeaders.Add("X-Actor-Id", "bob");
        var gates = await viewer.GetAsync("/api/v1/approvals/orchestration");
        gates.StatusCode.Should().Be(HttpStatusCode.OK);
        var list = await gates.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        var gate = list.EnumerateArray().Single(g => g.GetProperty("instanceId").GetString() == id);
        gate.GetProperty("approval").GetProperty("status").GetString().Should().Be("Approved");
    }

    [Fact]
    public async Task Orchestration_rejects_required_deliverables_the_plan_cannot_produce()
    {
        var client = Client("alice");
        var created = await (await client.PostAsJsonAsync("/api/v1/work-items", Body()))
            .Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        var id = created.GetProperty("id").GetString();
        var submit = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{id}/submit");
        submit.Headers.Add("If-Match", "\"0\"");
        await client.SendAsync(submit);

        var run = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{id}/orchestrate")
        {
            Content = JsonContent.Create(new
            {
                packages = new[] { new { id = "research", objective = "Assess", agentProfile = "research-agent" } },
                requiredDeliverables = UnproducibleDeliverables,
            }),
        };
        run.Headers.Add("If-Match", "\"1\"");
        (await Client("bob").SendAsync(run)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Resubmit_endpoint_moves_needs_revision_items_back_to_assessing()
    {
        var client = Client();
        var created = await (await client.PostAsJsonAsync("/api/v1/work-items", Body()))
            .Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        var id = created.GetProperty("id").GetString()!;
        Ulid.TryParse(id, out var itemId).Should().BeTrue();

        using (var scope = _factory.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<WorkItemService>();
            var submit = await service.TransitionAsync(itemId, WorkItemTrigger.Submit, 0, new Actor("alice", ActorKind.Human), null, CancellationToken.None);
            var intake = await service.TransitionAsync(itemId, WorkItemTrigger.AcceptIntake, submit.Value!.RowVersion, new Actor("platform", ActorKind.System), null, CancellationToken.None);
            var passed = await service.TransitionAsync(itemId, WorkItemTrigger.PlanPasses, intake.Value!.RowVersion, new Actor("platform", ActorKind.System), null, CancellationToken.None);
            var started = await service.TransitionAsync(itemId, WorkItemTrigger.StartOrchestration, passed.Value!.RowVersion, new Actor("platform", ActorKind.System), null, CancellationToken.None);
            var produced = await service.TransitionAsync(itemId, WorkItemTrigger.OutputProduced, started.Value!.RowVersion, new Actor("platform", ActorKind.System), null, CancellationToken.None);
            var revision = await service.TransitionAsync(itemId, WorkItemTrigger.ValidationFailedRetry, produced.Value!.RowVersion, new Actor("platform", ActorKind.System), "acceptance failed", CancellationToken.None);
            revision.IsSuccess.Should().BeTrue();
        }

        var currentResponse = await client.GetAsync($"/api/v1/work-items/{id}");
        var current = await currentResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        current.GetProperty("state").GetString().Should().Be("NeedsRevision");

        var resubmit = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{id}/resubmit");
        resubmit.Headers.Add("If-Match", currentResponse.Headers.ETag!.Tag);
        (await client.SendAsync(resubmit)).StatusCode.Should().Be(HttpStatusCode.OK);

        var after = await (await client.GetAsync($"/api/v1/work-items/{id}")).Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        after.GetProperty("state").GetString().Should().Be("Assessing");
    }

    [Fact]
    public async Task Cancel_from_suspended_completes_compensation_immediately()
    {
        var client = Client();
        var created = await (await client.PostAsJsonAsync("/api/v1/work-items", Body()))
            .Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        var id = created.GetProperty("id").GetString()!;
        Ulid.TryParse(id, out var itemId).Should().BeTrue();
        long rowVersion;

        using (var scope = _factory.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<WorkItemService>();
            var submit = await service.TransitionAsync(itemId, WorkItemTrigger.Submit, 0, new Actor("alice", ActorKind.Human), null, CancellationToken.None);
            var intake = await service.TransitionAsync(itemId, WorkItemTrigger.AcceptIntake, submit.Value!.RowVersion, new Actor("platform", ActorKind.System), null, CancellationToken.None);
            var passed = await service.TransitionAsync(itemId, WorkItemTrigger.PlanPasses, intake.Value!.RowVersion, new Actor("platform", ActorKind.System), null, CancellationToken.None);
            var started = await service.TransitionAsync(itemId, WorkItemTrigger.StartOrchestration, passed.Value!.RowVersion, new Actor("platform", ActorKind.System), null, CancellationToken.None);
            var suspended = await service.TransitionAsync(itemId, WorkItemTrigger.Suspend, started.Value!.RowVersion, new Actor("platform", ActorKind.System), null, CancellationToken.None);
            suspended.IsSuccess.Should().BeTrue();
            rowVersion = suspended.Value!.RowVersion;
        }

        var cancel = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/work-items/{id}/cancel");
        cancel.Headers.Add("If-Match", $"\"{rowVersion}\"");
        (await client.SendAsync(cancel)).StatusCode.Should().Be(HttpStatusCode.OK);

        var after = await (await client.GetAsync($"/api/v1/work-items/{id}")).Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        after.GetProperty("state").GetString().Should().Be("Cancelled");
    }

    /// <summary>Polls a GET endpoint until its body satisfies the condition; the fake runtime finishes runs in milliseconds.</summary>
    private static async Task<System.Text.Json.JsonElement> WaitUntilAsync(HttpClient client, string request, Func<System.Text.Json.JsonElement, bool> done)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var response = await client.GetAsync(request);
            if (response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
                if (done(body))
                {
                    return body;
                }
            }

            await Task.Delay(25);
        }

        throw new TimeoutException($"Condition on {request} was not met in time.");
    }

    private static async Task<System.Text.Json.JsonElement> WaitForStateAsync(HttpClient client, string id, string state) =>
        await WaitUntilAsync(client, $"/api/v1/work-items/{id}", x => x.GetProperty("state").GetString() == state);
}
