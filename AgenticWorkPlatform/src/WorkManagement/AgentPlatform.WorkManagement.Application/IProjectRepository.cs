using System.Collections.Concurrent;
using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Domain;

namespace AgentPlatform.WorkManagement.Application;

/// <summary>Persistence port for project configurations. SaveAsync reports version conflicts as a failed result.</summary>
public interface IProjectRepository
{
    Task<Project?> FindAsync(Ulid id, CancellationToken cancellationToken);

    Task AddAsync(Project project, CancellationToken cancellationToken);

    Task<IReadOnlyList<Project>> ListAsync(string? tenantId, CancellationToken cancellationToken);

    /// <summary>Persists a previously updated project; fails with ConcurrencyConflict when the stored version differs.</summary>
    Task<Result<bool>> SaveAsync(Project project, long expectedRowVersion, CancellationToken cancellationToken);

    /// <summary>Removes the project row; returns false when nothing was stored under the id.</summary>
    Task<bool> DeleteAsync(Ulid id, CancellationToken cancellationToken);
}

public sealed class InMemoryProjectRepository : IProjectRepository
{
    private readonly ConcurrentDictionary<Ulid, Project> _projects = new();
    private readonly Lock _gate = new();

    /// <summary>Returns a detached copy so callers cannot mutate stored state without going through SaveAsync.</summary>
    public Task<Project?> FindAsync(Ulid id, CancellationToken cancellationToken) =>
        Task.FromResult(_projects.GetValueOrDefault(id) is { } stored ? Detach(stored) : null);

    public Task AddAsync(Project project, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        _projects[project.Id] = project;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Project>> ListAsync(string? tenantId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Project>>([.. _projects.Values.Where(p => tenantId is null || p.TenantId == tenantId).OrderBy(p => p.Id).Select(Detach)]);

    public Task<Result<bool>> SaveAsync(Project project, long expectedRowVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        lock (_gate)
        {
            if (!_projects.TryGetValue(project.Id, out var stored) || stored.RowVersion != expectedRowVersion)
            {
                return Task.FromResult(Result.Failure<bool>("ConcurrencyConflict", "Project changed since it was read."));
            }

            _projects[project.Id] = project;
            return Task.FromResult(Result.Success(true));
        }
    }

    public Task<bool> DeleteAsync(Ulid id, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            return Task.FromResult(_projects.TryRemove(id, out _));
        }
    }

    private static Project Detach(Project p) => Project.Rehydrate(p.Id, p.ToDraft(), p.CreatedAt, p.RowVersion);
}