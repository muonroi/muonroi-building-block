using Muonroi.RuleEngine.Abstractions.Exceptions;

namespace Muonroi.RuleEngine.Abstractions.Tests;

public class RuleInterfacesAndResultsTests
{
    private sealed class MinimalRule : IRule<string>
    {
        public string Code => "MINIMAL_RULE";
    }

    private sealed class TestFactBagAwareRule : MFactBagAwareRule<string>
    {
        public override string Code => "AWARE_RULE";

        public string? ReadValue(string path) => ReadFact<string>(path);
        public void WriteValue(string path, string value) => WriteFact(path, value);
        public bool CheckNodePassed(string nodeId) => NodePassed(nodeId);
        public bool CheckNodeExecuted(string nodeId) => NodeExecuted(nodeId);
        public int? ReadNodeResult(string nodeId) => NodeResult<int?>(nodeId);

        protected override Task<RuleResult> EvaluateCoreAsync(string ctx, CancellationToken ct)
        {
            string? upstream = ReadFact<string>("upstream.value");
            WriteFact("downstream.value", $"{ctx}:{upstream}");
            return Task.FromResult(RuleResult.Passed());
        }
    }

    [Fact]
    public async Task IRule_DefaultInterfaceMembers_ReturnExpectedDefaults()
    {
        IRule<string> rule = new MinimalRule();
        var facts = new FactBag();

        Assert.Equal("MINIMAL_RULE", rule.Code);
        Assert.Equal(0, rule.Order);
        Assert.Empty(rule.DependsOn);
        Assert.Equal(HookPoint.BeforeRule, rule.HookPoint);
        Assert.Equal(RuleType.Validation, rule.Type);
        Assert.Equal(nameof(MinimalRule), rule.Name);
        Assert.Empty(rule.Dependencies);

        RuleResult evalResult = await rule.EvaluateAsync("ctx", facts, CancellationToken.None);
        Assert.True(evalResult.IsSuccess);
        Assert.Empty(evalResult.Errors);

        Task execTask = rule.ExecuteAsync("ctx", CancellationToken.None);
        await execTask;
        Assert.True(execTask.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task MFactBagAwareRule_DefaultsAndHelpers_WorkAsExpected()
    {
        var rule = new TestFactBagAwareRule();

        Assert.Equal("AWARE_RULE", rule.Code);
        Assert.Equal(0, rule.Order);
        Assert.Empty(rule.DependsOn);
        Assert.Equal(HookPoint.BeforeRule, rule.HookPoint);
        Assert.Equal(RuleType.Validation, rule.Type);
        Assert.Equal(nameof(TestFactBagAwareRule), rule.Name);
        Assert.Empty(rule.Dependencies);

        // Before EvaluateAsync, default Facts bag is initialized and empty
        Assert.Null(rule.ReadValue("missing"));
        Assert.False(rule.CheckNodePassed("n1"));
        Assert.False(rule.CheckNodeExecuted("n1"));
        Assert.Null(rule.ReadNodeResult("n1"));

        var facts = new FactBag();
        facts.Set("upstream.value", "ok");
        facts.Set("__graph.node.n1.passed", true);
        facts.Set("__graph.node.n1.executed", true);
        facts.Set("__graph.node.n1.result", 99);
        facts.Set("__graph.node.n2.passed", false);
        facts.Set("__graph.node.n2.executed", false);

        RuleResult result = await rule.EvaluateAsync("order", facts, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("order:ok", facts.Get<string>("downstream.value"));
        Assert.Equal("ok", rule.ReadValue("upstream.value"));
        rule.WriteValue("extra", "val");
        Assert.Equal("val", facts.Get<string>("extra"));

        Assert.True(rule.CheckNodePassed("n1"));
        Assert.True(rule.CheckNodeExecuted("n1"));
        Assert.Equal(99, rule.ReadNodeResult("n1"));

        Assert.False(rule.CheckNodePassed("n2"));
        Assert.False(rule.CheckNodeExecuted("n2"));
        Assert.Null(rule.ReadNodeResult("n2"));

        Task execTask = rule.ExecuteAsync("order", CancellationToken.None);
        await execTask;
        Assert.True(execTask.IsCompletedSuccessfully);
    }

    [Fact]
    public void RuleResult_FactoryMethods_CreateExpectedInstances()
    {
        RuleResult passed = RuleResult.Passed();
        Assert.True(passed.IsSuccess);
        Assert.Empty(passed.Errors);

        RuleResult success = RuleResult.Success();
        Assert.True(success.IsSuccess);
        Assert.Empty(success.Errors);

        RuleResult failure = RuleResult.Failure("err1", "err2");
        Assert.False(failure.IsSuccess);
        Assert.Equal(["err1", "err2"], failure.Errors);

        RuleResult emptyFailure = RuleResult.Failure();
        Assert.False(emptyFailure.IsSuccess);
        Assert.Empty(emptyFailure.Errors);
    }

    [Fact]
    public void RuleEngineAmbiguousCodeException_SetsMessageAndErrorCode()
    {
        var ex = new RuleEngineAmbiguousCodeException("Duplicate code RULE_1");

        Assert.Equal("Duplicate code RULE_1", ex.Message);
        Assert.Equal("CONFIGURATION_ERROR", ex.ErrorCode);
        Assert.Equal("RuleEngine:AmbiguousCode", ex.Details["ConfigKey"]);
    }
}
