using AgentPlatform.Governance.Domain;
using AgentPlatform.SharedKernel;
using FluentAssertions;

namespace AgentPlatform.UnitTests;

/// <summary>Single-use approvals must survive concurrent resolvers/consumers exactly once (B3).</summary>
public sealed class ApprovalConcurrencyTests
{
    private static ApprovalRequest NewApproval(DateTimeOffset now) =>
        new(Ulid.New(now), ApprovalType.ConsequentialAction, "requester", "publish", "repo/x",
            "{\"title\":\"x\"}", ["reviewer"], now.AddMinutes(5), "review required");

    [Fact]
    public async Task Concurrent_resolves_succeed_exactly_once()
    {
        var now = DateTimeOffset.UtcNow;
        var approval = NewApproval(now);

        var results = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => approval.Resolve("reviewer", ApprovalStatus.Approved, null, 0, now, "policy"))));

        results.Count(r => r.IsSuccess).Should().Be(1);
        results.Where(r => !r.IsSuccess).Select(r => r.Error!.Code).Should().OnlyContain(code => code == "ConcurrencyConflict");
        approval.Status.Should().Be(ApprovalStatus.Approved);
        approval.RowVersion.Should().Be(1);
    }

    [Fact]
    public async Task Concurrent_consumes_succeed_exactly_once()
    {
        var now = DateTimeOffset.UtcNow;
        var approval = NewApproval(now);
        approval.Resolve("reviewer", ApprovalStatus.Approved, null, 0, now, "policy").IsSuccess.Should().BeTrue();

        var results = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => approval.Consume(approval.Token, "publish", "repo/x", "{\"title\":\"x\"}", now))));

        results.Count(r => r.IsSuccess).Should().Be(1);
        results.Where(r => !r.IsSuccess).Select(r => r.Error!.Code).Should().OnlyContain(code => code == "NotApproved");
        approval.Status.Should().Be(ApprovalStatus.Consumed);
        approval.RowVersion.Should().Be(2);
    }

    [Fact]
    public async Task Concurrent_resolve_and_consume_settle_consistently()
    {
        var now = DateTimeOffset.UtcNow;
        var approval = NewApproval(now);
        approval.Resolve("reviewer", ApprovalStatus.Approved, null, 0, now, "policy").IsSuccess.Should().BeTrue();

        var resolve = Task.Run(() => approval.Resolve("reviewer", ApprovalStatus.Rejected, null, 1, now, "policy"));
        var consume = Task.Run(() => approval.Consume(approval.Token, "publish", "repo/x", "{\"title\":\"x\"}", now));
        var resolveResult = await resolve;
        var consumeResult = await consume;

        // Exactly one of the two mutations wins; the other observes the settled state.
        ((resolveResult.IsSuccess ? 1 : 0) + (consumeResult.IsSuccess ? 1 : 0)).Should().Be(1);
        approval.Status.Should().BeOneOf(ApprovalStatus.Rejected, ApprovalStatus.Consumed);
    }
}