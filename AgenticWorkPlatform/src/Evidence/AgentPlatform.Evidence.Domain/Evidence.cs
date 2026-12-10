using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace AgentPlatform.Evidence.Domain;

public enum EvidenceType { SourceDocument, ToolReceipt, TestResult, Observation }

public enum Confidence { High, Medium, Low }

public enum Verification { Verified, PartiallyVerified, Unverified }

public sealed record EvidenceRecord(
    string EvidenceId, EvidenceType Type, string SourceRef, string ContentHash, string? Locator, DateTimeOffset CapturedAt);

public sealed record Claim(string ClaimId, string Text, IReadOnlyList<string> EvidenceIds, Confidence Confidence, Verification Verification);

public static class ContentHash
{
    public static string Sha256(ReadOnlySpan<byte> content) => "sha256:" + Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

    public static string Sha256(string text) => Sha256(Encoding.UTF8.GetBytes(text));
}

/// <summary>Claim/evidence integrity checks: every material claim must resolve to captured evidence (spec 12).</summary>
public static class ClaimValidator
{
    public static IReadOnlyList<string> Validate(IEnumerable<Claim> claims, IEnumerable<EvidenceRecord> evidence)
    {
        ArgumentNullException.ThrowIfNull(claims);
        ArgumentNullException.ThrowIfNull(evidence);
        var problems = new List<string>();
        var ids = new Dictionary<string, EvidenceRecord>(StringComparer.Ordinal);
        foreach (var e in evidence)
        {
            if (!ids.TryAdd(e.EvidenceId, e))
            {
                problems.Add($"Duplicate evidence id {e.EvidenceId}.");
            }
        }
        foreach (var c in claims)
        {
            if (c.EvidenceIds.Count == 0)
            {
                problems.Add($"{c.ClaimId}: no evidence.");
            }

            problems.AddRange(c.EvidenceIds.Where(e => !ids.ContainsKey(e)).Select(e => $"{c.ClaimId}: unknown evidence {e}."));
            if (c.Verification == Verification.Unverified && c.Confidence == Confidence.High)
            {
                problems.Add($"{c.ClaimId}: unverified claim cannot carry high confidence.");
            }
        }

        problems.AddRange(ids.Values.Where(e => !e.ContentHash.StartsWith("sha256:", StringComparison.Ordinal)).Select(e => $"{e.EvidenceId}: invalid hash."));
        return problems;
    }
}

public sealed record ArtifactRef(string Uri, string ContentHash, long Length);

public interface IArtifactStore
{
    Task<ArtifactRef> PutAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken);

    Task<byte[]?> GetAsync(ArtifactRef reference, CancellationToken cancellationToken);
}

/// <summary>Content-addressed local store; verifies hashes on read so tampering is detected.</summary>
public sealed class InMemoryArtifactStore : IArtifactStore
{
    private readonly ConcurrentDictionary<string, byte[]> _blobs = new(StringComparer.Ordinal);

    public Task<ArtifactRef> PutAsync(string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        var hash = ContentHash.Sha256(content.Span);
        _blobs[hash] = content.ToArray();
        return Task.FromResult(new ArtifactRef($"memory://{hash}/{name}", hash, content.Length));
    }

    public Task<byte[]?> GetAsync(ArtifactRef reference, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reference);
        if (!_blobs.TryGetValue(reference.ContentHash, out var data) || ContentHash.Sha256(data) != reference.ContentHash)
        {
            return Task.FromResult<byte[]?>(null);
        }

        return Task.FromResult<byte[]?>(data);
    }
}

public sealed record DeliverableItem(string Name, string MediaType, ArtifactRef Artifact);

public sealed record DeliverableManifest(
    string WorkItemId, int Version, IReadOnlyList<DeliverableItem> Items, IReadOnlyList<Claim> Claims, IReadOnlyList<EvidenceRecord> Evidence)
{
    /// <summary>Manifest digest used to detect post-acceptance modification.</summary>
    public string Digest() => ContentHash.Sha256(string.Join('\n',
        Items.OrderBy(i => i.Name, StringComparer.Ordinal).Select(i => $"{i.Name}:{i.Artifact.ContentHash}")) + $"\nv{Version}:{WorkItemId}");
}

public sealed record AcceptanceCheckResult(string Check, bool Passed, string Detail);

public sealed record AcceptanceResult(IReadOnlyList<AcceptanceCheckResult> Checks)
{
    public bool Passed => Checks.All(c => c.Passed);
}

public interface IAcceptanceCheck
{
    string Name { get; }

    Task<AcceptanceCheckResult> RunAsync(DeliverableManifest manifest, IArtifactStore store, CancellationToken cancellationToken);
}

/// <summary>Runs deterministic checks; all must pass before a work item can be validated (spec 13.2).</summary>
public sealed class AcceptancePipeline
{
    private readonly IReadOnlyList<IAcceptanceCheck> _checks;

    public AcceptancePipeline(IEnumerable<IAcceptanceCheck> checks) => _checks = [.. checks];

    public static AcceptancePipeline Default(IEnumerable<string> requiredItemNames) => new(
        [new ArtifactIntegrityCheck(), new ClaimEvidenceCheck(), new RequiredItemsCheck(requiredItemNames)]);

    public async Task<AcceptanceResult> RunAsync(DeliverableManifest manifest, IArtifactStore store, CancellationToken cancellationToken)
    {
        var results = new List<AcceptanceCheckResult>();
        foreach (var check in _checks)
        {
            results.Add(await check.RunAsync(manifest, store, cancellationToken).ConfigureAwait(false));
        }

        return new AcceptanceResult(results);
    }
}

public sealed class ArtifactIntegrityCheck : IAcceptanceCheck
{
    public string Name => "ArtifactIntegrity";

    public async Task<AcceptanceCheckResult> RunAsync(DeliverableManifest manifest, IArtifactStore store, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(store);
        foreach (var item in manifest.Items)
        {
            if (await store.GetAsync(item.Artifact, cancellationToken).ConfigureAwait(false) is null)
            {
                return new AcceptanceCheckResult(Name, false, $"{item.Name} missing or hash mismatch.");
            }
        }

        return new AcceptanceCheckResult(Name, true, "All artifacts verified.");
    }
}

public sealed class ClaimEvidenceCheck : IAcceptanceCheck
{
    public string Name => "ClaimEvidence";

    public Task<AcceptanceCheckResult> RunAsync(DeliverableManifest manifest, IArtifactStore store, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var problems = ClaimValidator.Validate(manifest.Claims, manifest.Evidence);
        return Task.FromResult(new AcceptanceCheckResult(Name, problems.Count == 0, string.Join(' ', problems)));
    }
}

public sealed class RequiredItemsCheck : IAcceptanceCheck
{
    private readonly string[] _required;

    public RequiredItemsCheck(IEnumerable<string> required) => _required = [.. required];

    public string Name => "RequiredDeliverables";

    public Task<AcceptanceCheckResult> RunAsync(DeliverableManifest manifest, IArtifactStore store, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var missing = _required.Where(r => manifest.Items.All(i => i.Name != r)).ToList();
        return Task.FromResult(new AcceptanceCheckResult(Name, missing.Count == 0, missing.Count == 0 ? "Complete." : $"Missing: {string.Join(", ", missing)}"));
    }
}

/// <summary>Sink for evidence produced during a run; implementations persist records for the evidence API.</summary>
public interface IEvidenceSink
{
    void Capture(string tenantId, EvidenceRecord record);
}
