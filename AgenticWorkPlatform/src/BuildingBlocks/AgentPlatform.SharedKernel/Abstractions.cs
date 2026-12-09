namespace AgentPlatform.SharedKernel;

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

public interface IDomainEvent
{
    Ulid EventId { get; }

    DateTimeOffset OccurredAt { get; }

    string CorrelationId { get; }
}

public abstract record DomainEvent(Ulid EventId, DateTimeOffset OccurredAt, string CorrelationId) : IDomainEvent;

public abstract class AggregateRoot
{
    private readonly List<IDomainEvent> _events = [];

    /// <summary>Optimistic concurrency token; incremented on every accepted state change.</summary>
    public long RowVersion { get; protected set; }

    public IReadOnlyList<IDomainEvent> PendingEvents => _events;

    public void ClearEvents() => _events.Clear();

    protected void Raise(IDomainEvent @event) => _events.Add(@event);
}
