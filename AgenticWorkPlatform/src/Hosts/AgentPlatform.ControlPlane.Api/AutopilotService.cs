using System.Text.Json;
using AgentPlatform.Orchestration.Durable;

/// <summary>
/// Runtime autopilot grant: seeded from configuration, persisted in the platform data directory so a restart keeps
/// the operator's decision, and mutable through the API while the host runs.
/// </summary>
public sealed class AutopilotService : IAutopilotPolicy
{
    private readonly object _gate = new();
    private readonly string _path;
    private bool _enabled;

    public AutopilotService(string dataDirectory, bool seedEnabled)
    {
        _path = Path.Combine(dataDirectory, "autopilot.json");
        _enabled = ReadPersisted() ?? seedEnabled;
    }

    public bool Enabled
    {
        get
        {
            lock (_gate)
            {
                return _enabled;
            }
        }
    }

    public bool Set(bool enabled)
    {
        lock (_gate)
        {
            if (_enabled == enabled)
            {
                return false;
            }

            _enabled = enabled;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, JsonSerializer.Serialize(new { enabled }));
        return true;
    }

    private bool? ReadPersisted()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return null;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(_path));
            return document.RootElement.TryGetProperty("enabled", out var value) && value.ValueKind == JsonValueKind.True ? true :
                value.ValueKind == JsonValueKind.False ? false : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}