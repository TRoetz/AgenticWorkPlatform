using System.Collections.Concurrent;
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
        Path.Combine(_root, Sanitize(instanceId), Sanitize(stepKey) + ".json");

    internal static string Sanitize(string value)
    {
        var chars = value.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray();
        return new string(chars);
    }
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
                    // Files are named by instance id (sanitized); Find/All key on that, not the approval id.
                    _items[Path.GetFileNameWithoutExtension(file)] = record.ToRequest();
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
            _items[instanceId] = approval;
            var path = Path.Combine(_root, FileDurableJournal.Sanitize(instanceId) + ".json");
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(ApprovalRecord.From(approval), Options));
            File.Move(temp, path, overwrite: true);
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
        ApprovalStatus Status, ApprovalEvent? Decision, long RowVersion)
    {
        public static ApprovalRecord From(ApprovalRequest approval) => new(
            approval.Id, approval.Type, approval.RequesterId, approval.ActionType, approval.TargetResource,
            approval.NormalizedArguments, approval.EligibleApprovers, approval.ExpiresAt, approval.PolicyReason,
            approval.Token, approval.Status, approval.Decision, approval.RowVersion);

        public ApprovalRequest ToRequest() => ApprovalRequest.Restore(
            Id, Type, RequesterId, ActionType, TargetResource, NormalizedArguments, EligibleApprovers, ExpiresAt,
            PolicyReason, Token, Status, Decision, RowVersion);
    }
}