using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.RuleEngine.Abstractions;

namespace Muonroi.RuleEngine.Testing.Tests;

public class MRuleTestBuilderTests
{
    private sealed class OrderContext
    {
        public decimal Amount { get; set; }
        public string CustomerTier { get; set; } = "standard";
        public bool Executed { get; set; }
        public List<string> Trail { get; } = [];
    }

    private interface IDiscountCalculator
    {
        decimal GetRate(string tier);
    }

    private sealed class StubDiscountCalculator(decimal rate) : IDiscountCalculator
    {
        public decimal GetRate(string tier) => rate;
    }

    private sealed class PassingRule : IRule<OrderContext>
    {
        public string Code => "ORD_PASS";
        public int Order => 1;

        public Task<RuleResult> EvaluateAsync(OrderContext ctx, FactBag facts, CancellationToken ct)
        {
            facts["evaluated"] = true;
            facts["seen_amount"] = ctx.Amount;
            return Task.FromResult(RuleResult.Passed());
        }

        public Task ExecuteAsync(OrderContext context, CancellationToken cancellationToken = default)
        {
            context.Executed = true;
            context.Trail.Add(Code);
            return Task.CompletedTask;
        }
    }

    private sealed class FailingRule : IRule<OrderContext>
    {
        public string Code => "ORD_FAIL";
        public int Order => 2;

        public Task<RuleResult> EvaluateAsync(OrderContext ctx, FactBag facts, CancellationToken ct)
        {
            facts["failed_checked"] = true;
            return Task.FromResult(RuleResult.Failure("Amount is invalid."));
        }

        public Task ExecuteAsync(OrderContext context, CancellationToken cancellationToken = default)
        {
            context.Executed = true;
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingRule : IRule<OrderContext>
    {
        public string Code => "ORD_THROW";

        public Task<RuleResult> EvaluateAsync(OrderContext ctx, FactBag facts, CancellationToken ct)
        {
            throw new InvalidOperationException("Boom during evaluation");
        }
    }

    private sealed class DiscountRule(IDiscountCalculator calculator) : IRule<OrderContext>
    {
        public string Code => "ORD_DISCOUNT";
        public int Order => 2;
        public IReadOnlyList<string> DependsOn => ["ORD_PASS"];

        public Task<RuleResult> EvaluateAsync(OrderContext ctx, FactBag facts, CancellationToken ct)
        {
            decimal rate = calculator.GetRate(ctx.CustomerTier);
            facts["discount_rate"] = rate;
            return Task.FromResult(RuleResult.Passed());
        }

        public Task ExecuteAsync(OrderContext context, CancellationToken cancellationToken = default)
        {
            context.Trail.Add(Code);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ForRuleGeneric_WhenRulePasses_EvaluatesExecutesAndReturnsSuccess()
    {
        OrderContext context = new() { Amount = 150m };

        MRuleTestResult result = await MRuleTestBuilder<OrderContext>
            .ForRule<PassingRule>()
            .WithContext(context)
            .WithFact("seed", "initial")
            .ExecuteAsync();

        result.IsSuccess.Should().BeTrue();
        result.Exception.Should().BeNull();
        result.RuleResult.Should().NotBeNull();
        result.RuleResult!.IsSuccess.Should().BeTrue();
        result.ExecutedRuleCodes.Should().ContainSingle().Which.Should().Be("ORD_PASS");
        context.Executed.Should().BeTrue();
        result.Facts.MShould()
            .Contain("seed", "initial")
            .Contain("evaluated", true)
            .Contain("seen_amount", 150m);
    }

    [Fact]
    public async Task ForRuleGeneric_WhenRuleFails_SkipsExecuteAndReturnsFailure()
    {
        OrderContext context = new() { Amount = -1m };

        MRuleTestResult result = await MRuleTestBuilder<OrderContext>
            .ForRule<FailingRule>()
            .WithContext(context)
            .ExecuteAsync();

        result.IsSuccess.Should().BeFalse();
        result.Exception.Should().BeNull();
        result.RuleResult.Should().NotBeNull();
        result.RuleResult!.IsSuccess.Should().BeFalse();
        result.RuleResult.Errors.Should().ContainSingle("Amount is invalid.");
        result.ExecutedRuleCodes.Should().ContainSingle().Which.Should().Be("ORD_FAIL");
        context.Executed.Should().BeFalse();
        result.Facts.MShould().Contain("failed_checked", true);
    }

    [Fact]
    public async Task ForRuleGeneric_WithContextActionAndService_ResolvesServiceAndMutatesContext()
    {
        MRuleTestResult result = await MRuleTestBuilder<OrderContext>
            .ForRule<DiscountRule>()
            .WithContext(ctx =>
            {
                ctx.Amount = 200m;
                ctx.CustomerTier = "vip";
            })
            .WithService<IDiscountCalculator>(new StubDiscountCalculator(0.25m))
            .ExecuteAsync();

        result.IsSuccess.Should().BeTrue();
        result.ExecutedRuleCodes.Should().ContainSingle().Which.Should().Be("ORD_DISCOUNT");
        result.Facts.MShould().Contain("discount_rate", 0.25m);
    }

    [Fact]
    public async Task ForRuleGeneric_WhenRuleThrows_CatchesExceptionAndReturnsSeededFacts()
    {
        MRuleTestResult result = await MRuleTestBuilder<OrderContext>
            .ForRule<ThrowingRule>()
            .WithFact("origin", "test")
            .ExecuteAsync();

        result.IsSuccess.Should().BeFalse();
        result.Exception.Should().BeOfType<InvalidOperationException>()
            .Which.Message.Should().Be("Boom during evaluation");
        result.RuleResult.Should().BeNull();
        result.ExecutedRuleCodes.Should().BeEmpty();
        result.Facts.MShould().Contain("origin", "test");
    }

    [Fact]
    public async Task ForRuleInstance_WhenRulePasses_EvaluatesAndExecutes()
    {
        OrderContext context = new() { Amount = 99m };
        PassingRule rule = new();

        MRuleTestResult result = await MRuleTestBuilder<OrderContext>
            .ForRule(rule)
            .WithContext(context)
            .WithFact("source", "instance")
            .ExecuteAsync();

        result.IsSuccess.Should().BeTrue();
        result.Exception.Should().BeNull();
        result.RuleResult!.IsSuccess.Should().BeTrue();
        result.ExecutedRuleCodes.Should().ContainSingle().Which.Should().Be("ORD_PASS");
        context.Executed.Should().BeTrue();
        result.Facts.MShould()
            .Contain("source", "instance")
            .Contain("evaluated", true)
            .Contain("seen_amount", 99m);
    }

    [Fact]
    public async Task ForRuleInstance_WhenRuleFails_SkipsExecuteAndReturnsFailure()
    {
        OrderContext context = new();
        FailingRule rule = new();

        MRuleTestResult result = await MRuleTestBuilder<OrderContext>
            .ForRule(rule)
            .WithContext(context)
            .ExecuteAsync();

        result.IsSuccess.Should().BeFalse();
        result.RuleResult!.IsSuccess.Should().BeFalse();
        result.ExecutedRuleCodes.Should().ContainSingle().Which.Should().Be("ORD_FAIL");
        context.Executed.Should().BeFalse();
    }

    [Fact]
    public async Task ForRuleInstance_WhenRuleThrows_CatchesExceptionAndReturnsFailedResult()
    {
        ThrowingRule rule = new();

        MRuleTestResult result = await MRuleTestBuilder<OrderContext>
            .ForRule(rule)
            .WithFact("k", "v")
            .ExecuteAsync();

        result.IsSuccess.Should().BeFalse();
        result.Exception.Should().BeOfType<InvalidOperationException>();
        result.Facts.MShould().Contain("k", "v");
    }

    [Fact]
    public async Task ForOrchestrator_WhenRulesPass_ExecutesInDependencyOrderAndRecordsCodes()
    {
        OrderContext context = new() { Amount = 500m, CustomerTier = "gold" };

        MRuleTestResult result = await MRuleTestBuilder<OrderContext>
            .ForOrchestrator(cfg =>
            {
                cfg.AddRule<DiscountRule>();
                cfg.AddRule<PassingRule>();
            })
            .WithContext(context)
            .WithService<IDiscountCalculator>(new StubDiscountCalculator(0.15m))
            .ExecuteAsync();

        result.IsSuccess.Should().BeTrue();
        result.Exception.Should().BeNull();
        result.ExecutedRuleCodes.Should().Equal("ORD_PASS", "ORD_DISCOUNT");
        context.Trail.Should().Equal("ORD_PASS", "ORD_DISCOUNT");
        result.Facts.MShould()
            .Contain("evaluated", true)
            .Contain("discount_rate", 0.15m);
    }

    [Fact]
    public async Task ForOrchestrator_WhenRuleFails_CatchesOrchestratorExceptionAndReturnsFailedResult()
    {
        MRuleTestResult result = await MRuleTestBuilder<OrderContext>
            .ForOrchestrator(cfg =>
            {
                cfg.AddRule<PassingRule>();
                cfg.AddRule<FailingRule>();
            })
            .WithContext(ctx => ctx.Amount = 10m)
            .WithFact("seedKey", 123)
            .ExecuteAsync();

        result.IsSuccess.Should().BeFalse();
        result.Exception.Should().BeOfType<MInternalException>();
        result.ExecutedRuleCodes.Should().Contain("ORD_PASS");
        result.ExecutedRuleCodes.Should().Contain("ORD_FAIL");
        result.Facts.MShould().Contain("seedKey", 123);
    }
}
