using AgentPlatform.Orchestration.Durable;
using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Domain;

namespace AgentPlatform.WorkManagement.Application;

/// <summary>Application service for project configurations (mirrors WorkItemService's create/read/update shape).</summary>
public sealed class ProjectService
{
    private readonly IProjectRepository _repo;
    private readonly IWorkItemRepository _workItems;
    private readonly IApprovalStore _approvals;
    private readonly IClock _clock;

    public ProjectService(IProjectRepository repo, IWorkItemRepository workItems, IApprovalStore approvals, IClock clock)
    {
        _repo = repo;
        _workItems = workItems;
        _approvals = approvals;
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

    /// <summary>
    /// Deletes a project and cascades its work items and pending approval gates. A run in flight
    /// (Running or AwaitingActionApproval) blocks the delete so a live orchestrator never writes to a deleted item.
    /// </summary>
    public async Task<Result<int>> DeleteAsync(Ulid id, CancellationToken cancellationToken)
    {
        var project = await _repo.FindAsync(id, cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            return Result.Failure<int>("NotFound", "Project not found.");
        }

        var items = await _workItems.ListByProjectAsync(id, cancellationToken).ConfigureAwait(false);
        foreach (var item in items)
        {
            if (item.State is WorkItemState.Running or WorkItemState.AwaitingActionApproval)
            {
                return Result.Failure<int>("OrchestrationInProgress",
                    $"Project '{project.Name}' still has work item {item.Id} in state {item.State}; cancel or finish it before deleting.");
            }
        }

        foreach (var item in items)
        {
            _approvals.Remove(item.Id.ToString());
            await _workItems.DeleteAsync(item.Id, cancellationToken).ConfigureAwait(false);
        }

        await _repo.DeleteAsync(id, cancellationToken).ConfigureAwait(false);
        return Result.Success(items.Count);
    }
}