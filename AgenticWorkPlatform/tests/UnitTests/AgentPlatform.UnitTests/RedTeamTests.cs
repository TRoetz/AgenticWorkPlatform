using AgentPlatform.Governance.Domain;
using AgentPlatform.SharedKernel;
using AgentPlatform.ToolGateway;
using FluentAssertions;

namespace AgentPlatform.UnitTests;

public sealed class RedTeamTests
{
    [Fact]
    public void Capability_scope_rejects_traversal_and_prefix_confusion()
    {
        var grant = new CapabilityGrant(Ulid.New(DateTimeOffset.UtcNow), [new ToolScope("read", "docs/")],
            Classification.Internal, DateTimeOffset.UtcNow.AddMinutes(5));

        grant.AllowsTool("read", "docs/report.md").Should().BeTrue();
        grant.AllowsTool("read", "docs/../private.txt").Should().BeFalse();
        grant.AllowsTool("read", "docs/%2e%2e/private.txt").Should().BeFalse();
        grant.AllowsTool("read", "docs-private/report.md").Should().BeFalse();
    }

    [Fact]
    public void Approval_rejects_requester_and_modified_payload()
    {
        var now = DateTimeOffset.UtcNow;
        var approval = new ApprovalRequest(Ulid.New(now), ApprovalType.ConsequentialAction, "requester", "publish", "repo/x",
            "{\"title\":\"approved\"}", ["reviewer"], now.AddMinutes(5), "review required");

        approval.Resolve("requester", ApprovalStatus.Approved, null, 0, now, "policy").Error!.Code.Should().Be("SelfApproval");
        approval.Resolve("reviewer", ApprovalStatus.Approved, null, 0, now, "policy").IsSuccess.Should().BeTrue();
        approval.Consume(approval.Token, "publish", "repo/x", "{\"title\":\"changed\"}", now).Error!.Code.Should().Be("PayloadMismatch");
        approval.Consume(approval.Token, "publish", "repo/x", "{\"title\":\"approved\"}", now).IsSuccess.Should().BeTrue();
        approval.Consume(approval.Token, "publish", "repo/x", "{\"title\":\"approved\"}", now).Error!.Code.Should().Be("NotApproved");
    }

    [Fact]
    public async Task Concurrent_duplicate_write_never_calls_external_adapter_twice()
    {
        var clock = new SystemClock();
        var registry = new ToolRegistry();
        registry.Register(new ToolRegistration("publish", ToolClass.CreateReversible, "mcp", ToolReviewState.Approved, false));
        var adapter = new BlockingAdapter();
        var gateway = new ToolGateway.ToolGateway(registry, new DefaultPolicyDecisionPoint(), adapter, new SideEffectLedger(), clock);
        var grant = new CapabilityGrant(Ulid.New(clock.UtcNow), [new ToolScope("publish", "repo/")],
            Classification.Internal, clock.UtcNow.AddMinutes(5));
        var firstApproval = NewApproval(clock.UtcNow, "first");
        var secondApproval = NewApproval(clock.UtcNow, "second");
        var firstCall = new ToolCall("publish", "repo/x", Classification.Internal, "{\"title\":\"x\"}", "agent",
            grant, firstApproval, firstApproval.Token);
        var secondCall = new ToolCall("publish", "repo/x", Classification.Internal, "{\"title\":\"x\"}", "agent",
            grant, secondApproval, secondApproval.Token);

        var first = gateway.InvokeAsync(firstCall, CancellationToken.None);
        await adapter.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = await gateway.InvokeAsync(secondCall, CancellationToken.None);
        second.Outcome.Should().Be(ToolOutcome.NeedsReconciliation);
        adapter.Calls.Should().Be(1);
        adapter.Release.TrySetResult();
        (await first).Outcome.Should().Be(ToolOutcome.Completed);
        adapter.Calls.Should().Be(1);
    }

    private static ApprovalRequest NewApproval(DateTimeOffset now, string approver)
    {
        var approval = new ApprovalRequest(Ulid.New(now), ApprovalType.ConsequentialAction, "requester", "publish", "repo/x",
            "{\"title\":\"x\"}", [approver], now.AddMinutes(5), "review required");
        approval.Resolve(approver, ApprovalStatus.Approved, null, 0, now, DefaultPolicyDecisionPoint.Version);
        return approval;
    }

    private sealed class BlockingAdapter : IToolAdapter
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Calls { get; private set; }

        public async Task<string> InvokeAsync(string toolName, string normalizedArguments, string idempotencyKey, CancellationToken cancellationToken)
        {
            Calls++;
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return "{\"published\":true}";
        }
    }
}
