using System.Collections.Concurrent;
using AgentPlatform.Evidence.Domain;
using AgentPlatform.Governance.Domain;
using AgentPlatform.SharedKernel;

namespace AgentPlatform.ToolGateway;

public enum ToolReviewState { Pending, Approved, Revoked }

/// <summary>Registered tool; unknown or unreviewed tools are never callable (spec 10.1).</summary>
public sealed record ToolRegistration(string Name, ToolClass Class, string ServerId, ToolReviewState Review, bool Idempotent);

public sealed class ToolRegistry
{
    private readonly ConcurrentDictionary<string, ToolRegistration> _tools = new(StringComparer.Ordinal);

    public void Register(ToolRegistration tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        _tools[tool.Name] = tool;
    }

    public ToolRegistration? Find(string name) =>
        _tools.TryGetValue(name, out var t) && t.Review == ToolReviewState.Approved ? t : null;
}

public interface IToolAdapter
{
    Task<string> InvokeAsync(string toolName, string normalizedArguments, string idempotencyKey, CancellationToken cancellationToken);
}

public enum EffectStatus { Started, Succeeded, FailedRetryable, UncertainOutcome }

public sealed record SideEffectEntry(string IdempotencyKey, string Tool, string PayloadHash, EffectStatus Status, string? Result);

/// <summary>Idempotency journal contract; durable implementations survive process restarts so a crash mid-write reconciles instead of replaying.</summary>
public interface ISideEffectLedger
{
    IReadOnlyCollection<SideEffectEntry> Entries { get; }

    SideEffectEntry? Find(string key);

    bool TryBegin(string key, string tool, string payloadHash);

    void Complete(string key, string result);

    void MarkUncertain(string key);

    void MarkRetryableFailure(string key);

    bool TryRetry(string key);

    IReadOnlyList<SideEffectEntry> NeedingReconciliation();
}

/// <summary>Records every external write so retries are safe and uncertain outcomes force reconciliation (spec 9.3).</summary>
public sealed class SideEffectLedger : ISideEffectLedger
{
    private readonly ConcurrentDictionary<string, SideEffectEntry> _entries = new(StringComparer.Ordinal);

    public IReadOnlyCollection<SideEffectEntry> Entries => _entries.Values.ToList();

    public SideEffectEntry? Find(string key) => _entries.GetValueOrDefault(key);

    public bool TryBegin(string key, string tool, string payloadHash) =>
        _entries.TryAdd(key, new SideEffectEntry(key, tool, payloadHash, EffectStatus.Started, null));

    public void Complete(string key, string result) =>
        _entries.AddOrUpdate(key, _ => throw new InvalidOperationException(), (_, e) => e with { Status = EffectStatus.Succeeded, Result = result });

    public void MarkUncertain(string key) =>
        _entries.AddOrUpdate(key, _ => throw new InvalidOperationException(), (_, e) => e with { Status = EffectStatus.UncertainOutcome });

    public void MarkRetryableFailure(string key) =>
        _entries.AddOrUpdate(key, _ => throw new InvalidOperationException(), (_, e) => e with { Status = EffectStatus.FailedRetryable });

    public bool TryRetry(string key)
    {
        while (_entries.TryGetValue(key, out var entry))
        {
            if (entry.Status != EffectStatus.FailedRetryable)
            {
                return false;
            }

            if (_entries.TryUpdate(key, entry with { Status = EffectStatus.Started }, entry))
            {
                return true;
            }
        }

        return false;
    }

    public IReadOnlyList<SideEffectEntry> NeedingReconciliation() =>
        [.. _entries.Values.Where(e => e.Status is EffectStatus.Started or EffectStatus.UncertainOutcome)];
}

public enum ToolOutcome { Completed, Denied, ApprovalRequired, Failed, NeedsReconciliation }

public sealed record ToolCallResult(ToolOutcome Outcome, string Reason, string? Output, EvidenceRecord? Receipt);

/// <summary>Thrown by adapters when the remote system reports a definite failure; the gateway maps it to a retryable failed outcome.</summary>
public sealed class ToolCallFailedException(string message) : Exception(message);

public sealed record ToolCall(
    string ToolName, string Resource, Classification DataClassification, string NormalizedArguments, string AgentId,
    CapabilityGrant? Grant, ApprovalRequest? Approval, string? ApprovalToken);

/// <summary>Single choke point for tool use: registry, policy, approval, ledger, receipt (spec 10.2).</summary>
public sealed class ToolGateway
{
    private readonly ToolRegistry _registry;
    private readonly IPolicyDecisionPoint _policy;
    private readonly IToolAdapter _adapter;
    private readonly ISideEffectLedger _ledger;
    private readonly IClock _clock;

    public ToolGateway(ToolRegistry registry, IPolicyDecisionPoint policy, IToolAdapter adapter, ISideEffectLedger ledger, IClock clock)
    {
        _registry = registry;
        _policy = policy;
        _adapter = adapter;
        _ledger = ledger;
        _clock = clock;
    }

    public async Task<ToolCallResult> InvokeAsync(ToolCall call, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        var tool = _registry.Find(call.ToolName);
        if (tool is null)
        {
            return new ToolCallResult(ToolOutcome.Denied, "Tool not registered or not approved.", null, null);
        }

        var now = _clock.UtcNow;
        var decision = _policy.Decide(
            new ToolRequest(tool.Name, tool.Class, call.Resource, call.DataClassification, call.NormalizedArguments, call.AgentId), call.Grant, now);
        if (decision.Effect == PolicyEffect.Deny)
        {
            return new ToolCallResult(ToolOutcome.Denied, decision.Reason, null, null);
        }

        var payloadHash = ApprovalRequest.HashPayload(tool.Name, call.Resource, call.NormalizedArguments);
        var key = $"{call.Grant!.ExecutionId}:{payloadHash}";
        var existing = _ledger.Find(key);
        if (existing?.Status == EffectStatus.Succeeded)
        {
            return Receipt(tool, existing.Result!, "Replayed from ledger.", payloadHash);
        }

        if (existing is not null && existing.Status != EffectStatus.FailedRetryable)
        {
            return new ToolCallResult(ToolOutcome.NeedsReconciliation, "Previous attempt outcome unknown.", null, null);
        }

        if (decision.Effect == PolicyEffect.RequireApproval)
        {
            if (call.Approval is null || call.ApprovalToken is null)
            {
                return new ToolCallResult(ToolOutcome.ApprovalRequired, decision.Reason, null, null);
            }

            var consumed = call.Approval.Consume(call.ApprovalToken, tool.Name, call.Resource, call.NormalizedArguments, now);
            if (!consumed.IsSuccess)
            {
                return new ToolCallResult(ToolOutcome.Denied, consumed.Error!.Message, null, null);
            }
        }

        if (tool.Class >= ToolClass.CreateReversible)
        {
            var began = existing?.Status == EffectStatus.FailedRetryable
                ? _ledger.TryRetry(key)
                : _ledger.TryBegin(key, tool.Name, payloadHash);
            if (!began)
            {
                var concurrent = _ledger.Find(key);
                return concurrent?.Status == EffectStatus.Succeeded
                    ? Receipt(tool, concurrent.Result!, "Replayed from ledger.", payloadHash)
                    : new ToolCallResult(ToolOutcome.NeedsReconciliation, "A concurrent write with this idempotency key is in progress.", null, null);
            }
        }

        try
        {
            var output = await _adapter.InvokeAsync(tool.Name, call.NormalizedArguments, key, cancellationToken).ConfigureAwait(false);
            if (tool.Class >= ToolClass.CreateReversible)
            {
                _ledger.Complete(key, output);
            }

            return Receipt(tool, output, "ok", payloadHash);
        }
        catch (ToolCallFailedException ex)
        {
            // The adapter reported a definite remote failure: nothing landed, so keep the entry retryable.
            if (tool.Class >= ToolClass.CreateReversible)
            {
                _ledger.MarkRetryableFailure(key);
            }

            return new ToolCallResult(ToolOutcome.Failed, ex.Message, null, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Adapter-side timeout: whether the write landed is unknown; record it instead of leaving the entry stuck at Started.
            if (tool.Class >= ToolClass.CreateReversible)
            {
                if (tool.Idempotent)
                {
                    _ledger.MarkRetryableFailure(key);
                }
                else
                {
                    _ledger.MarkUncertain(key);
                }
            }

            return new ToolCallResult(ToolOutcome.Failed, "Tool call timed out.", null, null);
        }
        catch (OperationCanceledException)
        {
            // Caller cancelled: the write may or may not have landed; mark it, then let cancellation propagate.
            if (tool.Class >= ToolClass.CreateReversible)
            {
                if (tool.Idempotent)
                {
                    _ledger.MarkRetryableFailure(key);
                }
                else
                {
                    _ledger.MarkUncertain(key);
                }
            }

            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (tool.Class >= ToolClass.CreateReversible && !tool.Idempotent)
            {
                _ledger.MarkUncertain(key);
                return new ToolCallResult(ToolOutcome.NeedsReconciliation, "Non-idempotent write failed with uncertain outcome.", null, null);
            }

            if (tool.Class >= ToolClass.CreateReversible)
            {
                _ledger.MarkRetryableFailure(key);
            }

            return new ToolCallResult(ToolOutcome.Failed, ex.GetType().Name, null, null);
        }
    }

    private ToolCallResult Receipt(ToolRegistration tool, string output, string reason, string payloadHash) =>
        new(ToolOutcome.Completed, reason, output,
            new EvidenceRecord($"RCPT-{payloadHash[7..15]}", EvidenceType.ToolReceipt, $"tool://{tool.Name}", ContentHash.Sha256(output), null, _clock.UtcNow));
}
