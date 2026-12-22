namespace Muonroi.RuleEngine.Abstractions.Tests;

public sealed class DecisionTraceTests
{
    [Fact]
    public void Diff_ReportsAddedChangedRemoved_AndAbsentVersusNull()
    {
        Dictionary<string, object?> before = new() { ["keep"] = 1, ["change"] = "a", ["remove"] = true, ["toNull"] = 5 };
        Dictionary<string, object?> after = new() { ["keep"] = 1, ["change"] = "b", ["add"] = 2.5, ["toNull"] = null };

        IReadOnlyList<TraceValueChange> changes = DecisionTraceDiff.Compute(before, after);

        Assert.Equal(new[] { "add", "change", "remove", "toNull" }, changes.Select(x => x.Key));
        TraceValueChange add = changes.Single(x => x.Key == "add");
        Assert.False(add.BeforeExists);
        Assert.Equal(2.5, add.After);
        TraceValueChange remove = changes.Single(x => x.Key == "remove");
        Assert.False(remove.AfterExists);
        Assert.Equal(true, remove.Before);
        TraceValueChange toNull = changes.Single(x => x.Key == "toNull");
        Assert.True(toNull.AfterExists);
        Assert.Null(toNull.After);
    }

    [Fact]
    public void Builder_WiresParentIds_AndTraceFindsNodes()
    {
        TraceNodeBuilder root = new() { Code = "root", Kind = TraceNodeKind.Execution, Outcome = TraceOutcome.Applied };
        root.AddChild(new TraceNodeBuilder
        {
            Code = "vip-tier",
            Kind = TraceNodeKind.Rule,
            Outcome = TraceOutcome.NotApplied,
            Reason = "Tier is Standard."
        }.Build());

        DecisionTrace trace = new() { Source = "test", Root = root.Build() };

        Assert.Null(trace.Root.ParentNodeId);
        TraceNode child = trace.Root.Children.Single();
        Assert.Equal(trace.Root.NodeId, child.ParentNodeId);
        Assert.Same(child, trace.FindByCode("VIP-TIER"));
        Assert.Null(trace.FindByCode("missing"));
        Assert.Equal(new[] { "root", "vip-tier" }, trace.Flatten().Select(x => x.Code));
    }

    [Fact]
    public void RuleResult_AppliedAndNotApplied_CarryOutcomeAndReason_WithoutFailing()
    {
        RuleResult applied = RuleResult.Applied("matched");
        Assert.True(applied.IsSuccess);
        Assert.Equal(TraceOutcome.Applied, applied.Outcome);
        Assert.Equal("matched", applied.Reason);

        RuleResult notApplied = RuleResult.NotApplied("condition false");
        Assert.True(notApplied.IsSuccess);
        Assert.Equal(TraceOutcome.NotApplied, notApplied.Outcome);

        Assert.Null(RuleResult.Passed().Outcome);
        Assert.Null(RuleResult.Failure("x").Outcome);
    }

    [Fact]
    public void FactBagSnapshot_IsIndependentCopy()
    {
        FactBag facts = new();
        facts.Set("price", 100);
        IReadOnlyDictionary<string, object?> snapshot = facts.Snapshot();
        facts.Set("price", 90);
        facts.Set("extra", true);

        Assert.Equal(100, snapshot["price"]);
        Assert.False(snapshot.ContainsKey("extra"));
    }

    [Fact]
    public async Task DecisionTraceScope_NestsAndRestores()
    {
        List<TraceNode> outer = [];
        List<TraceNode> inner = [];
        Assert.Null(DecisionTraceScope.Current);

        using (DecisionTraceScope.Push(new ListSink(outer)))
        {
            Assert.NotNull(DecisionTraceScope.Current);
            using (DecisionTraceScope.Push(new ListSink(inner)))
            {
                await Task.Yield();
                DecisionTraceScope.Current!.AddChild(new TraceNode { Code = "inner" });
            }

            DecisionTraceScope.Current!.AddChild(new TraceNode { Code = "outer" });
        }

        Assert.Null(DecisionTraceScope.Current);
        Assert.Equal("inner", inner.Single().Code);
        Assert.Equal("outer", outer.Single().Code);
    }

    [Fact]
    public async Task OrchestratorInterface_DefaultTracedExecution_SynthesizesTreeFromRuleResults()
    {
        IMRuleOrchestrator<TestContext> orchestrator = new StubOrchestrator();

        OrchestratorResult result = await orchestrator.ExecuteWithTraceAsync(new TestContext());

        Assert.NotNull(result.Trace);
        Assert.Equal(TraceOutcome.Applied, result.Trace!.Root.Outcome);
        Assert.Equal(TraceOutcome.NotApplied, result.Trace.FindByCode("r1")!.Outcome);
        Assert.Equal("no match", result.Trace.FindByCode("r1")!.Reason);
    }

    private sealed class ListSink(List<TraceNode> nodes) : IDecisionTraceSink
    {
        public void AddChild(TraceNode node) => nodes.Add(node);
    }

    private sealed class TestContext : IRuleContext
    {
        public void HaltGroup()
        {
        }
    }

    private sealed class StubOrchestrator : IMRuleOrchestrator<TestContext>
    {
        public Task<OrchestratorResult> ExecuteAsync(TestContext context, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(OrchestratorResult.Success(
                ExecutionMode.AllOrNothing,
                new FactBag(),
                new Dictionary<string, RuleResult> { ["r1"] = RuleResult.NotApplied("no match") }));
        }
    }
}
