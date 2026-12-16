using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentPlatform.Governance.Domain;
using AgentPlatform.SharedKernel;

namespace AgentPlatform.Orchestration.Durable;

/// <summary>File-backed durable journal: one file per (instance, step) so suspended runs survive restarts.</summary>
public sealed class FileDurableJournal : IDurableJournal
{
    private readonly string _root;
    private readonly object _gate = new();

    public FileDurableJournal(string root) => _root = root;

    public bool TryGet(string instanceId, string stepKey, out string? json)
    {
        var path = PathFor(instanceId, stepKey);
        json = File.Exists(path) ? File.ReadAllText(path) : null;
        return json is not null;
    }

    public void Put(string instanceId, string stepKey, string json)
    {
        lock (_gate)
        {
            var path = PathFor(instanceId, stepKey);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
        }
    }

    private string PathFor(string instanceId, string stepKey) =>
        Path.Combine(_root, DirectoryName(instanceId), FileNameFor(instanceId, stepKey));

    internal static string Sanitize(string value)
    {
        var chars = value.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray();
        return new string(chars);
    }

    /// <summary>Distinct keys that sanitize identically stay distinct on disk via a content-hash suffix.</summary>
    internal static string DirectoryName(string instanceId) => $"{Sanitize(instanceId)}-{Suffix(instanceId)}";

    internal static string FileName(string key) => $"{Sanitize(key)}-{Suffix(key)}.json";

    private static string FileNameFor(string instanceId, string stepKey) =>
        $"{Sanitize(stepKey)}-{Suffix(instanceId + "|" + stepKey)}.json";

    private static string Suffix(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..8];
}

/// <summary>File-backed approval store: one JSON record per instance, reloaded at startup so gates survive restarts.</summary>
public sealed class FileApprovalStore : IApprovalStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new JsonStringEnumConverter() },
    };
    private readonly ConcurrentDictionary<string, ApprovalRequest> _items = new(StringComparer.Ordinal);
    private readonly string _root;
    private readonly object _gate = new();

    public FileApprovalStore(string root)
    {
        _root = root;
        Directory.CreateDirectory(root);
        foreach (var file in Directory.EnumerateFiles(root, "*.json"))
        {
            try
            {
                var record = JsonSerializer.Deserialize<ApprovalRecord>(File.ReadAllText(file), Options);
                if (record is not null)
                {
                    // Current records embed the raw instance id; legacy files keyed by sanitized stem still load.
                    _items[record.InstanceId ?? Path.GetFileNameWithoutExtension(file)] = record.ToRequest();
                }
            }
            catch (JsonException)
            {
                // Corrupt or partial record: leave it out rather than fail startup.
            }
        }
    }

    public ApprovalRequest? Find(string instanceId) => _items.GetValueOrDefault(instanceId);

    public void Save(string instanceId, ApprovalRequest approval)
    {
        lock (_gate)
        {
            var path = Path.Combine(_root, FileDurableJournal.FileName(instanceId));
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(ApprovalRecord.From(approval, instanceId), Options));
            File.Move(temp, path, overwrite: true);

            // A pre-suffix legacy file would reappear on reload under the same key; drop it once superseded.
            File.Delete(Path.Combine(_root, FileDurableJournal.Sanitize(instanceId) + ".json"));
            _items[instanceId] = approval;
        }
    }

    public IEnumerable<KeyValuePair<string, ApprovalRequest>> All() => _items;

    /// <summary>Deletes the gate from memory and disk so a deleted work item leaves no dangling approval.</summary>
    public void Remove(string instanceId)
    {
        lock (_gate)
        {
            _items.TryRemove(instanceId, out _);
            try
            {
                File.Delete(Path.Combine(_root, FileDurableJournal.FileName(instanceId)));
                File.Delete(Path.Combine(_root, FileDurableJournal.Sanitize(instanceId) + ".json"));
            }
            catch (IOException)
            {
                // Best-effort: the in-memory removal already unblocks the gate; a stale file is inert.
            }
        }
    }

    private sealed record ApprovalRecord(
        Ulid Id, ApprovalType Type, string RequesterId, string ActionType, string TargetResource, string NormalizedArguments,
        IReadOnlyCollection<string> EligibleApprovers, DateTimeOffset ExpiresAt, string PolicyReason, string Token,
        ApprovalStatus Status, ApprovalEvent? Decision, long RowVersion, string? InstanceId = null)
    {
        public static ApprovalRecord From(ApprovalRequest approval, string instanceId) => new(
            approval.Id, approval.Type, approval.RequesterId, approval.ActionType, approval.TargetResource,
            approval.NormalizedArguments, approval.EligibleApprovers, approval.ExpiresAt, approval.PolicyReason,
            approval.Token, approval.Status, approval.Decision, approval.RowVersion, instanceId);

        public ApprovalRequest ToRequest() => ApprovalRequest.Restore(
            Id, Type, RequesterId, ActionType, TargetResource, NormalizedArguments, EligibleApprovers, ExpiresAt,
            PolicyReason, Token, Status, Decision, RowVersion);
    }
}