using FluentAssertions;

namespace Muonroi.RuleEngine.NRules.Tests;

public class NRulesEngineTests
{
    public sealed class Order
    {
        public int Amount { get; set; }
        public int Discount { get; private set; }

        public void SetDiscount(int value)
        {
            Discount = value;
        }
    }

    public sealed class PlainFact
    {
        public bool Triggered { get; private set; }

        public void MarkTriggered()
        {
            Triggered = true;
        }
    }

    [Rule("DiscountRule", "1.0")]
    public sealed class DiscountRuleV1 : Rule
    {
        public override void Define()
        {
            Order order = null!;
            When()
                .Match(() => order, o => o.Amount > 100);
            Then()
                .Do(ctx => order.SetDiscount(10));
        }
    }

    [Rule("DiscountRule", "2.0")]
    public sealed class DiscountRuleV2 : Rule
    {
        public override void Define()
        {
            Order order = null!;
            When()
                .Match(() => order, o => o.Amount > 100);
            Then()
                .Do(ctx => order.SetDiscount(20));
        }
    }

    [Name("PlainTestRule")]
    public sealed class PlainTestRule : Rule
    {
        public override void Define()
        {
            PlainFact fact = null!;
            When()
                .Match(() => fact, f => !f.Triggered);
            Then()
                .Do(ctx => fact.MarkTriggered());
        }
    }

    [Rule("ThrowingTestRule", "1.0")]
    public sealed class ThrowingTestRule : Rule
    {
        public override void Define()
        {
            Dictionary<string, object?> fact = null!;
            When()
                .Match(() => fact, f => f.ContainsKey("__throw_for_test__"));
            Then()
                .Do(ctx => ThrowSimulatedFailure());
        }

        private static void ThrowSimulatedFailure()
        {
            throw new InvalidOperationException("Simulated rule failure");
        }
    }

    [Fact]
    public void Fire_UsesConfiguredVersion()
    {
        RuleOptions options = new();
        options.Rules["DiscountRule"] = new RuleConfig { Version = "2.0" };
        NRulesEngine engine = new([typeof(DiscountRuleV1).Assembly], Options.Create(options));
        Order order = new()
        {
            Amount = 200
        };
        engine.Fire(order);
        Assert.Equal(20, order.Discount);
    }

    [Fact]
    public void Fire_SkipsDisabledRule()
    {
        RuleOptions options = new();
        options.Rules["DiscountRule"] = new RuleConfig { Enabled = false };
        NRulesEngine engine = new([typeof(DiscountRuleV1).Assembly], Options.Create(options));
        Order order = new()
        {
            Amount = 200
        };

        engine.Fire(order);

        order.Discount.Should().Be(0);
    }

    [Fact]
    public void Fire_RuleWithoutAttribute_EnabledWithNullVersion_FiresRule()
    {
        RuleOptions options = new();
        options.Rules["DiscountRule"] = new RuleConfig { Enabled = false };
        options.Rules["PlainTestRule"] = new RuleConfig { Enabled = true, Version = null };
        NRulesEngine engine = new([typeof(PlainTestRule).Assembly], Options.Create(options));
        PlainFact fact = new();

        engine.Fire(fact);

        fact.Triggered.Should().BeTrue();
    }

    [Fact]
    public void Fire_RuleWithoutAttribute_WithConfiguredVersion_StillFires()
    {
        RuleOptions options = new();
        options.Rules["DiscountRule"] = new RuleConfig { Enabled = false };
        options.Rules["PlainTestRule"] = new RuleConfig { Enabled = true, Version = "9.9" };
        NRulesEngine engine = new([typeof(PlainTestRule).Assembly], Options.Create(options));
        PlainFact fact = new();

        engine.Fire(fact);

        fact.Triggered.Should().BeTrue();
    }

    [Fact]
    public void Fire_RuleWithoutAttribute_DisabledByName_DoesNotFire()
    {
        RuleOptions options = new();
        options.Rules["DiscountRule"] = new RuleConfig { Enabled = false };
        options.Rules["PlainTestRule"] = new RuleConfig { Enabled = false };
        NRulesEngine engine = new([typeof(PlainTestRule).Assembly], Options.Create(options));
        PlainFact fact = new();

        engine.Fire(fact);

        fact.Triggered.Should().BeFalse();
    }

    [Fact]
    public void Fire_WithEmptyFacts_DoesNotThrow()
    {
        RuleOptions options = new();
        options.Rules["DiscountRule"] = new RuleConfig { Version = "1.0" };
        NRulesEngine engine = new([typeof(DiscountRuleV1).Assembly], Options.Create(options));

        Action act = () => engine.Fire();

        act.Should().NotThrow();
    }

    [Fact]
    public void Constructor_WithEmptyAssemblies_CreatesEngine()
    {
        NRulesEngine engine = new([], Options.Create(new RuleOptions()));

        Action act = () => engine.Fire(new Order { Amount = 500 });

        act.Should().NotThrow();
    }

    [Fact]
    public void Constructor_ThrowsOnConflictingRules()
    {
        RuleOptions options = new(); // no version specified -> both rules enabled
        MInternalException ex = Assert.Throws<MInternalException>(() =>
            new NRulesEngine([typeof(DiscountRuleV1).Assembly], Options.Create(options)));
        ex.Message.Should().Contain("DiscountRule");
    }

    [Fact]
    public void RuleAttribute_And_RuleOptions_ExposeExpectedDefaults()
    {
        RuleAttribute attr = new("SampleRule", "3.1");
        attr.Name.Should().Be("SampleRule");
        attr.Version.Should().Be("3.1");

        RuleOptions options = new();
        RuleConfig config = new();
        config.Enabled.Should().BeTrue();
        config.Version.Should().BeNull();

        options.Rules["SampleRule"] = config;
        options.Rules.ContainsKey("samplerule").Should().BeTrue();
    }
}