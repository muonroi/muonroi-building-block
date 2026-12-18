using Muonroi.RuleEngine.Abstractions;

namespace Muonroi.RuleEngine.Testing.Tests;

public class MRuleRecordsTests
{
    [Fact]
    public void MRuleExecutionRecord_ExposesAllPropertiesAndValueEquality()
    {
        Dictionary<string, (object? OldValue, object? NewValue)> changes = new()
        {
            ["flag"] = (false, true)
        };
        TimeSpan duration = TimeSpan.FromMilliseconds(12);

        MRuleExecutionRecord record1 = new("R1", true, duration, changes);
        MRuleExecutionRecord record2 = new("R1", true, duration, changes);

        record1.RuleCode.Should().Be("R1");
        record1.IsSuccess.Should().BeTrue();
        record1.Duration.Should().Be(duration);
        record1.Changes.Should().BeSameAs(changes);
        record1.Should().Be(record2);
    }

    [Fact]
    public void MRuleTestResult_DefaultsAndExplicitProperties_WorkAsExpected()
    {
        FactBag facts = new();
        facts["a"] = 1;

        MRuleTestResult minimal = new(true, facts);
        minimal.IsSuccess.Should().BeTrue();
        Assert.Same(facts, minimal.Facts);
        minimal.RuleResult.Should().BeNull();
        minimal.Exception.Should().BeNull();
        minimal.ExecutedRuleCodes.Should().BeNull();

        RuleResult ruleResult = RuleResult.Failure("err");
        InvalidOperationException ex = new("boom");
        string[] codes = ["R1", "R2"];

        MRuleTestResult full = new(false, facts, ruleResult, ex, codes);
        full.IsSuccess.Should().BeFalse();
        Assert.Same(facts, full.Facts);
        full.RuleResult.Should().BeSameAs(ruleResult);
        full.Exception.Should().BeSameAs(ex);
        full.ExecutedRuleCodes.Should().BeSameAs(codes);
    }
}
