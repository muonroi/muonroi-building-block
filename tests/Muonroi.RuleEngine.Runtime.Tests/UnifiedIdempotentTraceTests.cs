using Muonroi.RuleEngine.Abstractions.Execution;

namespace Muonroi.RuleEngine.Runtime.Tests;

/// <summary>
/// Unified idempotency + trace API on the Runtime engines (RuleEngine and
/// RulesEngineService workflows) plus the full per-rule trace for the legacy
/// Microsoft RulesEngine path.
/// </summary>
public sealed class UnifiedIdempotentTraceTests
{
    private sealed class DelegateFactRule(
        string code, Func<FactBag, CancellationToken, Task> action) : IRule<FactBagRuleContext>
    {
        public int Executions;
        public string Code { get; } = code;
        public string Name { get; } = code;

        public async Task ExecuteAsync(FactBagRuleContext context, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Executions);
            await action(context.Facts, cancellationToken);
        }
    }

    [Fact]
    public async Task RuntimeRuleEngine_Unified_ReplaysSameTraceWithoutRerunning()
    {
        DelegateFactRule rule = new("discount", (facts, _) =>
        {
            facts.Set("FinalPrice", 900d);
            return Task.CompletedTask;
        });
        RuleEngine<FactBagRuleContext> engine = new();
        engine.AddRule(rule);
        DecisionExecutionOptions options = new() { IdempotencyKey = "rt-1" };

        DecisionExecutionResult first = await engine.ExecuteAsync(
            new FactBagRuleContext(new FactBag()), options,
            new Dictionary<string, object?> { ["FinalPrice"] = 1000d });
        DecisionExecutionResult replay = await engine.ExecuteAsync(
            new FactBagRuleContext(new FactBag()), options,
            new Dictionary<string, object?> { ["FinalPrice"] = 1000d });

        first.WasReplayed.Should().BeFalse();
        replay.WasReplayed.Should().BeTrue();
        replay.Trace.TraceId.Should().Be(first.Trace.TraceId);
        replay.Facts.Get<double>("FinalPrice").Should().Be(900d);
        rule.Executions.Should().Be(1);
    }

    [Fact]
    public async Task RuntimeRuleEngine_Unified_ConcurrentSameKey_ExecutesOnce()
    {
        DelegateFactRule rule = new("slow", async (facts, ct) =>
        {
            await Task.Delay(100, ct);
            facts.Set("done", true);
        });
        RuleEngine<FactBagRuleContext> engine = new();
        engine.AddRule(rule);
        DecisionExecutionOptions options = new() { IdempotencyKey = "rt-burst" };

        DecisionExecutionResult[] results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ =>
                engine.ExecuteAsync(new FactBagRuleContext(new FactBag()), options)));

        rule.Executions.Should().Be(1);
        results.Count(r => !r.WasReplayed).Should().Be(1);
        results.Select(r => r.Trace.TraceId).Distinct().Should().ContainSingle();
    }

    [Fact]
    public async Task RuntimeRuleEngine_Unified_TimeoutAndStepLimit_ReturnErrorTraceNotCached()
    {
        bool slow = true;
        DelegateFactRule slowRule = new("maybe-slow", async (facts, ct) =>
        {
            if (slow)
            {
                await Task.Delay(5_000, ct);
            }

            facts.Set("done", true);
        });
        RuleEngine<FactBagRuleContext> engine = new();
        engine.AddRule(slowRule);
        DecisionExecutionOptions options = new()
        {
            IdempotencyKey = "rt-timeout",
            Limits = new RuleExecutionLimits { Timeout = TimeSpan.FromMilliseconds(50) }
        };

        DecisionExecutionResult timedOut =
            await engine.ExecuteAsync(new FactBagRuleContext(new FactBag()), options);
        timedOut.IsSuccess.Should().BeFalse();
        timedOut.Trace.Root.Outcome.Should().Be(TraceOutcome.Error);
        timedOut.Trace.Root.Metadata[IdempotentDecisionExecution.ErrorKindMetadataKey]
            .Should().Be(IdempotentDecisionExecution.TimeoutErrorKind);

        slow = false;
        DecisionExecutionResult retry =
            await engine.ExecuteAsync(new FactBagRuleContext(new FactBag()), options);
        retry.IsSuccess.Should().BeTrue();
        retry.WasReplayed.Should().BeFalse();
        slowRule.Executions.Should().Be(2);

        DelegateFactRule one = new("one", (_, _) => Task.CompletedTask);
        DelegateFactRule two = new("two", (_, _) => Task.CompletedTask);
        RuleEngine<FactBagRuleContext> limited = new();
        limited.AddRule(one);
        limited.AddRule(two);
        DecisionExecutionResult stepLimited = await limited.ExecuteAsync(
            new FactBagRuleContext(new FactBag()),
            new DecisionExecutionOptions
            {
                IdempotencyKey = "rt-steps",
                Limits = new RuleExecutionLimits { MaxSteps = 1 }
            });
        stepLimited.IsSuccess.Should().BeFalse();
        stepLimited.Trace.Root.Metadata[IdempotentDecisionExecution.ErrorKindMetadataKey]
            .Should().Be(IdempotentDecisionExecution.LimitExceededErrorKind);
        stepLimited.Trace.FindByCode("one")!.Outcome.Should().Be(TraceOutcome.Applied);
        stepLimited.Trace.FindByCode("two")!.Outcome.Should().Be(TraceOutcome.Skipped);
    }

    public sealed class LegacyContext
    {
        public int Amount { get; init; }
    }

    private static RulesEngineService CreateWorkflowService(string workflowName, string json)
    {
        IRuleSetRuntimeCache cache = Substitute.For<IRuleSetRuntimeCache>();
        cache.GetOrCreateAsync("test-tenant", workflowName, Arg.Any<Func<Task<string?>>>(), Arg.Any<CancellationToken>())
            .Returns(json);
        ICanaryRolloutService canary = Substitute.For<ICanaryRolloutService>();
        canary.GetCanaryVersionForTenantAsync(workflowName, "test-tenant", Arg.Any<CancellationToken>())
            .Returns((int?)null);
        SystemExecutionContextAccessor accessor = new();
        accessor.Set(new SystemExecutionContext(
            "test-tenant", null, null, Guid.NewGuid().ToString("N"), null, null, false, [], "test"));
        return new RulesEngineService(
            store: Substitute.For<IRuleSetStore>(),
            licenseGuard: Substitute.For<ILicenseGuard>(),
            runtimeCache: cache,
            canaryRolloutService: canary,
            executionContextAccessor: accessor);
    }

    private const string LegacyJson = """
        [
          {
            "WorkflowName": "legacy-wf",
            "Rules": [
              {
                "RuleName": "CheckAmount",
                "Expression": "value.Amount > 10",
                "Actions": {
                  "OnSuccess": {
                    "Name": "OutputExpression",
                    "Context": { "Expression": "value.Amount * 2" }
                  }
                }
              },
              {
                "RuleName": "BigAmount",
                "Expression": "value.Amount > 1000",
                "ErrorMessage": "Amount is not big.",
                "Actions": {
                  "OnSuccess": {
                    "Name": "OutputExpression",
                    "Context": { "Expression": "1" }
                  }
                }
              },
              {
                "RuleName": "DisabledRule",
                "Enabled": false,
                "Expression": "true",
                "Actions": {
                  "OnSuccess": {
                    "Name": "OutputExpression",
                    "Context": { "Expression": "99" }
                  }
                }
              },
              {
                "RuleName": "GroupRule",
                "Operator": "And",
                "Rules": [
                  { "RuleName": "GroupChildA", "Expression": "value.Amount > 5" },
                  { "RuleName": "GroupChildB", "Expression": "value.Amount > 500" }
                ]
              }
            ]
          }
        ]
        """;

    [Fact]
    public async Task LegacyWorkflow_ExecuteWithTrace_FullPerRuleTree()
    {
        RulesEngineService service = CreateWorkflowService("legacy-wf", LegacyJson);

        OrchestratorResult result = await service.ExecuteWithTraceAsync(
            "legacy-wf", new LegacyContext { Amount = 25 },
            new Dictionary<string, object?> { ["seed"] = 7 });

        result.IsSuccess.Should().BeTrue();
        result.Facts.Get<int>("CheckAmount").Should().Be(50);
        result.Facts.Get<int>("seed").Should().Be(7);
        DecisionTrace trace = result.Trace!;
        trace.Root.Code.Should().Be("legacy-wf");
        trace.Root.Outcome.Should().Be(TraceOutcome.Applied);
        trace.Root.Children.Select(x => x.Code)
            .Should().Equal("CheckAmount", "BigAmount", "DisabledRule", "GroupRule");

        TraceNode check = trace.FindByCode("CheckAmount")!;
        check.Outcome.Should().Be(TraceOutcome.Applied);
        check.Reason.Should().Contain("value.Amount > 10");
        check.Metadata["expression"].Should().Be("value.Amount > 10");
        check.Metadata["action"].Should().Be("OutputExpression");
        check.Changes.Single().Key.Should().Be("CheckAmount");
        check.Changes.Single().After.Should().Be(50);

        TraceNode big = trace.FindByCode("BigAmount")!;
        big.Outcome.Should().Be(TraceOutcome.NotApplied);
        big.Reason.Should().Be("Amount is not big.");

        TraceNode disabled = trace.FindByCode("DisabledRule")!;
        disabled.Outcome.Should().Be(TraceOutcome.Skipped);
        disabled.Reason.Should().Contain("disabled");

        TraceNode group = trace.FindByCode("GroupRule")!;
        group.Outcome.Should().Be(TraceOutcome.NotApplied);
        group.Metadata["operator"].Should().Be("And");
        group.Children.Select(x => x.Code).Should().Equal("GroupChildA", "GroupChildB");
        group.Children[0].Outcome.Should().Be(TraceOutcome.Applied);
        group.Children[1].Outcome.Should().Be(TraceOutcome.NotApplied);
        group.Children[1].Reason.Should().Contain("value.Amount > 500");

        result.RuleResults["CheckAmount"].Outcome.Should().Be(TraceOutcome.Applied);
        result.RuleResults["BigAmount"].Outcome.Should().Be(TraceOutcome.NotApplied);
    }

    private const string LegacyErrorJson = """
        [
          {
            "WorkflowName": "legacy-error-wf",
            "Rules": [
              {
                "RuleName": "Broken",
                "Expression": "value.NoSuchProperty > 1",
                "Actions": {
                  "OnSuccess": {
                    "Name": "OutputExpression",
                    "Context": { "Expression": "1" }
                  }
                }
              },
              {
                "RuleName": "Fine",
                "Expression": "value.Amount > 10",
                "Actions": {
                  "OnSuccess": {
                    "Name": "OutputExpression",
                    "Context": { "Expression": "value.Amount * 2" }
                  }
                }
              }
            ]
          }
        ]
        """;

    [Fact]
    public async Task LegacyWorkflow_RuleError_TracedReturnsErrorNode_PlainStillThrows()
    {
        RulesEngineService service = CreateWorkflowService("legacy-error-wf", LegacyErrorJson);

        OrchestratorResult traced = await service.ExecuteWithTraceAsync(
            "legacy-error-wf", new LegacyContext { Amount = 25 });
        traced.IsSuccess.Should().BeFalse();
        traced.Trace!.Root.Outcome.Should().Be(TraceOutcome.Failed);
        TraceNode broken = traced.Trace.FindByCode("Broken")!;
        broken.Outcome.Should().Be(TraceOutcome.Error);
        broken.Reason.Should().NotBeNullOrWhiteSpace();
        traced.Trace.FindByCode("Fine")!.Outcome.Should().Be(TraceOutcome.Applied);
        traced.Errors.Should().ContainSingle();

        Func<Task> plain = () => service.ExecuteWithResultAsync(
            "legacy-error-wf", new LegacyContext { Amount = 25 });
        await plain.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task LegacyWorkflow_Unified_ReplaysSameTrace_AndLimitErrorNotCached()
    {
        RulesEngineService service = CreateWorkflowService("legacy-wf", LegacyJson);
        DecisionExecutionOptions options = new() { IdempotencyKey = "legacy-1" };

        OrchestratorResult first = await service.ExecuteWithTraceAsync(
            "legacy-wf", new LegacyContext { Amount = 25 }, initialFacts: null, options);
        OrchestratorResult replay = await service.ExecuteWithTraceAsync(
            "legacy-wf", new LegacyContext { Amount = 999 }, initialFacts: null, options);

        first.WasReplayed.Should().BeFalse();
        replay.WasReplayed.Should().BeTrue();
        replay.Trace!.TraceId.Should().Be(first.Trace!.TraceId);
        replay.Facts.Get<int>("CheckAmount").Should().Be(50);

        OrchestratorResult limited = await service.ExecuteWithTraceAsync(
            "legacy-wf", new LegacyContext { Amount = 25 }, initialFacts: null,
            new DecisionExecutionOptions
            {
                IdempotencyKey = "legacy-limited",
                Limits = new RuleExecutionLimits { MaxSteps = 2 }
            });
        limited.IsSuccess.Should().BeFalse();
        limited.Trace!.Root.Outcome.Should().Be(TraceOutcome.Error);
        limited.Trace.Root.Metadata[IdempotentDecisionExecution.ErrorKindMetadataKey]
            .Should().Be(IdempotentDecisionExecution.LimitExceededErrorKind);
        limited.Trace.Root.Children.Should().OnlyContain(n => n.Outcome == TraceOutcome.Skipped);

        OrchestratorResult retry = await service.ExecuteWithTraceAsync(
            "legacy-wf", new LegacyContext { Amount = 25 }, initialFacts: null,
            new DecisionExecutionOptions { IdempotencyKey = "legacy-limited" });
        retry.IsSuccess.Should().BeTrue();
        retry.WasReplayed.Should().BeFalse();
    }

    [Fact]
    public async Task WorkflowExecutor_Unified_LegacyReplayViaDecisionExecutorApi()
    {
        RulesEngineService service = CreateWorkflowService("legacy-wf", LegacyJson);
        IDecisionExecutor<LegacyContext> executor =
            new RulesEngineDecisionExecutor<LegacyContext>(service, "legacy-wf");
        DecisionExecutionOptions options = new() { IdempotencyKey = "legacy-exec-1" };

        DecisionExecutionResult first = await executor.ExecuteAsync(new LegacyContext { Amount = 25 }, options);
        DecisionExecutionResult replay = await executor.ExecuteAsync(new LegacyContext { Amount = 25 }, options);

        first.IsSuccess.Should().BeTrue();
        first.Trace.FindByCode("CheckAmount")!.Outcome.Should().Be(TraceOutcome.Applied);
        replay.WasReplayed.Should().BeTrue();
        replay.Trace.TraceId.Should().Be(first.Trace.TraceId);
    }
}
