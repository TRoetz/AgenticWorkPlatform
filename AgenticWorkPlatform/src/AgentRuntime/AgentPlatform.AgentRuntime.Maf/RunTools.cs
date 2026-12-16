using AgentPlatform.Evidence.Domain;
using AgentPlatform.Governance.Domain;
using Microsoft.Extensions.AI;

namespace AgentPlatform.AgentRuntime.Maf;

/// <summary>
/// Per-run tool session supplied by the host. Governed tool wrappers built for a run record their gateway
/// receipts and call counts here so the runtime can surface them as evidence and budget honestly.
/// </summary>
public sealed class RunToolSession(CapabilityGrant grant, string agentId, int maxToolCalls = int.MaxValue)
{
    private readonly List<EvidenceRecord> _receipts = [];
    private int _calls;

    /// <summary>The capability grant bounding what this run's tools may do.</summary>
    public CapabilityGrant Grant { get; } = grant;

    /// <summary>Agent identity recorded on every governed tool call.</summary>
    public string AgentId { get; } = agentId;

    /// <summary>Hard cap on tool invocations for this run, taken from the run's budget envelope.</summary>
    public int MaxToolCalls => maxToolCalls;

    /// <summary>False once the run has spent its tool-call budget; governed tool wrappers must stop invoking.</summary>
    public bool CanMakeCall => Volatile.Read(ref _calls) < maxToolCalls;

    /// <summary>Number of tool invocations attempted during the run (thread-safe).</summary>
    public int ToolCalls => Volatile.Read(ref _calls);

    /// <summary>Gateway receipts collected so far (thread-safe snapshot).</summary>
    public IReadOnlyList<EvidenceRecord> Receipts
    {
        get
        {
            lock (_receipts)
            {
                return [.. _receipts];
            }
        }
    }

    /// <summary>Records one tool invocation; the receipt is optional (denied calls produce none).</summary>
    public void RecordCall(EvidenceRecord? receipt)
    {
        Interlocked.Increment(ref _calls);
        if (receipt is not null)
        {
            lock (_receipts)
            {
                _receipts.Add(receipt);
            }
        }
    }
}

/// <summary>Builds the governed tools attached to a single agent run; invoked per request because grants are per-run.</summary>
public delegate IReadOnlyList<AITool> RunToolFactory(RunToolSession session);
