using System.Text.Json;
using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Application;
using AgentPlatform.WorkManagement.Domain;
using Microsoft.EntityFrameworkCore;

namespace AgentPlatform.WorkManagement.Infrastructure;

public sealed class WorkItemRow
{
    public string Id { get; set; } = string.Empty;

    public string? ProjectId { get; set; }

    public string TenantId { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Objective { get; set; } = string.Empty;

    public string ExpectedOutcome { get; set; } = string.Empty;

    public string? Scope { get; set; }

    public string? Exclusions { get; set; }

    public string CriteriaJson { get; set; } = "[]";

    public RiskLevel Risk { get; set; }

    public DataClassification Classification { get; set; }

    public DateTimeOffset? Deadline { get; set; }

    public WorkItemState State { get; set; }

    public string? StateReason { get; set; }

    public int PlanVersion { get; set; }

    public string RequesterId { get; set; } = string.Empty;

    public string CorrelationId { get; set; } = string.Empty;

    public string? SourceSystemId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public long Version { get; set; }
}

public sealed class ProjectRow
{
    public string Id { get; set; } = string.Empty;

    public string TenantId { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Serialized agents, plan template and budget (System.Text.Json web defaults).</summary>
    public string ConfigJson { get; set; } = "{}";

    public long Version { get; set; }
}

public sealed record ProjectConfigBlob(
    IReadOnlyList<ProjectAgentConfig>? Agents,
    ProjectPlanTemplate? Plan,
    long? MaxTokens,
    decimal? MaxCost,
    int? MaxToolCalls,
    IReadOnlyList<string>? AcceptanceCriteria,
    bool Autopilot = false);

public sealed class AuditRow
{
    public long Id { get; set; }

    public string WorkItemId { get; set; } = string.Empty;

    public WorkItemState From { get; set; }

    public WorkItemState To { get; set; }

    public WorkItemTrigger Trigger { get; set; }

    public string ActorId { get; set; } = string.Empty;

    public DateTimeOffset At { get; set; }

    public string? Reason { get; set; }
}

public sealed class OutboxRow
{
    public string Id { get; set; } = string.Empty;

    public string Type { get; set; } = string.Empty;

    public string Payload { get; set; } = string.Empty;

    public DateTimeOffset OccurredAt { get; set; }

    public DateTimeOffset? DispatchedAt { get; set; }
}

public sealed class IdempotencyRow
{
    public string Key { get; set; } = string.Empty;

    public string WorkItemId { get; set; } = string.Empty;
}

public sealed class PlatformDbContext : DbContext
{
    public PlatformDbContext(DbContextOptions<PlatformDbContext> options)
        : base(options)
    {
    }

    public DbSet<WorkItemRow> WorkItems => Set<WorkItemRow>();

    public DbSet<AuditRow> Audit => Set<AuditRow>();

    public DbSet<OutboxRow> Outbox => Set<OutboxRow>();

    public DbSet<IdempotencyRow> Idempotency => Set<IdempotencyRow>();

    public DbSet<ProjectRow> Projects => Set<ProjectRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<WorkItemRow>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(26);
            e.Property(x => x.TenantId).HasMaxLength(100);
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasIndex(x => new { x.TenantId, x.State });
            e.HasIndex(x => x.ProjectId);
        });
        modelBuilder.Entity<ProjectRow>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(26);
            e.Property(x => x.TenantId).HasMaxLength(100);
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.Description).HasMaxLength(4_000);
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasIndex(x => x.TenantId);
        });
        modelBuilder.Entity<AuditRow>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.WorkItemId).HasMaxLength(26);
            e.HasIndex(x => x.WorkItemId);
        });
        modelBuilder.Entity<OutboxRow>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.DispatchedAt);
        });
        modelBuilder.Entity<IdempotencyRow>(e =>
        {
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(200);
        });
    }
}

/// <summary>EF Core repository. Item, audit entry and outbox event commit in one SaveChanges transaction (spec 6.2).</summary>
public sealed class EfWorkItemRepository : IWorkItemRepository
{
    private readonly PlatformDbContext _db;

    public EfWorkItemRepository(PlatformDbContext db) => _db = db;

    public async Task<WorkItem?> FindAsync(Ulid id, CancellationToken cancellationToken)
    {
        var row = await _db.WorkItems.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id.ToString(), cancellationToken).ConfigureAwait(false);
        return row is null ? null : ToDomain(row);
    }

    public async Task AddAsync(WorkItem item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        _db.WorkItems.Add(ToRow(item));
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<bool>> SaveTransitionAsync(WorkItem item, WorkItemTransitioned evt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(evt);
        var row = await _db.WorkItems.FirstOrDefaultAsync(x => x.Id == item.Id.ToString(), cancellationToken).ConfigureAwait(false);
        if (row is null || row.Version != evt.RowVersion - 1)
        {
            return Result.Failure<bool>("ConcurrencyConflict", "Work item changed since it was read.");
        }

        row.State = item.State;
        row.StateReason = item.StateReason;
        row.PlanVersion = item.PlanVersion;
        row.Version = item.RowVersion;
        _db.Audit.Add(new AuditRow
        {
            WorkItemId = evt.WorkItemId.ToString(), From = evt.From, To = evt.To, Trigger = evt.Trigger, ActorId = evt.ActorId,
            At = evt.OccurredAt, Reason = evt.Reason,
        });
        _db.Outbox.Add(new OutboxRow
        {
            Id = evt.EventId.ToString(), Type = nameof(WorkItemTransitioned), Payload = JsonSerializer.Serialize(evt), OccurredAt = evt.OccurredAt,
        });
        try
        {
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return Result.Success(true);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Result.Failure<bool>("ConcurrencyConflict", "Work item changed since it was read.");
        }
    }

    public async Task<Result<bool>> SaveProjectAsync(WorkItem item, long expectedRowVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        var row = await _db.WorkItems.FirstOrDefaultAsync(x => x.Id == item.Id.ToString(), cancellationToken).ConfigureAwait(false);
        if (row is null || row.Version != expectedRowVersion)
        {
            return Result.Failure<bool>("ConcurrencyConflict", "Work item changed since it was read.");
        }

        row.ProjectId = item.ProjectId?.ToString();
        row.Version = item.RowVersion;
        try
        {
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return Result.Success(true);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Result.Failure<bool>("ConcurrencyConflict", "Work item changed since it was read.");
        }
    }

    public async Task<Ulid?> FindIdempotentAsync(string key, CancellationToken cancellationToken)
    {
        var row = await _db.Idempotency.AsNoTracking().FirstOrDefaultAsync(x => x.Key == key, cancellationToken).ConfigureAwait(false);
        return row is null ? null : Ulid.Parse(row.WorkItemId);
    }

    public async Task RecordIdempotentAsync(string key, Ulid id, CancellationToken cancellationToken)
    {
        _db.Idempotency.Add(new IdempotencyRow { Key = key, WorkItemId = id.ToString() });
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<WorkItem>> ListAsync(string? tenantId, CancellationToken cancellationToken)
    {
        var rows = await _db.WorkItems.AsNoTracking().Where(x => tenantId == null || x.TenantId == tenantId).OrderBy(x => x.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(ToDomain)];
    }

    public async Task<IReadOnlyList<WorkItem>> ListByProjectAsync(Ulid projectId, CancellationToken cancellationToken)
    {
        var key = projectId.ToString();
        var rows = await _db.WorkItems.AsNoTracking().Where(x => x.ProjectId == key).OrderBy(x => x.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(ToDomain)];
    }

    /// <summary>Removes the item, its audit trail and idempotency keys in one transaction; queued outbox events stay for dispatch.</summary>
    public async Task DeleteAsync(Ulid id, CancellationToken cancellationToken)
    {
        var key = id.ToString();
        _db.Audit.RemoveRange(_db.Audit.Where(x => x.WorkItemId == key));
        _db.Idempotency.RemoveRange(_db.Idempotency.Where(x => x.WorkItemId == key));
        var item = await _db.WorkItems.FirstOrDefaultAsync(x => x.Id == key, cancellationToken).ConfigureAwait(false);
        if (item is not null)
        {
            _db.WorkItems.Remove(item);
        }

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AuditEntry>> TimelineAsync(Ulid id, CancellationToken cancellationToken)
    {
        var key = id.ToString();
        var rows = await _db.Audit.AsNoTracking().Where(x => x.WorkItemId == key).OrderBy(x => x.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(r => new AuditEntry(id, r.From, r.To, r.Trigger, r.ActorId, r.At, r.Reason))];
    }

    public async Task<IReadOnlyList<IDomainEvent>> PendingOutboxAsync(CancellationToken cancellationToken)
    {
        var rows = await _db.Outbox.AsNoTracking().Where(x => x.DispatchedAt == null).ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(r => JsonSerializer.Deserialize<WorkItemTransitioned>(r.Payload)!)];
    }

    private static WorkItemRow ToRow(WorkItem i) => new()
    {
        Id = i.Id.ToString(), ProjectId = i.ProjectId?.ToString(), TenantId = i.TenantId, Title = i.Title, Objective = i.Objective,
        ExpectedOutcome = i.ExpectedOutcome, Scope = i.Scope, Exclusions = i.Exclusions, CriteriaJson = JsonSerializer.Serialize(i.AcceptanceCriteria),
        Risk = i.Risk, Classification = i.Classification, Deadline = i.Deadline, State = i.State, StateReason = i.StateReason, PlanVersion = i.PlanVersion,
        RequesterId = i.RequesterId, CorrelationId = i.CorrelationId, SourceSystemId = i.SourceSystemId, CreatedAt = i.CreatedAt, Version = i.RowVersion,
    };

    private static WorkItem ToDomain(WorkItemRow r) => WorkItem.Rehydrate(
        Ulid.Parse(r.Id),
        new WorkItemDraft(r.TenantId, r.Title, r.Objective, r.ExpectedOutcome, JsonSerializer.Deserialize<List<string>>(r.CriteriaJson) ?? [], r.RequesterId,
            r.Risk, r.Classification, r.ProjectId is null ? null : Ulid.Parse(r.ProjectId), r.Scope, r.Exclusions, r.Deadline, r.SourceSystemId),
        r.State, r.Version, r.PlanVersion, r.CorrelationId, r.CreatedAt, r.StateReason);
}

/// <summary>EF Core repository for project configurations.</summary>
public sealed class EfProjectRepository : IProjectRepository
{
    private static readonly JsonSerializerOptions ConfigJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly PlatformDbContext _db;

    public EfProjectRepository(PlatformDbContext db) => _db = db;

    public async Task<Project?> FindAsync(Ulid id, CancellationToken cancellationToken)
    {
        var row = await _db.Projects.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id.ToString(), cancellationToken).ConfigureAwait(false);
        return row is null ? null : ToDomain(row);
    }

    public async Task AddAsync(Project project, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        _db.Projects.Add(ToRow(project));
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Project>> ListAsync(string? tenantId, CancellationToken cancellationToken)
    {
        var rows = await _db.Projects.AsNoTracking().Where(x => tenantId == null || x.TenantId == tenantId).OrderBy(x => x.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. rows.Select(ToDomain)];
    }

    public async Task<Result<bool>> SaveAsync(Project project, long expectedRowVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        var row = await _db.Projects.FirstOrDefaultAsync(x => x.Id == project.Id.ToString(), cancellationToken).ConfigureAwait(false);
        if (row is null || row.Version != expectedRowVersion)
        {
            return Result.Failure<bool>("ConcurrencyConflict", "Project changed since it was read.");
        }

        row.Name = project.Name;
        row.Description = project.Description;
        row.ConfigJson = JsonSerializer.Serialize(ConfigOf(project), ConfigJsonOptions);
        row.Version = project.RowVersion;
        try
        {
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return Result.Success(true);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Result.Failure<bool>("ConcurrencyConflict", "Project changed since it was read.");
        }
    }

    public async Task<bool> DeleteAsync(Ulid id, CancellationToken cancellationToken)
    {
        var row = await _db.Projects.FirstOrDefaultAsync(x => x.Id == id.ToString(), cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return false;
        }

        _db.Projects.Remove(row);
        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static ProjectRow ToRow(Project p) => new()
    {
        Id = p.Id.ToString(), TenantId = p.TenantId, Name = p.Name, Description = p.Description, CreatedAt = p.CreatedAt,
        Version = p.RowVersion, ConfigJson = JsonSerializer.Serialize(ConfigOf(p), ConfigJsonOptions),
    };

    private static Project ToDomain(ProjectRow r) => Project.Rehydrate(Ulid.Parse(r.Id), DraftOf(r), r.CreatedAt, r.Version);

    private static ProjectDraft DraftOf(ProjectRow r)
    {
        var blob = JsonSerializer.Deserialize<ProjectConfigBlob>(r.ConfigJson, ConfigJsonOptions);
        return new ProjectDraft(
            r.TenantId, r.Name, r.Description, blob?.Agents ?? [], blob?.Plan ?? new ProjectPlanTemplate([]),
            blob?.MaxTokens, blob?.MaxCost, blob?.MaxToolCalls, blob?.AcceptanceCriteria, blob?.Autopilot ?? false);
    }

    private static ProjectConfigBlob ConfigOf(Project p) => new(
        p.Agents, p.Plan, p.MaxTokens, p.MaxCost, p.MaxToolCalls, p.AcceptanceCriteria, p.Autopilot);
}