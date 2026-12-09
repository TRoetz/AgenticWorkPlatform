using AgentPlatform.SharedKernel;
using AgentPlatform.WorkManagement.Domain;
using FluentAssertions;

namespace AgentPlatform.UnitTests;

public class WorkItemStateMachineTests
{
    public static TheoryData<WorkItemState, WorkItemTrigger> AllPairs()
    {
        var data = new TheoryData<WorkItemState, WorkItemTrigger>();
        foreach (var s in Enum.GetValues<WorkItemState>())
        {
            foreach (var t in Enum.GetValues<WorkItemTrigger>())
            {
                data.Add(s, t);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AllPairs))]
    public void Only_specified_transitions_are_allowed(WorkItemState from, WorkItemTrigger trigger)
    {
        var allowed = WorkItemStateMachine.Transitions.Any(x => x.From == from && x.Trigger == trigger);
        WorkItemStateMachine.TryGetNext(from, trigger, out _).Should().Be(allowed);
    }

    [Fact]
    public void Terminal_states_have_no_outgoing_transitions()
    {
        foreach (var s in Enum.GetValues<WorkItemState>().Where(WorkItemStateMachine.IsTerminal))
        {
            WorkItemStateMachine.Transitions.Should().NotContain(x => x.From == s);
        }
    }

    [Fact]
    public void Spec_transitions_are_complete_and_happy_path_completes()
    {
        WorkItemStateMachine.Transitions.Should().HaveCount(28);
        var s = WorkItemState.Draft;
        foreach (var t in new[] { WorkItemTrigger.Submit, WorkItemTrigger.AcceptIntake, WorkItemTrigger.PlanPasses,
            WorkItemTrigger.StartOrchestration, WorkItemTrigger.OutputProduced,
            WorkItemTrigger.ValidationPassedNeedsAcceptance, WorkItemTrigger.Accept })
        {
            WorkItemStateMachine.TryGetNext(s, t, out s).Should().BeTrue();
        }

        s.Should().Be(WorkItemState.Completed);
    }

    [Fact]
    public void Redaction_removes_tokens_and_secrets()
    {
        var text = Telemetry.Redact("Authorization: Bearer abc.def password=hunter2 ok");
        text.Should().NotContain("abc.def").And.NotContain("hunter2").And.Contain("ok");
    }

    [Fact]
    public void Ulid_is_sortable_and_roundtrips()
    {
        var a = Ulid.New(DateTimeOffset.UnixEpoch.AddSeconds(1));
        var b = Ulid.New(DateTimeOffset.UnixEpoch.AddSeconds(2));
        a.CompareTo(b).Should().BeNegative();
        Ulid.Parse(a.ToString()).Should().Be(a);
        a.ToString().Should().HaveLength(26);
    }
}
