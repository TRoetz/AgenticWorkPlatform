using System.Collections.Concurrent;
using AgentPlatform.Governance.Domain;

namespace AgentPlatform.Orchestration.Durable;

/// <summary>Control-plane approval persistence port (SQL-backed in production).</summary>
public interface IApprovalStore
{
    ApprovalRequest? Find(string instanceId);

    void Save(string instanceId, ApprovalRequest approval);

    /// <summary>Every stored approval, keyed by instance id; used to surface and drain pending gates.</summary>
    IEnumerable<KeyValuePair<string, ApprovalRequest>> All();
}

public sealed class InMemoryApprovalStore : IApprovalStore
{
    private readonly ConcurrentDictionary<string, ApprovalRequest> _items = new();

    public ApprovalRequest? Find(string instanceId) => _items.GetValueOrDefault(instanceId);

    public void Save(string instanceId, ApprovalRequest approval) => _items[instanceId] = approval;

    public IEnumerable<KeyValuePair<string, ApprovalRequest>> All() => _items;
}
