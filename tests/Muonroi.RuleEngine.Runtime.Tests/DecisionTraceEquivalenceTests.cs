using DecisionTableModel = Muonroi.RuleEngine.DecisionTable.Models.DecisionTable;

namespace Muonroi.RuleEngine.Runtime.Tests;

/// <summary>
/// Proves the unified execution model: the same pricing scenario run through the
/// Core orchestrator and through the decision-table executor (both via
/// <see cref="IDecisionExecutor{TContext}"/>) yields the same result facts and an
/// equivalent explanation trace (same applied / non-applied codes, same
/// before/after price change), and that Runtime paths emit the same contract.
/// </summary>
public sealed class DecisionTraceEquivalenceTests
{
    public sealed class PricingContext
    {
        public string Tier { get; init; } = "Standard";
        public double Subtotal { get; init; }
    }

    private sealed class VipTierRule : IRule<PricingContext>
    {
        public string Code => "vip-tier";
        public int Order => 1;
        public string Name => Code;

        public Task<RuleResult> EvaluateAsync(PricingContext ctx, FactBag facts, CancellationToken ct)
        {
            if (ctx.Tier != "VIP" || ctx.Subtotal < 500)
            {
                return Task.FromResult(RuleResult.NotApplied(
                    $"VIP pricing requires tier VIP and subtotal >= 500; got tier {ctx.Tier}, subtotal {ctx.Subtotal}."));
            }

            facts.Set("DiscountPercent", 10d);
            facts.Set("FinalPrice", ctx.Subtotal * 0.9);
            return Task.FromResult(RuleResult.Applied("Tier is VIP and subtotal >= 500."));
        }

        public Task ExecuteAsync(PricingContext context, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class StandardTierRule : IRule<PricingContext>
    {
        public string Code => "standard-tier";
        public int Order => 2;
        public string Name => Code;

        public Task<RuleResult> EvaluateAsync(PricingContext ctx, FactBag facts, CancellationToken ct)
        {
            if (facts.TryGet<double>("DiscountPercent", out _))
            {
                return Task.FromResult(RuleResult.NotApplied("A discount tier already applied."));
            }

            facts.Set("DiscountPercent", 0d);
            facts.Set("FinalPrice", ctx.Subtotal);
            return Task.FromResult(RuleResult.Applied("Standard pricing."));
        }

        public Task ExecuteAsync(PricingContext context, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private static DecisionTableModel CreatePricingTable()
    {
        DecisionTableColumn tier = new() { Id = "c_tier", Name = "Tier", Label = "Tier", DataType = "string" };
        DecisionTableColumn subtotal = new() { Id = "c_sub", Name = "Subtotal", Label = "Subtotal", DataType = "number" };
        DecisionTableColumn discount = new() { Id = "c_disc", Name = "DiscountPercent", Label = "Discount %", DataType = "number" };
        DecisionTableColumn finalPrice = new() { Id = "c_final", Name = "FinalPrice", Label = "Final price", DataType = "number" };

        return new DecisionTableModel
        {
            Id = "pricing",
            Name = "Pricing",
            HitPolicy = HitPolicy.First,
            InputColumns = [tier, subtotal],
            OutputColumns = [discount, finalPrice],
            Rows =
            [
                new DecisionTableRow
                {
                    Id = "vip-tier",
                    Order = 1,
                    InputCells =
                    [
                        new DecisionTableCell { ColumnId = tier.Id, Expression = "'VIP'" },
                        new DecisionTableCell { ColumnId = subtotal.Id, Expression = ">= 500" }
                    ],
                    OutputCells =
                    [
                        new DecisionTableCell { ColumnId = discount.Id, Expression = "10" },
                        new DecisionTableCell { ColumnId = finalPrice.Id, Expression = "Subtotal * 0.9" }
                    ]
                },
                new DecisionTableRow
                {
                    Id = "standard-tier",
                    Order = 2,
                    InputCells =
                    [
                        new DecisionTableCell { ColumnId = tier.Id, Expression = "-" },
                        new DecisionTableCell { ColumnId = subtotal.Id, Expression = "-" }
                    ],
                    OutputCells =
                    [
                        new DecisionTableCell { ColumnId = discount.Id, Expression = "0" },
                        new DecisionTableCell { ColumnId = finalPrice.Id, Expression = "Subtotal" }
                    ]
                }
            ]
        };
    }

    private static (string[] Applied, string[] NotApplied) Summarize(DecisionTrace trace, TraceNodeKind kind)
    {
        TraceNode[] nodes = [.. trace.Root.Children.Where(x => x.Kind == kind)];
        return (
            [.. nodes.Where(x => x.Outcome == TraceOutcome.Applied).Select(x => x.Code)],
            [.. nodes.Where(x => x.Outcome != TraceOutcome.Applied).Select(x => x.Code)]);
    }

    [Theory]
    [InlineData("VIP", 1000d, 900d, 10d, "vip-tier", "standard-tier")]
    [InlineData("Standard", 200d, 200d, 0d, "standard-tier", "vip-tier")]
    public async Task PricingScenario_CoreOrchestratorAndDecisionTable_ProduceEquivalentResultAndTrace(
        string tier, double subtotal, double expectedFinal, double expectedDiscount,
        string expectedApplied, string expectedNotApplied)
    {
        // Path 1: Core orchestrator with code rules.
        IDecisionExecutor<PricingContext> core = new RuleOrchestrator<PricingContext>(
            [new VipTierRule(), new StandardTierRule()], []);
        DecisionExecutionResult coreResult = await core.ExecuteWithTraceAsync(
            new PricingContext { Tier = tier, Subtotal = subtotal },
            new Dictionary<string, object?>
            {
                ["Tier"] = tier,
                ["Subtotal"] = subtotal,
                ["FinalPrice"] = subtotal
            });

        // Path 2: Decision table executor with the same pricing logic as rows.
        IDecisionExecutor<DecisionTableExecutionRequest> table = new DecisionTableExecutor();
        DecisionExecutionResult tableResult = await table.ExecuteWithTraceAsync(
            new DecisionTableExecutionRequest(
                CreatePricingTable(),
                new Dictionary<string, object?>
                {
                    ["Tier"] = tier,
                    ["Subtotal"] = subtotal,
                    ["FinalPrice"] = subtotal
                }));

        // Same result.
        coreResult.IsSuccess.Should().BeTrue();
        tableResult.IsSuccess.Should().BeTrue();
        coreResult.Facts.Get<double>("FinalPrice").Should().Be(expectedFinal);
        tableResult.Facts.Get<double>("FinalPrice").Should().Be(expectedFinal);
        coreResult.Facts.Get<double>("DiscountPercent").Should().Be(expectedDiscount);
        tableResult.Facts.Get<double>("DiscountPercent").Should().Be(expectedDiscount);

        // Equivalent trace: same applied / non-applied decision codes.
        (string[] coreApplied, string[] coreNotApplied) = Summarize(coreResult.Trace, TraceNodeKind.Rule);
        (string[] tableApplied, string[] tableNotApplied) = Summarize(tableResult.Trace, TraceNodeKind.DecisionTableRow);
        coreApplied.Should().Equal(expectedApplied);
        tableApplied.Should().Equal(expectedApplied);
        coreNotApplied.Should().Equal(expectedNotApplied);
        tableNotApplied.Should().Equal(expectedNotApplied);

        // Same before/after explanation on the applied node. When the final price
        // equals the subtotal there is no FinalPrice change on either path.
        TraceValueChange? coreChange = coreResult.Trace.FindByCode(expectedApplied)!
            .Changes.SingleOrDefault(x => x.Key == "FinalPrice");
        TraceValueChange? tableChange = tableResult.Trace.FindByCode(expectedApplied)!
            .Changes.SingleOrDefault(x => x.Key == "FinalPrice");
        if (expectedFinal == subtotal)
        {
            coreChange.Should().BeNull();
            tableChange.Should().BeNull();
        }
        else
        {
            coreChange!.Before.Should().Be(subtotal);
            tableChange!.Before.Should().Be(subtotal);
            coreChange.After.Should().Be(expectedFinal);
            tableChange.After.Should().Be(expectedFinal);
        }

        TraceValueChange coreDiscount = coreResult.Trace.FindByCode(expectedApplied)!
            .Changes.Single(x => x.Key == "DiscountPercent");
        TraceValueChange tableDiscount = tableResult.Trace.FindByCode(expectedApplied)!
            .Changes.Single(x => x.Key == "DiscountPercent");
        coreDiscount.BeforeExists.Should().BeFalse();
        tableDiscount.BeforeExists.Should().BeFalse();
        coreDiscount.After.Should().Be(expectedDiscount);
        tableDiscount.After.Should().Be(expectedDiscount);

        // Both traces carry a reason for the non-applied decision.
        coreResult.Trace.FindByCode(expectedNotApplied)!.Reason.Should().NotBeNullOrWhiteSpace();
        tableResult.Trace.FindByCode(expectedNotApplied)!.Reason.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task DecisionTableRuleAdapter_InsideTracedOrchestrator_NestsTableTraceUnderRuleNode()
    {
        IDecisionTableStore store = Substitute.For<IDecisionTableStore>();
        store.GetByIdAsync("pricing", Arg.Any<CancellationToken>()).Returns(CreatePricingTable());
        IContextProjector<PricingContext> projector = Substitute.For<IContextProjector<PricingContext>>();
        projector.Project(Arg.Any<PricingContext>())
            .Returns(new Dictionary<string, object?>());

        DecisionTableRuleAdapter<PricingContext> adapter = new(
            "pricing-table", "pricing", store, new DecisionTableExecutor(), projector,
            Substitute.For<IMLog<DecisionTableRuleAdapter<PricingContext>>>());
        RuleOrchestrator<PricingContext> orchestrator = new([adapter], []);

        OrchestratorResult result = await orchestrator.ExecuteWithTraceAsync(
            new PricingContext { Tier = "VIP", Subtotal = 1000d },
            ExecutionMode.AllOrNothing,
            initialFacts: new Dictionary<string, object?> { ["Tier"] = "VIP", ["Subtotal"] = 1000d });

        result.IsSuccess.Should().BeTrue();
        result.Facts.Get<double>("FinalPrice").Should().Be(900d);
        TraceNode ruleNode = result.Trace!.FindByCode("pricing-table")!;
        ruleNode.Outcome.Should().Be(TraceOutcome.Applied);
        ruleNode.Reason.Should().Contain("vip-tier");
        TraceNode tableNode = ruleNode.Children.Single();
        tableNode.Kind.Should().Be(TraceNodeKind.DecisionTable);
        tableNode.ParentNodeId.Should().Be(ruleNode.NodeId);
        tableNode.Children.Single(x => x.Code == "vip-tier").Outcome.Should().Be(TraceOutcome.Applied);
        tableNode.Children.Single(x => x.Code == "standard-tier").Outcome.Should().Be(TraceOutcome.Skipped);
    }

    private sealed class DelegateFactRule(string code, Action<FactBag> action) : IRule<FactBagRuleContext>
    {
        public string Code { get; } = code;
        public string Name { get; } = code;

        public Task ExecuteAsync(FactBagRuleContext context, CancellationToken cancellationToken = default)
        {
            action(context.Facts);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task RuntimeRuleEngine_ExecuteWithTrace_RecordsAppliedSkippedAndChanges()
    {
        RuleEngine<FactBagRuleContext> engine = new();
        engine.AddRule(new DelegateFactRule("discount", facts => facts.Set("FinalPrice", 900d)));
        engine.AddRule(new DelegateFactRule("shipping", facts => facts.Set("Shipping", 30d)));

        FactBagRuleContext context = new(new FactBag());
        DecisionExecutionResult result = await engine.ExecuteWithTraceAsync(
            context,
            selectedRuleCodes: ["discount"],
            initialFacts: new Dictionary<string, object?> { ["FinalPrice"] = 1000d },
            cancellationToken: CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Facts.Get<double>("FinalPrice").Should().Be(900d);
        result.Trace.Source.Should().Be("Muonroi.RuleEngine.Runtime.RuleEngine");
        TraceNode discount = result.Trace.FindByCode("discount")!;
        discount.Outcome.Should().Be(TraceOutcome.Applied);
        discount.Changes.Single().Before.Should().Be(1000d);
        discount.Changes.Single().After.Should().Be(900d);
        result.Trace.FindByCode("shipping")!.Outcome.Should().Be(TraceOutcome.Skipped);
    }

    [Fact]
    public async Task RuntimeRuleEngine_ExecuteWithTrace_RuleFailureReturnsErrorTraceInsteadOfThrowing()
    {
        RuleEngine<FactBagRuleContext> engine = new();
        engine.AddRule(new DelegateFactRule("boom", _ => throw new InvalidOperationException("kaboom")));
        engine.AddRule(new DelegateFactRule("never", facts => facts.Set("x", 1)));

        DecisionExecutionResult result = await engine.ExecuteWithTraceAsync(
            new FactBagRuleContext(new FactBag()));

        result.IsSuccess.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Should().Be("kaboom");
        result.Trace.FindByCode("boom")!.Outcome.Should().Be(TraceOutcome.Error);
        result.Trace.FindByCode("never")!.Outcome.Should().Be(TraceOutcome.Skipped);
    }

    public sealed class WorkflowContext
    {
        public int Value { get; init; }
    }

    private sealed class DoubleRule : IRule<WorkflowContext>
    {
        public string Code => "DOUBLE_RULE";
        public string Name => Code;

        public Task<RuleResult> EvaluateAsync(WorkflowContext ctx, FactBag facts, CancellationToken ct)
        {
            facts.Set("doubled", ctx.Value * 2);
            return Task.FromResult(RuleResult.Applied("Doubled the value."));
        }

        public Task ExecuteAsync(WorkflowContext context, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private static RulesEngineService CreateWorkflowService(
        IRuleSetRuntimeCache cache,
        ICanaryRolloutService canary,
        IServiceProvider? provider = null)
    {
        SystemExecutionContextAccessor accessor = new();
        accessor.Set(new SystemExecutionContext(
            "test-tenant", null, null, Guid.NewGuid().ToString("N"), null, null, false, [], "test"));
        return new RulesEngineService(
            store: Substitute.For<IRuleSetStore>(),
            licenseGuard: Substitute.For<ILicenseGuard>(),
            runtimeCache: cache,
            canaryRolloutService: canary,
            serviceProvider: provider,
            executionContextAccessor: accessor);
    }

    [Fact]
    public async Task RulesEngineService_CodeWorkflow_ExecuteWithTrace_ReturnsPerRuleTree()
    {
        const string json = """
                            {
                              "workflowName": "wf-trace",
                              "executionMode": "BestEffort",
                              "rules": [ "DOUBLE_RULE" ]
                            }
                            """;
        IRuleSetRuntimeCache cache = Substitute.For<IRuleSetRuntimeCache>();
        cache.GetOrCreateAsync("test-tenant", "wf-trace", Arg.Any<Func<Task<string?>>>(), Arg.Any<CancellationToken>())
            .Returns(json);
        ICanaryRolloutService canary = Substitute.For<ICanaryRolloutService>();
        canary.GetCanaryVersionForTenantAsync("wf-trace", "test-tenant", Arg.Any<CancellationToken>())
            .Returns((int?)null);
        await using ServiceProvider provider = new ServiceCollection()
            .AddSingleton<IRule<WorkflowContext>, DoubleRule>()
            .BuildServiceProvider();
        RulesEngineService service = CreateWorkflowService(cache, canary, provider);

        IDecisionExecutor<WorkflowContext> executor = new RulesEngineDecisionExecutor<WorkflowContext>(service, "wf-trace");
        DecisionExecutionResult result = await executor.ExecuteWithTraceAsync(new WorkflowContext { Value = 6 });

        result.IsSuccess.Should().BeTrue();
        result.Facts.Get<int>("doubled").Should().Be(12);
        TraceNode node = result.Trace.FindByCode("DOUBLE_RULE")!;
        node.Outcome.Should().Be(TraceOutcome.Applied);
        node.Reason.Should().Be("Doubled the value.");
        node.Changes.Single().Key.Should().Be("doubled");
    }

    [Fact]
    public async Task RulesEngineService_MissingWorkflow_ExecuteWithTrace_ReturnsSkippedRoot()
    {
        IRuleSetRuntimeCache cache = Substitute.For<IRuleSetRuntimeCache>();
        cache.GetOrCreateAsync("test-tenant", "wf-missing", Arg.Any<Func<Task<string?>>>(), Arg.Any<CancellationToken>())
            .Returns((string?)null);
        ICanaryRolloutService canary = Substitute.For<ICanaryRolloutService>();
        canary.GetCanaryVersionForTenantAsync("wf-missing", "test-tenant", Arg.Any<CancellationToken>())
            .Returns((int?)null);
        RulesEngineService service = CreateWorkflowService(cache, canary);

        OrchestratorResult result = await service.ExecuteWithTraceAsync("wf-missing", new WorkflowContext());

        result.IsSuccess.Should().BeTrue();
        result.Trace.Should().NotBeNull();
        result.Trace!.Root.Outcome.Should().Be(TraceOutcome.Skipped);
        result.Trace.Root.Code.Should().Be("wf-missing");
    }
}
