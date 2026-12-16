using AgentPlatform.SharedKernel;
using AgentPlatform.Orchestration.Durable;
using AgentPlatform.WorkManagement.Domain;
using AgentPlatform.WorkManagement.Application;

/// <summary>
/// The autopilot goal driver: while autopilot is enabled it turns every open project goal into governed work —
/// one package per success criterion, a test package and an approval-gated review package — orchestrates it
/// through the shared project-run pipeline and records the outcome back on the goal. Approval gates inside the
/// run auto-resolve under the autopilot identity, so a goal closes without a human in the loop; with autopilot
/// off the driver stays idle and humans drive runs themselves.
/// </summary>
public sealed class GoalDriver : BackgroundService
{
    private static readonly Actor PlatformActor = new("platform-goal-driver", ActorKind.System);
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);


    private static readonly Action<ILogger, string, string, string, Exception?> LogGoalRunFinished = LoggerMessage.Define<string, string, string>(
        LogLevel.Information, new EventId(1, "GoalRunFinished"), "Goal {GoalId} ('{Title}') run finished with status {Status}.");

    private static readonly Action<ILogger, string, string, Exception?> LogGoalRunFailed = LoggerMessage.Define<string, string>(
        LogLevel.Warning, new EventId(2, "GoalRunFailed"), "Goal driver failed for goal {GoalId} ('{Title}').");
    private readonly GoalStore _goals;
    private readonly IAutopilotPolicy _autopilot;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<GoalDriver> _log;

    public GoalDriver(GoalStore goals, IAutopilotPolicy autopilot, IServiceScopeFactory scopes, ILogger<GoalDriver> log)
    {
        _goals = goals;
        _autopilot = autopilot;
        _scopes = scopes;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Tick);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            if (!_autopilot.Enabled)
            {
                continue;
            }
            foreach (var goal in _goals.Open())
            {
                try
                {
                    var done = await RunGoalAsync(goal.Id, stoppingToken).ConfigureAwait(false);
                    LogGoalRunFinished(_log, goal.Id, goal.Title, done.Status.ToString(), null);
                }
                catch (Exception ex)
                {
                    LogGoalRunFailed(_log, goal.Id, goal.Title, ex);
                }
            }
        }
    }

    /// <summary>
    /// Runs one goal end to end. Called by the tick loop for open goals and by the manual run endpoint; the
    /// caller's tenant/role rules already applied for the endpoint, the driver itself is platform-actor work.
    /// </summary>
    public async Task<ProjectGoal> RunGoalAsync(string goalId, CancellationToken cancellationToken)
    {
        var goal = _goals.Get(goalId) ?? throw new InvalidOperationException($"Goal {goalId} not found.");
        if (!Ulid.TryParse(goal.ProjectId, out var projectUid))
        {
            throw new InvalidOperationException($"Goal {goalId} references unknown project {goal.ProjectId}.");
        }

        using var scope = _scopes.CreateScope();
        var services = scope.ServiceProvider;
        var projects = services.GetRequiredService<ProjectService>();
        var project = await projects.GetAsync(projectUid, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Project {goal.ProjectId} not found.");

        var runRequest = BuildRunRequest(goal, project);
        var (item, summary) = await ProjectOrchestrationEndpoints.ExecuteRunAsync(
            project, runRequest, services, PlatformActor, cancellationToken,
            workItemTitle: $"Goal: {goal.Title}",
            workItemObjective: string.IsNullOrWhiteSpace(goal.Description) ? goal.Title : goal.Description,
            acceptanceCriteria: goal.SuccessCriteria).ConfigureAwait(false);

        List<string> deliverables = [];
        if (summary.Manifest is not null)
        {
            deliverables.AddRange(summary.Manifest.Items.Select(d => d.Name));
        }
        var progress = $"work item {item.Id}: outcome {summary.Outcome.ToString().ToLowerInvariant()}; " +
                       $"deliverables: {(deliverables.Count == 0 ? "none" : string.Join(", ", deliverables))}" +
                       (string.IsNullOrWhiteSpace(summary.Detail) ? "" : $"; {summary.Detail}");
        var updated = _goals.Update(goalId, g => g with
        {
            Status = summary.Outcome == RunOutcome.Completed ? GoalStatus.Done : GoalStatus.InProgress,
            WorkItemIds = [.. g.WorkItemIds, item.Id.ToString()],
            Progress = progress,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        return updated ?? goal;
    }

    /// <summary>
    /// One package per success criterion, then a test package, then an approval-gated review package that
    /// depends on all of them — the review is the gate autopilot auto-resolves.
    /// </summary>
    private static OrchestrationRunRequest BuildRunRequest(ProjectGoal goal, Project project)
    {
        var packages = new List<OrchestrationPackageRequest>();
        var n = 0;
        foreach (var criterion in goal.SuccessCriteria)
        {
            n++;
            packages.Add(new OrchestrationPackageRequest($"criterion-{n}", $"Implement and demonstrate: {criterion}", "developer", null, false, false));
        }
        packages.Add(new OrchestrationPackageRequest("test", "Write and run automated tests covering every success criterion of the goal.", "developer", null, false, false));
        packages.Add(new OrchestrationPackageRequest(
            "review", "Review the deliverables against the goal's success criteria and sign off.", "reviewer",
            [.. packages.Select(p => p.Id)], false, true));
        return new OrchestrationRunRequest(
            packages, 1, project.MaxTokens, project.MaxCost, project.MaxToolCalls, [.. packages.Select(p => $"{p.Id}.json")]);
    }
}