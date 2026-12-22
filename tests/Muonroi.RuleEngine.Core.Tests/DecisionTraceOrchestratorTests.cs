namespace Muonroi.RuleEngine.Core.Tests;

public sealed class DecisionTraceOrchestratorTests
{
    public sealed class PricingContext
    {
        public string Tier { get; init; } = "VIP";
    }

    private sealed class DelegateRule(
        string code,
        int order,
        Func<PricingContext, FactBag, RuleResult> evaluate,
        HookPoint hookPoint = HookPoint.BeforeRule) : IRule<PricingContext>
    {
        public string Code { get; } = code;
        public int Order { get; } = order;
        public HookPoint HookPoint { get; } = hookPoint;
        public string Name { get; } = code;

        public Task<RuleResult> EvaluateAsync(PricingContext context, FactBag facts, CancellationToken ct)
            => Task.FromResult(evaluate(context, facts));

        public Task ExecuteAsync(PricingContext context, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private static RuleOrchestrator<PricingContext> CreateOrchestrator(
        IEnumerable<IRule<PricingContext>> rules,
        IEnumerable<IHookHandler<PricingContext>>? hooks = null)
        => new(rules, hooks ?? []);

    [Fact]
    public async Task ExecuteWithTraceAsync_RecordsAppliedNotAppliedChangesAndRoot()
    {
        RuleOrchestrator<PricingContext> orchestrator = CreateOrchestrator(
        [
            new DelegateRule("vip-tier", 1, (ctx, facts) =>
            {
                if (ctx.Tier != "VIP")
                {
                    return RuleResult.NotApplied($"Tier is {ctx.Tier}.");
                }

                facts.Set("finalPrice", 900d);
                return RuleResult.Applied("Tier is VIP.");
            }),
            new DelegateRule("standard-tier", 2, (ctx, facts) =>
                ctx.Tier == "VIP"
                    ? RuleResult.NotApplied("Tier is VIP, standard pricing does not apply.")
                    : RuleResult.Applied())
        ]);

        OrchestratorResult result = await orchestrator.ExecuteWithTraceAsync(
            new PricingContext(),
            ExecutionMode.AllOrNothing,
            initialFacts: new Dictionary<string, object?> { ["subtotal"] = 1000d, ["finalPrice"] = 1000d });

        result.IsSuccess.Should().BeTrue();
        result.Facts.Get<double>("finalPrice").Should().Be(900d);
        DecisionTrace trace = result.Trace!;
        trace.Source.Should().Be("Muonroi.RuleEngine.Core.RuleOrchestrator");
        trace.Root.Kind.Should().Be(TraceNodeKind.Execution);
        trace.Root.Outcome.Should().Be(TraceOutcome.Applied);
        trace.Root.Children.Select(x => x.Code).Should().Equal("vip-tier", "standard-tier");

        TraceNode vip = trace.FindByCode("vip-tier")!;
        vip.Outcome.Should().Be(TraceOutcome.Applied);
        vip.Reason.Should().Be("Tier is VIP.");
        vip.ParentNodeId.Should().Be(trace.Root.NodeId);
        TraceValueChange change = vip.Changes.Single();
        change.Key.Should().Be("finalPrice");
        change.Before.Should().Be(1000d);
        change.After.Should().Be(900d);

        TraceNode standard = trace.FindByCode("standard-tier")!;
        standard.Outcome.Should().Be(TraceOutcome.NotApplied);
        standard.Reason.Should().Contain("standard pricing does not apply");
        standard.Changes.Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteWithResultAsync_PlainPath_LeavesTraceNull()
    {
        RuleOrchestrator<PricingContext> orchestrator = CreateOrchestrator(
            [new DelegateRule("r1", 1, (_, _) => RuleResult.Passed())]);

        OrchestratorResult result = await orchestrator.ExecuteWithResultAsync(new PricingContext());

        result.IsSuccess.Should().BeTrue();
        result.Trace.Should().BeNull();
    }

    [Fact]
    public async Task ExecuteWithTraceAsync_FilteredRule_IsSkippedWithReason()
    {
        RuleOrchestrator<PricingContext> orchestrator = CreateOrchestrator(
        [
            new DelegateRule("before", 1, (_, _) => RuleResult.Applied(), HookPoint.BeforeRule),
            new DelegateRule("after", 2, (_, _) => RuleResult.Applied(), HookPoint.AfterRule)
        ]);

        OrchestratorResult result = await orchestrator.ExecuteWithTraceAsync(
            new PricingContext(), ExecutionMode.AllOrNothing, filterPoint: HookPoint.BeforeRule);

        result.Trace!.FindByCode("before")!.Outcome.Should().Be(TraceOutcome.Applied);
        TraceNode skipped = result.Trace.FindByCode("after")!;
        skipped.Outcome.Should().Be(TraceOutcome.Skipped);
        skipped.Reason.Should().Contain("Filtered out");
    }

    [Fact]
    public async Task ExecuteWithTraceAsync_Failure_StopsAndSkipsRemaining()
    {
        RuleOrchestrator<PricingContext> orchestrator = CreateOrchestrator(
        [
            new DelegateRule("ok", 1, (_, facts) =>
            {
                facts.Set("x", 1);
                return RuleResult.Applied();
            }),
            new DelegateRule("bad", 2, (_, _) => RuleResult.Failure("price missing")),
            new DelegateRule("never", 3, (_, _) => RuleResult.Applied())
        ]);

        OrchestratorResult result = await orchestrator.ExecuteWithTraceAsync(new PricingContext(), ExecutionMode.AllOrNothing);

        result.IsSuccess.Should().BeFalse();
        DecisionTrace trace = result.Trace!;
        trace.Root.Outcome.Should().Be(TraceOutcome.Failed);
        trace.FindByCode("ok")!.Outcome.Should().Be(TraceOutcome.Applied);
        TraceNode bad = trace.FindByCode("bad")!;
        bad.Outcome.Should().Be(TraceOutcome.Failed);
        bad.Reason.Should().Be("price missing");
        TraceNode never = trace.FindByCode("never")!;
        never.Outcome.Should().Be(TraceOutcome.Skipped);
        never.Reason.Should().Contain("stopped");
    }

    [Fact]
    public async Task ExecuteWithTraceAsync_ThrowingRule_IsErrorNode()
    {
        RuleOrchestrator<PricingContext> orchestrator = CreateOrchestrator(
        [
            new DelegateRule("boom", 1, (_, _) => throw new InvalidOperationException("kaboom"))
        ]);

        OrchestratorResult result = await orchestrator.ExecuteWithTraceAsync(
            new PricingContext(), ExecutionMode.BestEffort);

        result.IsSuccess.Should().BeFalse();
        TraceNode node = result.Trace!.FindByCode("boom")!;
        node.Outcome.Should().Be(TraceOutcome.Error);
        node.Reason.Should().Be("kaboom");
    }

    [Fact]
    public async Task ExecuteWithTraceAsync_NestedExecution_AttachesChildrenUnderRule()
    {
        RuleOrchestrator<PricingContext> orchestrator = CreateOrchestrator(
        [
            new DelegateRule("outer", 1, (_, _) =>
            {
                DecisionTraceScope.Current.Should().NotBeNull();
                DecisionTraceScope.Current!.AddChild(new TraceNodeBuilder
                {
                    Code = "inner-table",
                    Kind = TraceNodeKind.DecisionTable,
                    Outcome = TraceOutcome.Applied
                }.Build());
                return RuleResult.Applied();
            })
        ]);

        OrchestratorResult result = await orchestrator.ExecuteWithTraceAsync(new PricingContext(), ExecutionMode.AllOrNothing);

        TraceNode outer = result.Trace!.FindByCode("outer")!;
        TraceNode inner = outer.Children.Single();
        inner.Code.Should().Be("inner-table");
        inner.ParentNodeId.Should().Be(outer.NodeId);
        DecisionTraceScope.Current.Should().BeNull();
    }

    [Fact]
    public async Task DecisionExecutorInterface_ReturnsUnifiedResult()
    {
        IDecisionExecutor<PricingContext> executor = CreateOrchestrator(
            [new DelegateRule("r1", 1, (_, facts) =>
            {
                facts.Set("y", 2);
                return RuleResult.Applied();
            })]);

        DecisionExecutionResult result = await executor.ExecuteWithTraceAsync(new PricingContext());

        result.IsSuccess.Should().BeTrue();
        result.Facts.Get<int>("y").Should().Be(2);
        result.Trace.FindByCode("r1")!.Outcome.Should().Be(TraceOutcome.Applied);
        result.RuleResults.Should().ContainKey("r1");
    }

    [Fact]
    public async Task DecisionTraceHook_CollectsTraceThroughHookPipeline()
    {
        DecisionTraceHook<PricingContext> hook = new();
        RuleOrchestrator<PricingContext> orchestrator = CreateOrchestrator(
        [
            new DelegateRule("vip-tier", 1, (_, facts) =>
            {
                facts.Set("finalPrice", 900d);
                return RuleResult.Applied("Tier is VIP.");
            }),
            new DelegateRule("standard-tier", 2, (_, _) => RuleResult.NotApplied("Tier is VIP."))
        ], [hook]);

        OrchestratorResult result = await orchestrator.ExecuteWithResultAsync(
            new PricingContext(),
            initialFacts: new Dictionary<string, object?> { ["finalPrice"] = 1000d });
        DecisionTrace trace = hook.BuildTrace(result.Facts);

        result.Trace.Should().BeNull();
        trace.Root.Outcome.Should().Be(TraceOutcome.Applied);
        trace.FindByCode("vip-tier")!.Changes.Single().After.Should().Be(900d);
        trace.FindByCode("standard-tier")!.Outcome.Should().Be(TraceOutcome.NotApplied);
    }
}
