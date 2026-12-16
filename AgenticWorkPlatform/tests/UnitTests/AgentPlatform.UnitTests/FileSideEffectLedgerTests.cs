using AgentPlatform.ToolGateway;
using FluentAssertions;

namespace AgentPlatform.UnitTests;

/// <summary>The durable journal must survive restarts and keep collision-prone keys apart (B4).</summary>
public sealed class FileSideEffectLedgerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "awp-ledger-tests", Guid.NewGuid().ToString("N"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Entries_survive_a_restart()
    {
        var first = new FileSideEffectLedger(_root);
        first.TryBegin("exec:payload-a", "publish", "hash-a").Should().BeTrue();
        first.TryBegin("exec:payload-a", "publish", "hash-a").Should().BeFalse();
        first.Complete("exec:payload-a", "{\"ok\":true}");

        var restarted = new FileSideEffectLedger(_root);
        restarted.Find("exec:payload-a")!.Status.Should().Be(EffectStatus.Succeeded);
        restarted.Find("exec:payload-a")!.Result.Should().Be("{\"ok\":true}");
        restarted.TryBegin("exec:payload-a", "publish", "hash-a").Should().BeFalse();
    }

    [Fact]
    public void Uncertain_and_failed_entries_reconcile_or_retry_after_restart()
    {
        var first = new FileSideEffectLedger(_root);
        first.TryBegin("k1", "publish", "h1");
        first.MarkUncertain("k1");
        first.TryBegin("k2", "publish", "h2");
        first.MarkRetryableFailure("k2");

        var restarted = new FileSideEffectLedger(_root);
        restarted.NeedingReconciliation().Select(e => e.IdempotencyKey).Should().BeEquivalentTo(["k1"]);
        restarted.TryRetry("k2").Should().BeTrue();
        restarted.Find("k2")!.Status.Should().Be(EffectStatus.Started);
        restarted.TryRetry("k1").Should().BeFalse();
    }

    [Fact]
    public void Keys_that_sanitize_identically_keep_distinct_entries()
    {
        var ledger = new FileSideEffectLedger(_root);
        ledger.TryBegin("gate:pkg-1", "gate", "h").Should().BeTrue();
        ledger.TryBegin("gate_pkg_1", "gate", "h").Should().BeTrue();

        var restarted = new FileSideEffectLedger(_root);
        restarted.Find("gate:pkg-1")!.IdempotencyKey.Should().Be("gate:pkg-1");
        restarted.Find("gate_pkg_1")!.IdempotencyKey.Should().Be("gate_pkg_1");
    }

    [Fact]
    public void Corrupt_journal_files_are_skipped_not_fatal()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "corrupt.json"), "{ not json");
        File.WriteAllText(Path.Combine(_root, "empty.json"), string.Empty);

        var ledger = new FileSideEffectLedger(_root);
        ledger.Entries.Should().BeEmpty();
        ledger.TryBegin("fresh", "tool", "h").Should().BeTrue();
    }
}