using Muonroi.RuleEngine.Abstractions.Telemetry;

namespace Muonroi.RuleEngine.Abstractions.Tests;

public class RuleEngineTelemetryTests
{
    [Fact]
    public void RuleEngineTelemetry_ExposesExpectedSourcesAndInstruments()
    {
        Assert.Equal("Muonroi.RuleEngine", RuleEngineTelemetry.ActivitySource.Name);
        Assert.Equal("Muonroi.RuleEngine", RuleEngineTelemetry.Meter.Name);
        Assert.Equal("rules.matched", RuleEngineTelemetry.RulesMatched.Name);
        Assert.Equal("rules.fired", RuleEngineTelemetry.RulesFired.Name);
        Assert.Equal("rule.eval.duration", RuleEngineTelemetry.RuleEvalDuration.Name);
        Assert.Equal("ms", RuleEngineTelemetry.RuleEvalDuration.Unit);
        Assert.Equal("rule_execution_result", RuleEngineTelemetry.RuleExecutionResult.Name);
        Assert.Equal("rule_eval_duration_ms", RuleEngineTelemetry.RuleExecutionDurationMs.Name);
        Assert.Equal("ms", RuleEngineTelemetry.RuleExecutionDurationMs.Unit);
    }

    [Fact]
    public void RuleEngineTelemetryDescriptor_ReturnsExpectedNames()
    {
        var descriptor = new RuleEngineTelemetryDescriptor();

        Assert.Equal(["Muonroi.RuleEngine"], descriptor.ActivitySourceNames);
        Assert.Equal(["Muonroi.RuleEngine"], descriptor.MeterNames);
    }
}
