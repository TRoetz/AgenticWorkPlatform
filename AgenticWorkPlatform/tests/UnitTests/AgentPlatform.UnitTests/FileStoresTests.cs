using System.Text.Json;
using AgentPlatform.Governance.Domain;
using AgentPlatform.Orchestration.Durable;
using AgentPlatform.SharedKernel;
using FluentAssertions;

namespace AgentPlatform.UnitTests;

public sealed class FileStoresTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "awp-store-tests", Guid.NewGuid().ToString("N"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Journal_keeps_steps_whose_keys_sanitize_identically()
    {
        var journal = new FileDurableJournal(_root);
        journal.Put("item:1", "step:a", "first");
        journal.Put("item_1", "step_a", "second");

        journal.TryGet("item:1", "step:a", out var a).Should().BeTrue();
        a.Should().Be("first");
        journal.TryGet("item_1", "step_a", out var b).Should().BeTrue();
        b.Should().Be("second");

        var reopened = new FileDurableJournal(_root);
        reopened.TryGet("item:1", "step:a", out var ra).Should().BeTrue();
        ra.Should().Be("first");
        reopened.TryGet("item_1", "step_a", out var rb).Should().BeTrue();
        rb.Should().Be("second");
    }

    [Fact]
    public void Approval_store_keys_by_raw_instance_id_after_reload()
    {
        var store = new FileApprovalStore(_root);
        var now = DateTimeOffset.UtcNow;
        var first = NewApproval(now);
        var second = NewApproval(now);
        // Both ids sanitize to the same stem ("gate_pkg"); only the hash suffix keeps them apart.
        store.Save("gate:pkg", first);
        store.Save("gate/pkg", second);

        var reopened = new FileApprovalStore(_root);
        reopened.Find("gate:pkg")!.Id.Should().Be(first.Id);
        reopened.Find("gate/pkg")!.Id.Should().Be(second.Id);
        reopened.All().Select(pair => pair.Key).Should().BeEquivalentTo(["gate:pkg", "gate/pkg"]);
    }

    [Fact]
    public void Approval_store_removes_both_current_and_legacy_files()
    {
        var store = new FileApprovalStore(_root);
        store.Save("gate:pkg", NewApproval(DateTimeOffset.UtcNow));
        File.WriteAllText(Path.Combine(_root, "gate_pkg.json"), "{}");

        store.Remove("gate:pkg");

        Directory.GetFiles(_root).Should().BeEmpty();
    }

    [Fact]
    public void Approval_store_survives_corrupt_files()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "corrupt.json"), "{ not json");
        var store = new FileApprovalStore(_root);
        store.Find("gate:pkg-1").Should().BeNull();
    }

    private static ApprovalRequest NewApproval(DateTimeOffset now) =>
        new(Ulid.New(now), ApprovalType.ConsequentialAction, "requester", "publish", "repo/x",
            "{\"title\":\"x\"}", ["reviewer"], now.AddMinutes(5), "review required");
}