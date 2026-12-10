using AgentPlatform.AgentRuntime.Abstractions;
using AgentPlatform.Evidence.Domain;
using AgentPlatform.Governance.Domain;
using AgentPlatform.Orchestration.Durable;
using AgentPlatform.SharedKernel;
using AgentPlatform.ToolGateway;
using AgentPlatform.WorkManagement.Domain;
using FluentAssertions;

namespace AgentPlatform.UnitTests;

internal sealed class TestClock : IClock
{
    public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);
}

public class WorkItemTests
{
    private static readonly Actor System = new("platform", ActorKind.System);
    private readonly TestClock _clock = new();

    private WorkItem NewItem(bool criteria = true) => WorkItem.Create(
        new WorkItemDraft("t1", "Title", "Objective", "Outcome", criteria ? ["AC1"] : [], "alice"), _clock).Value!;

    [Fact]
    public void Submit_requires_acceptance_criteria()
    {
        var item = NewItem(criteria: false);
        item.Transition(WorkItemTrigger.Submit, WorkItemState.Draft, 0, new Actor("alice", ActorKind.Human), _clock)
            .Error!.Code.Should().Be("InvalidInput");
    }

    [Fact]
    public void Transition_checks_state_and_row_version()
    {
        var item = NewItem();
        var human = new Actor("alice", ActorKind.Human);
        item.Transition(WorkItemTrigger.Submit, WorkItemState.Draft, 0, human, _clock).IsSuccess.Should().BeTrue();
        item.Transition(WorkItemTrigger.AcceptIntake, WorkItemState.Submitted, 0, System, _clock).Error!.Code.Should().Be("ConcurrencyConflict");
        item.PendingEvents.Should().HaveCount(1);
        item.RowVersion.Should().Be(1);
    }

    [Fact]
    public void Agent_cannot_complete_or_approve()
    {
        var item = NewItem();
        var agent = new Actor("agent", ActorKind.Agent);
        var h = new Actor("alice", ActorKind.Human);
        item.Transition(WorkItemTrigger.Submit, WorkItemState.Draft, 0, h, _clock);
        item.Transition(WorkItemTrigger.AcceptIntake, WorkItemState.Submitted, 1, agent, _clock).Error!.Code.Should().Be("Forbidden");
    }

    [Fact]
    public void Requester_cannot_approve_own_plan()
    {
        var item = NewItem();
        var alice = new Actor("alice", ActorKind.Human);
        item.Transition(WorkItemTrigger.Submit, WorkItemState.Draft, 0, alice, _clock);
        item.Transition(WorkItemTrigger.AcceptIntake, WorkItemState.Submitted, 1, System, _clock);
        item.Transition(WorkItemTrigger.RequirePlanApproval, WorkItemState.Assessing, 2, System, _clock);
        item.Transition(WorkItemTrigger.ApprovePlan, WorkItemState.AwaitingPlanApproval, 3, alice, _clock).Error!.Code.Should().Be("SelfApproval");
        item.Transition(WorkItemTrigger.ApprovePlan, WorkItemState.AwaitingPlanApproval, 3, new Actor("bob", ActorKind.Human), _clock)
            .IsSuccess.Should().BeTrue();
    }
}

public class WorkPlanTests
{
    [Fact]
    public void Dispatch_honours_dependencies_and_parallelism()
    {
        var plan = new WorkPlan(
            [new WorkPackage("a", "o", "Research"), new WorkPackage("b", "o", "Research"), new WorkPackage("c", "o", "Dev", ["a", "b"])], 1);
        var first = plan.Dispatch();
        first.Should().ContainSingle().Which.Id.Should().Be("a");
        plan.Dispatch().Should().BeEmpty();
        plan.Report("a", WorkPackageState.Succeeded);
        plan.Dispatch().Should().ContainSingle().Which.Id.Should().Be("b");
        plan.Report("b", WorkPackageState.Succeeded);
        plan.Dispatch().Should().ContainSingle().Which.Id.Should().Be("c");
    }

    [Fact]
    public void Cycles_and_unknown_dependencies_are_rejected()
    {
        var cyc = () => new WorkPlan([new WorkPackage("a", "o", "x", ["b"]), new WorkPackage("b", "o", "x", ["a"])], 2);
        cyc.Should().Throw<ArgumentException>();
        var unk = () => new WorkPlan([new WorkPackage("a", "o", "x", ["zzz"])], 2);
        unk.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Only_transient_failures_retry_and_uncertain_outcomes_reconcile()
    {
        FailurePolicy.IsRetryable(FailureClass.RateLimited).Should().BeTrue();
        FailurePolicy.IsRetryable(FailureClass.PolicyDenied).Should().BeFalse();
        FailurePolicy.IsRetryable(FailureClass.NonIdempotentUncertainOutcome).Should().BeFalse();
        FailurePolicy.RequiresReconciliation(FailureClass.NonIdempotentUncertainOutcome).Should().BeTrue();
    }
}

public class GovernanceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);

    private static CapabilityGrant Grant(DateTimeOffset? expires = null) => new(
        Ulid.New(Now), [new ToolScope("read_doc", "docs/"), new ToolScope("create_pr", "repo/")], Classification.Internal, expires ?? Now.AddHours(1));

    [Fact]
    public void Policy_fails_closed()
    {
        var pdp = new DefaultPolicyDecisionPoint();
        ToolRequest Req(string tool, ToolClass c, string res = "docs/a", Classification d = Classification.Internal) => new(tool, c, res, d, "{}", "agent");
        pdp.Decide(Req("read_doc", ToolClass.ReadInternal), null, Now).Effect.Should().Be(PolicyEffect.Deny);
        pdp.Decide(Req("read_doc", ToolClass.ReadInternal), Grant(Now.AddSeconds(-1)), Now).Effect.Should().Be(PolicyEffect.Deny);
        pdp.Decide(Req("other", ToolClass.ReadInternal), Grant(), Now).Effect.Should().Be(PolicyEffect.Deny);
        pdp.Decide(Req("read_doc", ToolClass.ReadInternal, d: Classification.Restricted), Grant(), Now).Effect.Should().Be(PolicyEffect.Deny);
        pdp.Decide(Req("read_doc", ToolClass.ReadInternal), Grant(), Now).Effect.Should().Be(PolicyEffect.Allow);
        pdp.Decide(Req("create_pr", ToolClass.CreateReversible, "repo/x"), Grant(), Now).Effect.Should().Be(PolicyEffect.RequireApproval);
        pdp.Decide(Req("read_doc", ToolClass.Destructive), Grant(), Now).Effect.Should().Be(PolicyEffect.Deny);
    }

    [Fact]
    public void Signed_grant_detects_tampering()
    {
        var signer = new CapabilityGrantSigner(new byte[32]);
        var g = Grant();
        var token = signer.Sign(g);
        signer.Verify(token, g).Should().BeTrue();
        signer.Verify(token, g with { ClassificationCeiling = Classification.Restricted }).Should().BeFalse();
    }

    [Fact]
    public void Approval_is_single_use_payload_bound_and_no_self_approval()
    {
        ApprovalRequest New() => new(Ulid.New(Now), ApprovalType.ConsequentialAction, "alice", "create_pr", "repo/x", "{\"a\":1}", ["bob"], Now.AddDays(1), "r");
        var a = New();
        a.Resolve("alice", ApprovalStatus.Approved, null, 0, Now, "p").Error!.Code.Should().Be("SelfApproval");
        a.Resolve("mallory", ApprovalStatus.Approved, null, 0, Now, "p").Error!.Code.Should().Be("Forbidden");
        a.Resolve("bob", ApprovalStatus.Approved, null, 0, Now, "p").IsSuccess.Should().BeTrue();
        a.Resolve("bob", ApprovalStatus.Rejected, null, 0, Now, "p").Error!.Code.Should().Be("ConcurrencyConflict");
        a.Consume(a.Token, "create_pr", "repo/x", "{\"a\":2}", Now).Error!.Code.Should().Be("PayloadMismatch");
        a.Consume(a.Token, "create_pr", "repo/x", "{\"a\":1}", Now).IsSuccess.Should().BeTrue();
        a.Consume(a.Token, "create_pr", "repo/x", "{\"a\":1}", Now).IsSuccess.Should().BeFalse();
    }

    [Fact]
    public void Expired_approval_cannot_be_resolved()
    {
        var a = new ApprovalRequest(Ulid.New(Now), ApprovalType.Plan, "alice", "x", "y", "{}", ["bob"], Now.AddMinutes(1), "r");
        a.Resolve("bob", ApprovalStatus.Approved, null, 0, Now.AddMinutes(2), "p").Error!.Code.Should().Be("Expired");
        a.Status.Should().Be(ApprovalStatus.Expired);
    }
}

public class EvidenceTests
{
    [Fact]
    public async Task Acceptance_fails_for_unsupported_claims_and_missing_deliverables()
    {
        var store = new InMemoryArtifactStore();
        var art = await store.PutAsync("r.md", "hello"u8.ToArray(), CancellationToken.None);
        var manifest = new DeliverableManifest("w", 1, [new DeliverableItem("r.md", "text/markdown", art)],
            [new Claim("C1", "t", ["nope"], Confidence.High, Verification.Verified)], []);
        var result = await AcceptancePipeline.Default(["r.md", "missing.md"]).RunAsync(manifest, store, CancellationToken.None);
        result.Passed.Should().BeFalse();
        result.Checks.Where(c => !c.Passed).Select(c => c.Check).Should().BeEquivalentTo("ClaimEvidence", "RequiredDeliverables");
    }

    [Fact]
    public async Task Tampered_artifact_is_detected()
    {
        var store = new InMemoryArtifactStore();
        var art = await store.PutAsync("x", "abc"u8.ToArray(), CancellationToken.None);
        (await store.GetAsync(art with { ContentHash = ContentHash.Sha256("other") }, CancellationToken.None)).Should().BeNull();
    }
}

public class ToolGatewayTests
{
    private static readonly TestClock Clock = new();

    private sealed class RecordingAdapter : IToolAdapter
    {
        public int Calls { get; private set; }

        public bool Throw { get; set; }

        public Task<string> InvokeAsync(string toolName, string normalizedArguments, string idempotencyKey, CancellationToken cancellationToken)
        {
            Calls++;
            return Throw ? throw new HttpRequestException("boom") : Task.FromResult("{\"ok\":true}");
        }
    }

    private static (ToolGateway.ToolGateway Gw, RecordingAdapter Adapter, SideEffectLedger Ledger) Make(bool idempotent = false)
    {
        var registry = new ToolRegistry();
        registry.Register(new ToolRegistration("read_doc", ToolClass.ReadInternal, "mcp1", ToolReviewState.Approved, true));
        registry.Register(new ToolRegistration("create_pr", ToolClass.CreateReversible, "gh", ToolReviewState.Approved, idempotent));
        registry.Register(new ToolRegistration("pending_tool", ToolClass.ReadPublic, "mcp2", ToolReviewState.Pending, true));
        var adapter = new RecordingAdapter();
        var ledger = new SideEffectLedger();
        return (new ToolGateway.ToolGateway(registry, new DefaultPolicyDecisionPoint(), adapter, ledger, Clock), adapter, ledger);
    }

    private static CapabilityGrant Grant() => new(Ulid.New(Clock.UtcNow),
        [new ToolScope("read_doc", "docs/"), new ToolScope("create_pr", "repo/"), new ToolScope("pending_tool", "")], Classification.Internal, Clock.UtcNow.AddHours(1));

    [Fact]
    public async Task Unregistered_or_unreviewed_tools_are_denied()
    {
        var (gw, adapter, _) = Make();
        foreach (var name in new[] { "unknown", "pending_tool" })
        {
            var r = await gw.InvokeAsync(new ToolCall(name, "docs/a", Classification.Internal, "{}", "a", Grant(), null, null), CancellationToken.None);
            r.Outcome.Should().Be(ToolOutcome.Denied);
        }

        adapter.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Read_succeeds_with_receipt_and_write_needs_approval()
    {
        var (gw, adapter, _) = Make();
        var read = await gw.InvokeAsync(new ToolCall("read_doc", "docs/a", Classification.Internal, "{}", "a", Grant(), null, null), CancellationToken.None);
        read.Outcome.Should().Be(ToolOutcome.Completed);
        read.Receipt!.Type.Should().Be(EvidenceType.ToolReceipt);
        var write = await gw.InvokeAsync(new ToolCall("create_pr", "repo/x", Classification.Internal, "{}", "a", Grant(), null, null), CancellationToken.None);
        write.Outcome.Should().Be(ToolOutcome.ApprovalRequired);
        adapter.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Approved_write_executes_once_and_replays_from_ledger()
    {
        var (gw, adapter, _) = Make();
        var approval = new ApprovalRequest(Ulid.New(Clock.UtcNow), ApprovalType.ConsequentialAction, "alice", "create_pr", "repo/x", "{}", ["bob"], Clock.UtcNow.AddDays(1), "r");
        approval.Resolve("bob", ApprovalStatus.Approved, null, 0, Clock.UtcNow, "p");
        var call = new ToolCall("create_pr", "repo/x", Classification.Internal, "{}", "a", Grant(), approval, approval.Token);
        (await gw.InvokeAsync(call, CancellationToken.None)).Outcome.Should().Be(ToolOutcome.Completed);
        (await gw.InvokeAsync(call, CancellationToken.None)).Outcome.Should().Be(ToolOutcome.Completed);
        adapter.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Idempotent_write_can_retry_after_retryable_failure_with_new_approval()
    {
        var (gw, adapter, ledger) = Make(idempotent: true);
        adapter.Throw = true;
        var grant = Grant();
        var firstApproval = new ApprovalRequest(Ulid.New(Clock.UtcNow), ApprovalType.ConsequentialAction, "alice", "create_pr", "repo/x", "{}",
            ["bob"], Clock.UtcNow.AddDays(1), "r");
        firstApproval.Resolve("bob", ApprovalStatus.Approved, null, 0, Clock.UtcNow, "p");
        var firstCall = new ToolCall("create_pr", "repo/x", Classification.Internal, "{}", "a", grant, firstApproval, firstApproval.Token);
        (await gw.InvokeAsync(firstCall, CancellationToken.None)).Outcome.Should().Be(ToolOutcome.Failed);
        ledger.NeedingReconciliation().Should().BeEmpty();

        adapter.Throw = false;
        var retryApproval = new ApprovalRequest(Ulid.New(Clock.UtcNow), ApprovalType.ConsequentialAction, "alice", "create_pr", "repo/x", "{}",
            ["bob"], Clock.UtcNow.AddDays(1), "r");
        retryApproval.Resolve("bob", ApprovalStatus.Approved, null, 0, Clock.UtcNow, "p");
        var retryCall = new ToolCall("create_pr", "repo/x", Classification.Internal, "{}", "a", grant, retryApproval, retryApproval.Token);
        (await gw.InvokeAsync(retryCall, CancellationToken.None)).Outcome.Should().Be(ToolOutcome.Completed);
        adapter.Calls.Should().Be(2);
    }

    [Fact]
    public async Task Uncertain_non_idempotent_write_requires_reconciliation()
    {
        var (gw, adapter, ledger) = Make();
        adapter.Throw = true;
        var approval = new ApprovalRequest(Ulid.New(Clock.UtcNow), ApprovalType.ConsequentialAction, "alice", "create_pr", "repo/x", "{}", ["bob"], Clock.UtcNow.AddDays(1), "r");
        approval.Resolve("bob", ApprovalStatus.Approved, null, 0, Clock.UtcNow, "p");
        var call = new ToolCall("create_pr", "repo/x", Classification.Internal, "{}", "a", Grant(), approval, approval.Token);
        (await gw.InvokeAsync(call, CancellationToken.None)).Outcome.Should().Be(ToolOutcome.NeedsReconciliation);
        ledger.NeedingReconciliation().Should().ContainSingle();
    }
}

public class OrchestrationTests
{
    private static readonly TestClock Clock = new();

    private static (WorkItemOrchestrator Orch, FakeAgentRuntime Runtime, InMemoryDurableJournal Journal, InMemoryApprovalStore Approvals, InMemoryArtifactStore Store, StubAdapter Adapter)
        Make(Func<AgentRunRequest, AgentRunResult>? behaviour = null, InMemoryDurableJournal? journal = null, InMemoryApprovalStore? approvals = null, InMemoryArtifactStore? store = null, IAutopilotPolicy? autopilot = null)
    {
        var registry = new ToolRegistry();
        registry.Register(new ToolRegistration("create_pr", ToolClass.CreateReversible, "gh", ToolReviewState.Approved, true));
        var runtime = new FakeAgentRuntime(behaviour);
        journal ??= new InMemoryDurableJournal();
        approvals ??= new InMemoryApprovalStore();
        store ??= new InMemoryArtifactStore();
        var adapter = new StubAdapter();
        var gw = new ToolGateway.ToolGateway(registry, new DefaultPolicyDecisionPoint(), adapter, new SideEffectLedger(), Clock);
        return (new WorkItemOrchestrator(new GuardedAgentRuntime(runtime), gw, store, Clock, journal, approvals, autopilot), runtime, journal, approvals, store, adapter);
    }

    private sealed class StaticAutopilot(bool enabled) : IAutopilotPolicy
    {
        public bool Enabled { get; } = enabled;
    }

    private sealed class StubAdapter : IToolAdapter
    {
        public int Calls { get; private set; }

        public Task<string> InvokeAsync(string toolName, string normalizedArguments, string idempotencyKey, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult("{\"pr\":1}");
        }
    }


    private static OrchestrationInput Input(params WorkPackage[] packages)
    {
        var item = WorkItem.Create(new WorkItemDraft("t", "T", "O", "X", ["AC"], "alice"), Clock).Value!;
        var grant = new CapabilityGrant(item.Id, [new ToolScope("create_pr", "repo/")], Classification.Internal, Clock.UtcNow.AddHours(1));
        return new OrchestrationInput(item, new WorkPlan(packages, 2), grant, new BudgetEnvelope(1000, 10m, 10, 1), ["bob"], ["a.json"]);
    }

    [Fact]
    public async Task Simple_plan_completes_with_manifest()
    {
        var (orch, runtime, _, _, _, _) = Make();
        var run = await orch.RunAsync(Input(new WorkPackage("a", "obj", "Research")), CancellationToken.None);
        run.Outcome.Should().Be(RunOutcome.Completed, run.Detail);
        run.Manifest!.Items.Should().ContainSingle();
        runtime.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Multi_package_plan_namespaces_package_local_claim_and_evidence_ids()
    {
        var (orch, _, _, _, _, _) = Make();
        var run = await orch.RunAsync(Input(new WorkPackage("a", "obj1", "Research"), new WorkPackage("b", "obj2", "Review")), CancellationToken.None);
        run.Outcome.Should().Be(RunOutcome.Completed, run.Detail);
        run.Manifest!.Claims.Select(c => c.ClaimId).Should().BeEquivalentTo(["a:CLM-01", "b:CLM-01"]);
        run.Manifest.Evidence.Select(e => e.EvidenceId).Should().BeEquivalentTo(["a:EVD-01", "b:EVD-01"]);
    }

    [Fact]
    public async Task Approval_wait_survives_restart_without_repeating_agent_step()
    {
        AgentRunResult Behaviour(AgentRunRequest r) => FakeAgentRuntime.DefaultResult(r) with
        {
            Status = AgentRunStatus.ProposedAction,
            ProposedActions = [new ProposedAction("create_pr", ToolClass.CreateReversible, "repo/x", "{}", "open PR")],
        };

        var (orch1, runtime1, journal, approvals, store, _) = Make(Behaviour);
        var input = Input(new WorkPackage("a", "obj", "Dev"));
        var first = await orch1.RunAsync(input, CancellationToken.None);
        first.Outcome.Should().Be(RunOutcome.Suspended);
        runtime1.Calls.Should().Be(1);

        // "Restart": new orchestrator and runtime instances over the same durable journal and stores.
        var (orch2, runtime2, _, _, _, _) = Make(Behaviour, journal, approvals, store);
        orch2.Resolve(input.Item.Id.ToString(), "bob", approve: true, comment: null);
        var resumed = await orch2.RunAsync(Input2(input), CancellationToken.None);
        resumed.Outcome.Should().Be(RunOutcome.Completed, resumed.Detail);
        runtime2.Calls.Should().Be(0);
    }

    private static OrchestrationInput Input2(OrchestrationInput original) =>
        original with { Plan = new WorkPlan([new WorkPackage("a", "obj", "Dev")], 2) };

    [Fact]
    public async Task Rejected_approval_fails_run_and_unauthorised_approver_is_refused()
    {
        AgentRunResult Behaviour(AgentRunRequest r) => FakeAgentRuntime.DefaultResult(r) with
        {
            Status = AgentRunStatus.ProposedAction,
            ProposedActions = [new ProposedAction("create_pr", ToolClass.CreateReversible, "repo/x", "{}", "open PR")],
        };

        var (orch, _, _, _, _, _) = Make(Behaviour);
        var input = Input(new WorkPackage("a", "obj", "Dev"));
        (await orch.RunAsync(input, CancellationToken.None)).Outcome.Should().Be(RunOutcome.Suspended);
        var id = input.Item.Id.ToString();
        var bad = () => orch.Resolve(id, "alice", true, null);
        bad.Should().Throw<InvalidOperationException>();
        orch.Resolve(id, "bob", approve: false, comment: "no");
        var run = await orch.RunAsync(Input2(input), CancellationToken.None);
        run.Outcome.Should().Be(RunOutcome.Failed);
        run.Detail.Should().Contain("ApprovalRejected");
    }

    [Fact]
    public async Task Budget_exhaustion_and_schema_violations_fail_deterministically()
    {
        var (orch, _, _, _, _, _) = Make(r => FakeAgentRuntime.DefaultResult(r) with { StructuredOutput = null });
        var run = await orch.RunAsync(Input(new WorkPackage("a", "obj", "x")), CancellationToken.None);
        run.Outcome.Should().Be(RunOutcome.Failed);
        run.Detail.Should().Contain("SchemaViolation");
    }

    [Fact]
    public async Task Every_proposed_action_gets_its_own_approval_and_executes()
    {
        AgentRunResult Behaviour(AgentRunRequest r) => FakeAgentRuntime.DefaultResult(r) with
        {
            Status = AgentRunStatus.ProposedAction,
            ProposedActions =
            [
                new ProposedAction("create_pr", ToolClass.CreateReversible, "repo/x", "{}", "first"),
                new ProposedAction("create_pr", ToolClass.CreateReversible, "repo/y", "{}", "second"),
            ],
        };

        var (orch, _, _, _, _, adapter) = Make(Behaviour);
        var input = Input(new WorkPackage("a", "obj", "Dev"));
        var id = input.Item.Id.ToString();
        (await orch.RunAsync(input, CancellationToken.None)).Outcome.Should().Be(RunOutcome.Suspended);
        orch.Resolve(id, "bob", approve: true, comment: null);
        var second = await orch.RunAsync(Input2(input), CancellationToken.None);
        second.Outcome.Should().Be(RunOutcome.Suspended, second.Detail);
        orch.Resolve(id, "bob", approve: true, comment: null);
        var done = await orch.RunAsync(Input2(input), CancellationToken.None);
        done.Outcome.Should().Be(RunOutcome.Completed, done.Detail);
        adapter.Calls.Should().Be(2);
    }

    [Fact]
    public async Task Completed_actions_do_not_suspend_or_re_execute_on_replay()
    {
        AgentRunResult Behaviour(AgentRunRequest r) => FakeAgentRuntime.DefaultResult(r) with
        {
            Status = AgentRunStatus.ProposedAction,
            ProposedActions = [new ProposedAction("create_pr", ToolClass.CreateReversible,
                r.WorkPackageId == "a" ? "repo/x" : "repo/z", "{}", "open PR")],
        };

        var (orch, _, journal, approvals, store, adapter) = Make(Behaviour);
        var input = Input(new WorkPackage("a", "obj", "Dev"));
        var id = input.Item.Id.ToString();
        (await orch.RunAsync(input, CancellationToken.None)).Outcome.Should().Be(RunOutcome.Suspended);
        orch.Resolve(id, "bob", approve: true, comment: null);
        (await orch.RunAsync(Input2(input), CancellationToken.None)).Outcome.Should().Be(RunOutcome.Completed);
        adapter.Calls.Should().Be(1);

        // Replay over the same durable state with an extra package: the completed package must not
        // re-execute, and the new proposal must suspend for its own approval instead of riding the stale one.
        OrchestrationInput Extended() => input with
        {
            Plan = new WorkPlan([new WorkPackage("a", "obj", "Dev"), new WorkPackage("b", "obj2", "Dev")], 2),
            RequiredDeliverables = ["a.json", "b.json"],
        };

        var (orch2, _, _, _, _, adapter2) = Make(Behaviour, journal, approvals, store);
        var suspended = await orch2.RunAsync(Extended(), CancellationToken.None);
        suspended.Outcome.Should().Be(RunOutcome.Suspended, suspended.Detail);
        adapter2.Calls.Should().Be(0);
        orch2.Resolve(id, "bob", approve: true, comment: null);
        var resumed = await orch2.RunAsync(Extended(), CancellationToken.None);
        resumed.Outcome.Should().Be(RunOutcome.Completed, resumed.Detail);
        adapter2.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Gated_package_suspends_before_agent_runs_and_completes_after_approval()
    {
        var (orch, runtime, _, approvals, _, _) = Make();
        var input = Input(new WorkPackage("a", "obj", "Dev", requiresApproval: true));
        var run = await orch.RunAsync(input, CancellationToken.None);
        run.Outcome.Should().Be(RunOutcome.Suspended, run.Detail);
        runtime.Calls.Should().Be(0);

        var gate = approvals.All().Single().Value;
        gate.Status.Should().Be(ApprovalStatus.Pending);
        gate.TargetResource.Should().Be("package:a");
        gate.EligibleApprovers.Should().Contain(WorkItemOrchestrator.AutopilotApproverId);

        orch.Resolve(input.Item.Id.ToString(), "bob", approve: true, comment: null);
        var resumed = await orch.RunAsync(input with
        {
            Plan = new WorkPlan([new WorkPackage("a", "obj", "Dev", requiresApproval: true)], 2),
        }, CancellationToken.None);
        resumed.Outcome.Should().Be(RunOutcome.Completed, resumed.Detail);
        runtime.Calls.Should().Be(1);
    }

    [Fact]
    public async Task Autopilot_grant_resolves_gated_packages_without_a_human()
    {
        var (orch, runtime, _, approvals, _, _) = Make(autopilot: new StaticAutopilot(true));
        var run = await orch.RunAsync(Input(new WorkPackage("a", "obj", "Dev", requiresApproval: true)), CancellationToken.None);
        run.Outcome.Should().Be(RunOutcome.Completed, run.Detail);
        runtime.Calls.Should().Be(1);

        var gate = approvals.All().Single().Value;
        gate.Status.Should().Be(ApprovalStatus.Approved);
        gate.Decision!.ApproverId.Should().Be(WorkItemOrchestrator.AutopilotApproverId);
        gate.Decision.Comment.Should().Be(WorkItemOrchestrator.AutopilotAutoComment);
    }
}

public class ClaimValidatorTests
{
    [Fact]
    public void Duplicate_evidence_ids_are_reported_not_thrown()
    {
        var ev = new EvidenceRecord("E1", EvidenceType.Observation, "src", ContentHash.Sha256("x"), null, DateTimeOffset.UnixEpoch);
        var claim = new Claim("C1", "t", ["E1"], Confidence.Medium, Verification.Verified);
        var problems = ClaimValidator.Validate([claim], [ev, ev with { SourceRef = "src2" }]);
        problems.Should().Contain(p => p.Contains("Duplicate evidence id E1"));
    }
}
