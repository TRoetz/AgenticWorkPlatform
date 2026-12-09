using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Application;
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
}
