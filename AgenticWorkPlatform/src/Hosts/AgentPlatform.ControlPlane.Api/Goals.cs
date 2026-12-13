using System.Text.Json;
using AgentPlatform.SharedKernel;

/// <summary>Where a project goal sits in its autopilot-driven lifecycle.</summary>
public enum GoalStatus
{
    /// <summary>Saved; the driver has not run it yet (or criteria were edited, reopening it).</summary>
    Active,

    /// <summary>A run happened but did not complete; a human inspects before another run.</summary>
    InProgress,

    /// <summary>All packages completed; the goal is delivered.</summary>
    Done,
}

public sealed record ProjectGoal(
    string Id,
    string ProjectId,
    string Title,
    string Description,
    IReadOnlyList<string> SuccessCriteria,
    GoalStatus Status,
    IReadOnlyList<string> WorkItemIds,
    string? Progress,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record CreateGoalRequest(string Title, string? Description, IReadOnlyList<string>? SuccessCriteria);

public sealed record UpdateGoalRequest(string? Title, string? Description, IReadOnlyList<string>? SuccessCriteria, GoalStatus? Status);

/// <summary>
/// Project goals persisted as JSON beside the other platform stores, so a restart keeps what operators set.
/// Editing a goal's criteria reopens it (Active) for the driver to pick up again.
/// </summary>
public sealed class GoalStore
{
    private readonly object _gate = new();
    private readonly string _path;
    private readonly List<ProjectGoal> _goals = [];

    public GoalStore(string dataDirectory)
    {
        _path = Path.Combine(dataDirectory, "goals.json");
        ReadLocked();
    }

    public IReadOnlyList<ProjectGoal> All()
    {
        lock (_gate)
        {
            return [.. _goals];
        }
    }

    /// <summary>Goals waiting for the driver: saved or reopened, never yet delivered.</summary>
    public IReadOnlyList<ProjectGoal> Open()
    {
        lock (_gate)
        {
            return [.. _goals.Where(g => g.Status == GoalStatus.Active)];
        }
    }

    public ProjectGoal? Get(string id)
    {
        lock (_gate)
        {
            return _goals.Find(g => g.Id == id);
        }
    }

    public ProjectGoal Add(string projectId, string title, string? description, IReadOnlyList<string>? criteria)
    {
        var now = DateTimeOffset.UtcNow;
        var goal = new ProjectGoal(
            Ulid.New(DateTimeOffset.UtcNow).ToString(), projectId, title.Trim(), description?.Trim() ?? "",
            [.. (criteria ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim())],
            GoalStatus.Active, [], null, now, now);
        lock (_gate)
        {
            _goals.Add(goal);
            PersistLocked();
        }
        return goal;
    }

    public ProjectGoal? Update(string id, Func<ProjectGoal, ProjectGoal> transform)
    {
        lock (_gate)
        {
            var index = _goals.FindIndex(g => g.Id == id);
            if (index < 0)
            {
                return null;
            }
            _goals[index] = transform(_goals[index]);
            PersistLocked();
            return _goals[index];
        }
    }

    public bool Remove(string id)
    {
        lock (_gate)
        {
            var removed = _goals.RemoveAll(g => g.Id == id) > 0;
            if (removed)
            {
                PersistLocked();
            }
            return removed;
        }
    }

    private void ReadLocked()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return;
            }
            var loaded = JsonSerializer.Deserialize<List<ProjectGoal>>(File.ReadAllText(_path), PlatformStoreJson.Options);
            if (loaded is not null)
            {
                _goals.AddRange(loaded);
            }
        }
        catch (Exception)
        {
            // A corrupt store starts empty; the next persist rewrites it.
        }
    }

    private void PersistLocked() => File.WriteAllText(_path, JsonSerializer.Serialize(_goals, PlatformStoreJson.Options));
}