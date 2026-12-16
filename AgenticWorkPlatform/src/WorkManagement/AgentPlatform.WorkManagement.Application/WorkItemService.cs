using System.Collections.Concurrent;
using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Domain;

namespace AgentPlatform.WorkManagement.Application;

public sealed record AuditEntry(Ulid WorkItemId, WorkItemState From, WorkItemState To, WorkItemTrigger Trigger, string ActorId, DateTimeOffset At, string? Reason);

/// <summary>Persistence port. A SQL implementation must commit item, audit entry and outbox event atomically (spec 6.2).</summary>
public interface IWorkItemRepository
{
    Task<WorkItem?> FindAsync(Ulid id, CancellationToken cancellationToken);

    Task AddAsync(WorkItem item, CancellationToken cancellationToken);

    Task<Result<bool>> SaveTransitionAsync(WorkItem item, WorkItemTransitioned evt, CancellationToken cancellationToken);

    Task<Result<bool>> SaveProjectAsync(WorkItem item, long expectedRowVersion, CancellationToken cancellationToken);

    Task<Ulid?> FindIdempotentAsync(string key, CancellationToken cancellationToken);

    Task RecordIdempotentAsync(string key, Ulid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<WorkItem>> ListAsync(string? tenantId, CancellationToken cancellationToken);

    /// <summary>Work items attached to a project; used to cascade project deletes.</summary>
    Task<IReadOnlyList<WorkItem>> ListByProjectAsync(Ulid projectId, CancellationToken cancellationToken);

    /// <summary>Removes a work item with its audit trail and idempotency keys; already-queued outbox events remain for dispatch.</summary>
    Task DeleteAsync(Ulid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<AuditEntry>> TimelineAsync(Ulid id, CancellationToken cancellationToken);

    Task<IReadOnlyList<IDomainEvent>> PendingOutboxAsync(CancellationToken cancellationToken);
}

public sealed class InMemoryWorkItemRepository : IWorkItemRepository
{
    private readonly ConcurrentDictionary<Ulid, WorkItem> _items = new();
    private readonly Dictionary<Ulid, List<AuditEntry>> _audit = [];
    private readonly ConcurrentDictionary<string, Ulid> _idem = new(StringComparer.Ordinal);
    private readonly List<IDomainEvent> _outbox = [];
    private readonly Lock _gate = new();

    public Task<WorkItem?> FindAsync(Ulid id, CancellationToken cancellationToken) => Task.FromResult(_items.GetValueOrDefault(id));

    public Task AddAsync(WorkItem item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        _items[item.Id] = item;
        return Task.CompletedTask;
    }

    public Task<Result<bool>> SaveTransitionAsync(WorkItem item, WorkItemTransitioned evt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(evt);
        lock (_gate)
        {
            _items[evt.WorkItemId] = item;
            if (!_audit.TryGetValue(evt.WorkItemId, out var list))
            {
                _audit[evt.WorkItemId] = list = [];
            }

            list.Add(new AuditEntry(evt.WorkItemId, evt.From, evt.To, evt.Trigger, evt.ActorId, evt.OccurredAt, evt.Reason));
            _outbox.Add(evt);
        }

        return Task.FromResult(Result.Success(true));
    }

    public Task<Result<bool>> SaveProjectAsync(WorkItem item, long expectedRowVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        lock (_gate)
        {
            if (!_items.TryGetValue(item.Id, out var stored) || stored.RowVersion != expectedRowVersion)
            {
                return Task.FromResult(Result.Failure<bool>("ConcurrencyConflict", "Work item changed since it was read."));
            }

            _items[item.Id] = item;
            return Task.FromResult(Result.Success(true));
        }
    }

    public Task<Ulid?> FindIdempotentAsync(string key, CancellationToken cancellationToken) =>
        Task.FromResult<Ulid?>(_idem.TryGetValue(key, out var id) ? id : null);

    public Task RecordIdempotentAsync(string key, Ulid id, CancellationToken cancellationToken)
    {
        _idem[key] = id;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<WorkItem>> ListAsync(string? tenantId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<WorkItem>>([.. _items.Values.Where(i => tenantId is null || i.TenantId == tenantId).OrderBy(i => i.Id)]);

    public Task<IReadOnlyList<WorkItem>> ListByProjectAsync(Ulid projectId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<WorkItem>>([.. _items.Values.Where(i => i.ProjectId == projectId).OrderBy(i => i.Id)]);

    public Task DeleteAsync(Ulid id, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _items.TryRemove(id, out _);
            _audit.Remove(id);
            foreach (var key in _idem.Where(kv => kv.Value == id).Select(kv => kv.Key).ToArray())
            {
                _idem.TryRemove(key, out _);
            }
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<AuditEntry>> TimelineAsync(Ulid id, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<AuditEntry>>(_audit.TryGetValue(id, out var l) ? [.. l] : []);
        }
    }

    public Task<IReadOnlyList<IDomainEvent>> PendingOutboxAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult<IReadOnlyList<IDomainEvent>>([.. _outbox]);
        }
    }
}

/// <summary>Application service: the only place authoritative state transitions are applied (spec 6.2).</summary>
public sealed class WorkItemService
{
    private readonly IWorkItemRepository _repo;
    private readonly IClock _clock;

    public WorkItemService(IWorkItemRepository repo, IClock clock)
    {
        _repo = repo;
        _clock = clock;
    }

    public async Task<Result<WorkItem>> CreateAsync(WorkItemDraft draft, string? idempotencyKey, CancellationToken cancellationToken)
    {
        if (idempotencyKey is not null && await _repo.FindIdempotentAsync(idempotencyKey, cancellationToken).ConfigureAwait(false) is { } existingId &&
            await _repo.FindAsync(existingId, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            return Result.Success(existing);
        }

        var created = WorkItem.Create(draft, _clock);
        if (!created.IsSuccess)
        {
            return created;
        }

        await _repo.AddAsync(created.Value!, cancellationToken).ConfigureAwait(false);
        if (idempotencyKey is not null)
        {
            await _repo.RecordIdempotentAsync(idempotencyKey, created.Value!.Id, cancellationToken).ConfigureAwait(false);
        }

        return created;
    }

    public Task<IReadOnlyList<WorkItem>> ListAsync(string? tenantId, CancellationToken cancellationToken) => _repo.ListAsync(tenantId, cancellationToken);

    public Task<WorkItem?> GetAsync(Ulid id, CancellationToken cancellationToken) => _repo.FindAsync(id, cancellationToken);

    public Task<IReadOnlyList<AuditEntry>> TimelineAsync(Ulid id, CancellationToken cancellationToken) => _repo.TimelineAsync(id, cancellationToken);

    public async Task<Result<WorkItem>> TransitionAsync(
        Ulid id, WorkItemTrigger trigger, long expectedRowVersion, Actor actor, string? reason, CancellationToken cancellationToken)
    {
        var item = await _repo.FindAsync(id, cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            return Result.Failure<WorkItem>("NotFound", "Work item not found.");
        }

        var result = item.Transition(trigger, item.State, expectedRowVersion, actor, _clock, reason);
        if (!result.IsSuccess)
        {
            return Result.Failure<WorkItem>(result.Error!);
        }

        var saved = await _repo.SaveTransitionAsync(item, result.Value!, cancellationToken).ConfigureAwait(false);
        item.ClearEvents();
        return saved.IsSuccess ? Result.Success(item) : Result.Failure<WorkItem>(saved.Error!);
    }

    public Task<Result<WorkItem>> SubmitAsync(Ulid id, long expectedRowVersion, Actor actor, CancellationToken cancellationToken) =>
        TransitionAsync(id, WorkItemTrigger.Submit, expectedRowVersion, actor, null, cancellationToken);

    public async Task<Result<WorkItem>> AttachProjectAsync(
        Ulid id, Ulid projectId, long expectedRowVersion, CancellationToken cancellationToken)
    {
        var item = await _repo.FindAsync(id, cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            return Result.Failure<WorkItem>("NotFound", "Work item not found.");
        }

        var attached = item.AttachProject(projectId);
        if (!attached.IsSuccess)
        {
            return Result.Failure<WorkItem>(attached.Error!);
        }

        var saved = await _repo.SaveProjectAsync(item, expectedRowVersion, cancellationToken).ConfigureAwait(false);
        return saved.IsSuccess ? Result.Success(item) : Result.Failure<WorkItem>(saved.Error!);
    }

    public async Task<Result<WorkItem>> CancelAsync(Ulid id, long expectedRowVersion, Actor actor, string? reason, CancellationToken cancellationToken)
    {
        var item = await _repo.FindAsync(id, cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            return Result.Failure<WorkItem>("NotFound", "Work item not found.");
        }

        var trigger = item.State == WorkItemState.Ready ? WorkItemTrigger.Cancel : WorkItemTrigger.RequestCancellation;
        var result = await TransitionAsync(id, trigger, expectedRowVersion, actor, reason, cancellationToken).ConfigureAwait(false);
        if (result.IsSuccess && trigger == WorkItemTrigger.RequestCancellation &&
            result.Value!.State == WorkItemState.Cancelling && item.State != WorkItemState.Running)
        {
            // Outside Running no orchestration run is in flight, so there is no compensation work to
            // wait for: complete it immediately instead of stranding the item in Cancelling. A
            // mid-run cancellation is closed out by the orchestration endpoint when the run returns.
            result = await TransitionAsync(id, WorkItemTrigger.CompensationComplete, result.Value.RowVersion, actor, reason, cancellationToken)
                .ConfigureAwait(false);
        }

        return result;
    }
}
