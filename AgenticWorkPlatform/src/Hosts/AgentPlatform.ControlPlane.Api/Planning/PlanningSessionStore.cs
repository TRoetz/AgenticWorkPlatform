using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentPlatform.SharedKernel;

namespace AgentPlatform.ControlPlane.Api.Planning;

/// <summary>
/// File-backed planning sessions at &lt;Platform:DataDirectory&gt;/planning/&lt;session-id&gt;/ — one
/// session.json plus attachments/ and artifacts/ directories per session (PLANNING-CONTRACT.md §5/§6).
/// Same locking and atomic-write discipline as AgentCatalogStore: one gate per session, temp-file +
/// move writes, corrupt files never take the host down.
/// </summary>
public sealed class PlanningSessionStore
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly string _root;
    private readonly ConcurrentDictionary<string, object> _gates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PlanningSession> _cache = new(StringComparer.Ordinal);

    public PlanningSessionStore(string root)
    {
        Directory.CreateDirectory(root);
        _root = root;
    }

    public PlanningSession? Get(string id)
    {
        if (!Ulid.TryParse(id, out _))
        {
            return null;
        }

        if (_cache.TryGetValue(id, out var cached))
        {
            return cached;
        }

        var gate = _gates.GetOrAdd(id, _ => new object());
        lock (gate)
        {
            if (_cache.TryGetValue(id, out cached))
            {
                return cached;
            }

            var path = SessionFilePath(id);
            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                var loaded = JsonSerializer.Deserialize<PlanningSession>(File.ReadAllText(path), Json);
                if (loaded is not null && string.Equals(loaded.Id, id, StringComparison.Ordinal))
                {
                    _cache[id] = loaded;
                    return loaded;
                }
            }
            catch (JsonException)
            {
                // A corrupt session file reads as missing rather than failing the host.
            }

            return null;
        }
    }

    /// <summary>Every readable session, oldest first; unreadable directories are skipped.</summary>
    public IReadOnlyList<PlanningSession> List()
    {
        var sessions = new List<PlanningSession>();
        foreach (var directory in Directory.EnumerateDirectories(_root))
        {
            var id = Path.GetFileName(directory);
            if (Get(id) is { } session)
            {
                sessions.Add(session);
            }
        }

        return sessions
            .OrderBy(s => s.CreatedAt)
            .ThenBy(s => s.Id, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Persists the session atomically and refreshes the cache.</summary>
    public PlanningSession Save(PlanningSession session)
    {
        var gate = _gates.GetOrAdd(session.Id, _ => new object());
        lock (gate)
        {
            var directory = EnsureSessionDirectories(session.Id);
            var temporary = Path.Combine(directory, "session.json.tmp");
            File.WriteAllText(temporary, JsonSerializer.Serialize(session, Json));
            File.Move(temporary, Path.Combine(directory, "session.json"), overwrite: true);
            _cache[session.Id] = session;
            return session;
        }
    }

    /// <summary>Creates (when needed) and returns the session directory; session ids are ULIDs, so the path is safe.</summary>
    public string EnsureSessionDirectories(string sessionId)
    {
        if (!Ulid.TryParse(sessionId, out _))
        {
            throw new ArgumentException("A planning session id must be a ULID.", nameof(sessionId));
        }

        var directory = Path.Combine(_root, sessionId);
        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(Path.Combine(directory, "attachments"));
        Directory.CreateDirectory(Path.Combine(directory, "artifacts"));
        return directory;
    }

    public void WriteAttachment(string sessionId, string name, byte[] content) =>
        WriteFile(Subdirectory(sessionId, "attachments", name), content);

    public void WriteArtifact(string sessionId, string name, string content) =>
        WriteFile(Subdirectory(sessionId, "artifacts", name), System.Text.Encoding.UTF8.GetBytes(content));

    public bool TryGetAttachment(string sessionId, string name, out byte[] content) =>
        TryRead(Subdirectory(sessionId, "attachments", name), out content);

    public bool TryGetArtifact(string sessionId, string name, out byte[] content) =>
        TryRead(Subdirectory(sessionId, "artifacts", name), out content);

    private static void WriteFile(string path, byte[] content)
    {
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, content);
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>
    /// Resolves a file inside a session subdirectory, rejecting names that escape it; session and
    /// file names are re-checked here so a caller bug cannot read or write outside the session.
    /// </summary>
    private string Subdirectory(string sessionId, string subdirectory, string name)
    {
        if (!Ulid.TryParse(sessionId, out _))
        {
            throw new ArgumentException("A planning session id must be a ULID.", nameof(sessionId));
        }

        var directory = Path.Combine(_root, sessionId, subdirectory);
        var directoryFull = Path.GetFullPath(directory);
        var fileName = Path.GetFileName(name.Replace('\\', '/'));
        if (fileName.Length == 0 || fileName is "." or "..")
        {
            throw new ArgumentException("A planning file name is required.", nameof(name));
        }

        var fullPath = Path.GetFullPath(Path.Combine(directoryFull, fileName));
        if (!fullPath.StartsWith(directoryFull + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new ArgumentException($"File name '{name}' escapes the {subdirectory} folder.", nameof(name));
        }

        return fullPath;
    }

    private static bool TryRead(string path, out byte[] content)
    {
        if (!File.Exists(path))
        {
            content = [];
            return false;
        }

        content = File.ReadAllBytes(path);
        return true;
    }

    private string SessionFilePath(string sessionId) => Path.Combine(_root, sessionId, "session.json");
}
