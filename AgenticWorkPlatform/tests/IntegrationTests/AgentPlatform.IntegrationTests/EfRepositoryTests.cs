using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Application;
using AgentPlatform.Orchestration.Durable;
using AgentPlatform.WorkManagement.Domain;
using AgentPlatform.WorkManagement.Infrastructure;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AgentPlatform.IntegrationTests;

public sealed class EfRepositoryTests : IAsyncLifetime, IDisposable
{
    private readonly SqliteConnection _conn = new("DataSource=:memory:");

    public void Dispose() => _conn.Dispose();

    public async Task InitializeAsync()
    {
        await _conn.OpenAsync();
        await using var db = NewDb();
        await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync() => await _conn.DisposeAsync();

    private PlatformDbContext NewDb() => new(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlite(_conn).Options);

    private static readonly SystemClock Clock = new();

    private static WorkItemDraft Draft() => new("t1", "Title", "Objective", "Outcome", ["AC1", "AC2"], "alice", RiskLevel.High);

    [Fact]
    public async Task Item_roundtrips_and_transition_writes_audit_and_outbox()
    {
        Ulid id;
        await using (var db = NewDb())
        {
            var svc = new WorkItemService(new EfWorkItemRepository(db), Clock);
            var created = await svc.CreateAsync(Draft(), "key-1", CancellationToken.None);
            id = created.Value!.Id;
        }

        await using (var db = NewDb())
        {
            var svc = new WorkItemService(new EfWorkItemRepository(db), Clock);
            var again = await svc.CreateAsync(Draft(), "key-1", CancellationToken.None);
            again.Value!.Id.Should().Be(id);
            var loaded = await svc.GetAsync(id, CancellationToken.None);
            loaded!.AcceptanceCriteria.Should().Equal("AC1", "AC2");
            loaded.Risk.Should().Be(RiskLevel.High);
            (await svc.SubmitAsync(id, 0, new Actor("alice", ActorKind.Human), CancellationToken.None)).IsSuccess.Should().BeTrue();
        }

        await using (var db = NewDb())
        {
            var repo = new EfWorkItemRepository(db);
            (await repo.FindAsync(id, CancellationToken.None))!.State.Should().Be(WorkItemState.Submitted);
            (await repo.TimelineAsync(id, CancellationToken.None)).Should().ContainSingle();
            var outbox = await repo.PendingOutboxAsync(CancellationToken.None);
            outbox.Should().ContainSingle().Which.Should().BeOfType<WorkItemTransitioned>();
        }
    }

    [Fact]
    public async Task Stale_version_is_rejected_by_database_layer()
    {
        Ulid id;
        await using (var db = NewDb())
        {
            id = (await new WorkItemService(new EfWorkItemRepository(db), Clock).CreateAsync(Draft(), null, CancellationToken.None)).Value!.Id;
        }

        await using var db1 = NewDb();
        await using var db2 = NewDb();
        var a = new WorkItemService(new EfWorkItemRepository(db1), Clock);
        var b = new WorkItemService(new EfWorkItemRepository(db2), Clock);
        var human = new Actor("alice", ActorKind.Human);
        (await a.SubmitAsync(id, 0, human, CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await b.SubmitAsync(id, 0, human, CancellationToken.None)).Error!.Code.Should().Be("ConcurrencyConflict");
    }

    private static ProjectDraft ProjectDraft(string name = "Portal rebuild") => new(
        "t1", name, "Rebuild the customer portal.",
        [new ProjectAgentConfig("planner", "1.0", "You are the planner."), new ProjectAgentConfig("developer", "2.0", null)],
        new ProjectPlanTemplate(
            [new ProjectPackage("p1", "Draft plan.", "planner"), new ProjectPackage("p2", "Implement.", "developer", ["p1"])],
            MaxParallelism: 2, RequiredDeliverables: ["p1.json", "p2.json"]),
        MaxTokens: 50_000, MaxCost: 7.5m, MaxToolCalls: 3, AcceptanceCriteria: ["Plan and code delivered."]);

    [Fact]
    public async Task Project_roundtrips_through_config_json_and_detects_version_conflicts()
    {
        Ulid id;
        await using (var db = NewDb())
        {
            var svc = new ProjectService(new EfProjectRepository(db), new EfWorkItemRepository(db), new InMemoryApprovalStore(), Clock);
            id = (await svc.CreateAsync(ProjectDraft(), CancellationToken.None)).Value!.Id;
        }

        await using (var db = NewDb())
        {
            var repo = new EfProjectRepository(db);
            var loaded = await repo.FindAsync(id, CancellationToken.None);
            loaded!.Name.Should().Be("Portal rebuild");
            loaded.TenantId.Should().Be("t1");
            loaded.Agents.Should().HaveCount(2);
            loaded.Agents[0].SystemPrompt.Should().Be("You are the planner.");
            loaded.Agents[1].SystemPrompt.Should().BeNull();
            loaded.Plan.Packages.Should().HaveCount(2);
            loaded.Plan.Packages[1].DependsOn.Should().Equal("p1");
            loaded.Plan.MaxParallelism.Should().Be(2);
            loaded.Plan.RequiredDeliverables!.Should().Equal("p1.json", "p2.json");
            loaded.MaxTokens.Should().Be(50_000);
            loaded.MaxCost.Should().Be(7.5m);
            loaded.MaxToolCalls.Should().Be(3);
            loaded.AcceptanceCriteria.Should().Equal("Plan and code delivered.");
            (await repo.ListAsync("t1", CancellationToken.None)).Should().ContainSingle();
        }

        await using var db1 = NewDb();
        await using var db2 = NewDb();
        var a = new ProjectService(new EfProjectRepository(db1), new EfWorkItemRepository(db1), new InMemoryApprovalStore(), Clock);
        var b = new ProjectService(new EfProjectRepository(db2), new EfWorkItemRepository(db2), new InMemoryApprovalStore(), Clock);
        (await a.UpdateAsync(id, ProjectDraft("Renamed"), 0, CancellationToken.None)).IsSuccess.Should().BeTrue();
        (await b.UpdateAsync(id, ProjectDraft("Stale"), 0, CancellationToken.None)).Error!.Code.Should().Be("ConcurrencyConflict");

        await using (var db = NewDb())
        {
            var loaded = await new EfProjectRepository(db).FindAsync(id, CancellationToken.None);
            loaded!.Name.Should().Be("Renamed");
            loaded.RowVersion.Should().Be(1);
        }
    }
}
