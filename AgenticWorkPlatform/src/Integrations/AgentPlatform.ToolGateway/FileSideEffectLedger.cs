using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentPlatform.ToolGateway;

/// <summary>
/// File-backed <see cref="ISideEffectLedger"/>: journal entries survive process restarts so a crash mid-write
/// reconciles instead of replaying the side effect. Filenames carry a content-hash suffix so distinct keys
/// that sanitize identically never collide on disk.
/// </summary>
public sealed class FileSideEffectLedger : ISideEffectLedger
{
    private static readonly JsonSerializerOptions Options = new() { Converters = { new JsonStringEnumConverter() } };
    private readonly string _root;
    private readonly ConcurrentDictionary<string, SideEffectEntry> _entries = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public FileSideEffectLedger(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _root = root;
        Directory.CreateDirectory(root);
        foreach (var file in Directory.EnumerateFiles(root, "*.json"))
        {
            try
            {
                var entry = JsonSerializer.Deserialize<SideEffectEntry>(File.ReadAllText(file), Options);
                if (entry is not null && !string.IsNullOrWhiteSpace(entry.IdempotencyKey))
                {
                    _entries[entry.IdempotencyKey] = entry;
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or NotSupportedException)
            {
                // Corrupt or locked journal file: skip it; the host still boots and the key is treated as fresh.
            }
        }
    }

    public IReadOnlyCollection<SideEffectEntry> Entries => _entries.Values.ToList();

    public SideEffectEntry? Find(string key) => _entries.GetValueOrDefault(key);

    public bool TryBegin(string key, string tool, string payloadHash)
    {
        lock (_gate)
        {
            if (_entries.ContainsKey(key))
            {
                return false;
            }

            var entry = new SideEffectEntry(key, tool, payloadHash, EffectStatus.Started, null);
            Write(key, entry);
            _entries[key] = entry;
            return true;
        }
    }

    public void Complete(string key, string result) => Update(key, e => e with { Status = EffectStatus.Succeeded, Result = result });

    public void MarkUncertain(string key) => Update(key, e => e with { Status = EffectStatus.UncertainOutcome });

    public void MarkRetryableFailure(string key) => Update(key, e => e with { Status = EffectStatus.FailedRetryable });

    public bool TryRetry(string key)
    {
        lock (_gate)
        {
            var entry = Require(key);
            if (entry.Status != EffectStatus.FailedRetryable)
            {
                return false;
            }

            var retried = entry with { Status = EffectStatus.Started };
            Write(key, retried);
            _entries[key] = retried;
            return true;
        }
    }

    public IReadOnlyList<SideEffectEntry> NeedingReconciliation() =>
        [.. _entries.Values.Where(e => e.Status is EffectStatus.Started or EffectStatus.UncertainOutcome)];

    private SideEffectEntry Require(string key) =>
        _entries.TryGetValue(key, out var entry) ? entry : throw new InvalidOperationException($"Unknown side-effect journal entry '{key}'.");

    private void Update(string key, Func<SideEffectEntry, SideEffectEntry> update)
    {
        lock (_gate)
        {
            var updated = update(Require(key));
            Write(key, updated);
            _entries[key] = updated;
        }
    }

    private void Write(string key, SideEffectEntry entry)
    {
        var path = Path.Combine(_root, FileName(key));
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(entry, Options));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Distinct keys that sanitize identically stay distinct on disk via a content-hash suffix.</summary>
    internal static string FileName(string key) => $"{Sanitize(key)}-{Suffix(key)}.json";

    internal static string Sanitize(string value)
    {
        var chars = value.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray();
        return new string(chars);
    }

    private static string Suffix(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..8];
}