using AgentPlatform.Governance.Domain;
using AgentPlatform.SharedKernel;
using AgentPlatform.ToolGateway;
using FluentAssertions;
using Gateway = AgentPlatform.ToolGateway.ToolGateway;

namespace AgentPlatform.UnitTests;

/// <summary>Gateway failure semantics: definite failures stay retryable, timeouts/cancellations reconcile (B4/I10).</summary>
public sealed class ToolGatewayFailureTests
{
    private static CapabilityGrant Grant() =>
        new(Ulid.New(DateTimeOffset.UtcNow), [new ToolScope("publish", "repo/")],
            Classification.Internal, DateTimeOffset.UtcNow.AddMinutes(5));

    private static ApprovalRequest ApprovedApproval(DateTimeOffset now, CapabilityGrant grant)
    {
        var approval = new ApprovalRequest(Ulid.New(now), ApprovalType.ConsequentialAction, "requester", "publish", "repo/x",
            "{}", ["reviewer"], now.AddMinutes(5), "review required");
        approval.Resolve("reviewer", ApprovalStatus.Approved, null, 0, now, DefaultPolicyDecisionPoint.Version);
        return approval;
    }

    private static ToolCall Call(CapabilityGrant grant, string tool)
    {
        var approval = ApprovedApproval(DateTimeOffset.UtcNow, grant);
        return new ToolCall(tool, "repo/x", Classification.Internal, "{}", "agent", grant, approval, approval.Token);
    }

    private static Gateway CreateGateway(IToolAdapter adapter, SideEffectLedger ledger, params ToolRegistration[] tools)
    {
        var registry = new ToolRegistry();
        foreach (var tool in tools)
        {
            registry.Register(tool);
        }

        return new Gateway(registry, new DefaultPolicyDecisionPoint(), adapter, ledger, new SystemClock());
    }

    private static string KeyOf(CapabilityGrant grant) =>
        $"{grant.ExecutionId}:{ApprovalRequest.HashPayload("publish", "repo/x", "{}")}";

    [Fact]
    public async Task Definite_adapter_failure_stays_retryable_not_uncertain()
    {
        var ledger = new SideEffectLedger();
        var grant = Grant();
        var gateway = CreateGateway(new ThrowingAdapter(new ToolCallFailedException("MCP tool 'publish' failed: boom")), ledger,
            new ToolRegistration("publish", ToolClass.CreateReversible, "mcp", ToolReviewState.Approved, false));

        var result = await gateway.InvokeAsync(Call(grant, "publish"), CancellationToken.None);

        result.Outcome.Should().Be(ToolOutcome.Failed);
        result.Reason.Should().Contain("boom");
        ledger.Find(KeyOf(grant))!.Status.Should().Be(EffectStatus.FailedRetryable);
        ledger.NeedingReconciliation().Should().BeEmpty();
        ledger.TryRetry(KeyOf(grant)).Should().BeTrue();
    }

    [Fact]
    public async Task Timeout_on_non_idempotent_write_records_uncertainty()
    {
        var ledger = new SideEffectLedger();
        var grant = Grant();
        var gateway = CreateGateway(new ThrowingAdapter(new TaskCanceledException()), ledger,
            new ToolRegistration("publish", ToolClass.CreateReversible, "mcp", ToolReviewState.Approved, false));

        var result = await gateway.InvokeAsync(Call(grant, "publish"), CancellationToken.None);

        result.Outcome.Should().Be(ToolOutcome.Failed);
        result.Reason.Should().Be("Tool call timed out.");
        ledger.Find(KeyOf(grant))!.Status.Should().Be(EffectStatus.UncertainOutcome);
        ledger.NeedingReconciliation().Select(e => e.IdempotencyKey).Should().BeEquivalentTo([KeyOf(grant)]);
    }

    [Fact]
    public async Task Timeout_on_idempotent_write_stays_retryable()
    {
        var ledger = new SideEffectLedger();
        var grant = Grant();
        var gateway = CreateGateway(new ThrowingAdapter(new TaskCanceledException()), ledger,
            new ToolRegistration("publish", ToolClass.CreateReversible, "mcp", ToolReviewState.Approved, true));

        var result = await gateway.InvokeAsync(Call(grant, "publish"), CancellationToken.None);

        result.Outcome.Should().Be(ToolOutcome.Failed);
        ledger.Find(KeyOf(grant))!.Status.Should().Be(EffectStatus.FailedRetryable);
        ledger.NeedingReconciliation().Should().BeEmpty();
    }

    [Fact]
    public async Task Caller_cancellation_propagates_and_marks_uncertainty()
    {
        var ledger = new SideEffectLedger();
        var grant = Grant();
        var gateway = CreateGateway(new ThrowingAdapter(new OperationCanceledException()), ledger,
            new ToolRegistration("publish", ToolClass.CreateReversible, "mcp", ToolReviewState.Approved, false));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => gateway.InvokeAsync(Call(grant, "publish"), cts.Token));
        ledger.Find(KeyOf(grant))!.Status.Should().Be(EffectStatus.UncertainOutcome);
    }

    private sealed class ThrowingAdapter(Exception failure) : IToolAdapter
    {
        public Task<string> InvokeAsync(string toolName, string normalizedArguments, string idempotencyKey, CancellationToken cancellationToken) =>
            throw failure;
    }
}