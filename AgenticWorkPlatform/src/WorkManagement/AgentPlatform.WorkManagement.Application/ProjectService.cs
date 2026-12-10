using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Domain;

namespace AgentPlatform.WorkManagement.Application;

/// <summary>Application service for project configurations (mirrors WorkItemService's create/read/update shape).</summary>
public sealed class ProjectService
{
    private readonly IProjectRepository _repo;
    private readonly IClock _clock;

    public ProjectService(IProjectRepository repo, IClock clock)
    {
        _repo = repo;
        _clock = clock;
    }

    public async Task<Result<Project>> CreateAsync(ProjectDraft draft, CancellationToken cancellationToken)
    {
        var created = Project.Create(draft, _clock);
        if (!created.IsSuccess)
        {
            return created;
        }

        await _repo.AddAsync(created.Value!, cancellationToken).ConfigureAwait(false);
        return created;
    }

    public Task<IReadOnlyList<Project>> ListAsync(string? tenantId, CancellationToken cancellationToken) =>
        _repo.ListAsync(tenantId, cancellationToken);

    public Task<Project?> GetAsync(Ulid id, CancellationToken cancellationToken) => _repo.FindAsync(id, cancellationToken);

    public async Task<Result<Project>> UpdateAsync(Ulid id, ProjectDraft updated, long expectedRowVersion, CancellationToken cancellationToken)
    {
        var project = await _repo.FindAsync(id, cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            return Result.Failure<Project>("NotFound", "Project not found.");
        }

        var applied = project.Update(updated);
        if (!applied.IsSuccess)
        {
            return Result.Failure<Project>(applied.Error!);
        }

        var saved = await _repo.SaveAsync(project, expectedRowVersion, cancellationToken).ConfigureAwait(false);
        return saved.IsSuccess ? Result.Success(project) : Result.Failure<Project>(saved.Error!);
    }
}