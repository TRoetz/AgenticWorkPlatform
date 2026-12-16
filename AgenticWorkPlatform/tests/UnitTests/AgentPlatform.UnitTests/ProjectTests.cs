using AgentPlatform.Orchestration.Durable;
using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Application;
using AgentPlatform.WorkManagement.Domain;
using FluentAssertions;

namespace AgentPlatform.UnitTests;

public class ProjectTests
{
    private static readonly IClock Clock = new SystemClock();

    private static ProjectDraft Draft(
        string tenantId = "t1",
        string name = "Portal rebuild",
        IReadOnlyList<ProjectAgentConfig>? agents = null,
        ProjectPlanTemplate? plan = null,
        IReadOnlyList<string>? criteria = null) => new(
        tenantId,
        name,
        "Rebuild the customer portal.",
        agents ?? [new ProjectAgentConfig("planner", "1.0", "You are the planner.")],
        plan ?? new ProjectPlanTemplate([new ProjectPackage("p1", "Draft the migration plan.", "planner")]),
        AcceptanceCriteria: criteria ?? ["Migration plan delivered."]);

    [Fact]
    public void Create_rejects_blank_name_and_tenant()
    {
        Project.Create(Draft(tenantId: ""), Clock).Error!.Code.Should().Be("InvalidInput");
        Project.Create(Draft(name: "   "), Clock).Error!.Code.Should().Be("InvalidInput");
        Project.Create(Draft(), Clock).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public void Update_replaces_configuration_and_bumps_version()
    {
        var project = Project.Create(Draft(), Clock).Value!;
        project.RowVersion.Should().Be(0);

        var updated = Draft(name: "Portal rebuild v2", criteria: ["Plan and code delivered."]);
        project.Update(updated).IsSuccess.Should().BeTrue();

        project.Name.Should().Be("Portal rebuild v2");
        project.AcceptanceCriteria.Should().Equal("Plan and code delivered.");
        project.RowVersion.Should().Be(1);
        project.Id.Should().NotBe(Ulid.Empty);
    }

    [Fact]
    public async Task InMemory_repository_roundtrips_and_detects_version_conflicts()
    {
        var repo = new InMemoryProjectRepository();
        var service = new ProjectService(repo, new InMemoryWorkItemRepository(), new InMemoryApprovalStore(), Clock);

        var created = await service.CreateAsync(Draft(), CancellationToken.None);
        var id = created.Value!.Id;

        var loaded = await service.GetAsync(id, CancellationToken.None);
        loaded!.Name.Should().Be("Portal rebuild");
        loaded.Agents.Should().ContainSingle().Which.ProfileName.Should().Be("planner");
        loaded.Plan.Packages.Should().ContainSingle().Which.Id.Should().Be("p1");

        var list = await service.ListAsync("t1", CancellationToken.None);
        list.Should().ContainSingle();
        (await service.ListAsync("other", CancellationToken.None)).Should().BeEmpty();

        var updated = await service.UpdateAsync(id, Draft(name: "Renamed"), 0, CancellationToken.None);
        updated.IsSuccess.Should().BeTrue();
        updated.Value!.Name.Should().Be("Renamed");
        updated.Value.RowVersion.Should().Be(1);

        // Stale version (0) is now rejected.
        var stale = await service.UpdateAsync(id, Draft(name: "Stale"), 0, CancellationToken.None);
        stale.Error!.Code.Should().Be("ConcurrencyConflict");

        // Current version succeeds.
        var fresh = await service.UpdateAsync(id, Draft(name: "Fresh"), 1, CancellationToken.None);
        fresh.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task Update_missing_project_is_not_found()
    {
        var service = new ProjectService(new InMemoryProjectRepository(), new InMemoryWorkItemRepository(), new InMemoryApprovalStore(), Clock);
        var result = await service.UpdateAsync(Ulid.New(DateTimeOffset.UtcNow), Draft(), 0, CancellationToken.None);
        result.Error!.Code.Should().Be("NotFound");
    }

    [Fact]
    public void Rehydrate_preserves_configuration_and_version()
    {
        var draft = Draft();
        var id = Ulid.New(DateTimeOffset.UtcNow);
        var createdAt = DateTimeOffset.UtcNow.AddHours(-2);

        var project = Project.Rehydrate(id, draft, createdAt, 7);

        project.Id.Should().Be(id);
        project.CreatedAt.Should().Be(createdAt);
        project.RowVersion.Should().Be(7);
        project.ToDraft().Name.Should().Be(draft.Name);
        project.ToDraft().Plan.Packages.Should().Equal(draft.Plan.Packages);
    }
}