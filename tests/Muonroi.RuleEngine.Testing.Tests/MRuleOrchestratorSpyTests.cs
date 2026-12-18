using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Logging.Abstractions;
using Muonroi.RuleEngine.Abstractions;
using Muonroi.RuleEngine.Core;
using NSubstitute;

namespace Muonroi.RuleEngine.Testing.Tests;

public class MRuleOrchestratorSpyTests
{
    private sealed class FirstRule : IRule<string>
    {
        public string Code => "SPY_001";
        public int Order => 1;

        public Task<RuleResult> EvaluateAsync(string ctx, FactBag facts, CancellationToken ct)
        {
            facts["step1"] = ctx;
            facts["counter"] = 1;
            return Task.FromResult(RuleResult.Passed());
        }
    }

    private sealed class SecondRule : IRule<string>
    {
        public string Code => "SPY_002";
        public int Order => 2;
        public IReadOnlyList<string> DependsOn => ["SPY_001"];

        public Task<RuleResult> EvaluateAsync(string ctx, FactBag facts, CancellationToken ct)
        {
            facts["counter"] = 2;
            facts["step2"] = "done";
            return Task.FromResult(RuleResult.Passed());
        }
    }

    private sealed class FailingSpyRule : IRule<string>
    {
        public string Code => "SPY_FAIL";
        public int Order => 1;

        public Task<RuleResult> EvaluateAsync(string ctx, FactBag facts, CancellationToken ct)
        {
            facts["attempted"] = true;
            return Task.FromResult(RuleResult.Failure("Validation failed."));
        }
    }

    private sealed class RecordingHook : IHookHandler<string>
    {
        public List<(HookPoint Point, string RuleCode)> Calls { get; } = [];

        public Task HandleAsync(
            HookPoint point,
            IRule<string> rule,
            RuleResult result,
            FactBag facts,
            string context,
            TimeSpan? duration = null,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((point, rule.Code));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ExecuteAsync_WithMultipleRules_CapturesExecutionOrderChangesAndSnapshots()
    {
        MRuleOrchestratorSpy<string> spy = new([new SecondRule(), new FirstRule()]);

        FactBag facts = await spy.ExecuteAsync("hello");

        spy.BeforeSnapshot.Should().BeEmpty();
        spy.AfterSnapshot.Should().ContainKey("step1").WhoseValue.Should().Be("hello");
        spy.AfterSnapshot.Should().ContainKey("counter").WhoseValue.Should().Be(2);
        spy.AfterSnapshot.Should().ContainKey("step2").WhoseValue.Should().Be("done");
        facts.MShould()
            .Contain("step1", "hello")
            .Contain("counter", 2)
            .Contain("step2", "done");

        spy.ExecutionRecords.Should().HaveCount(2);

        MRuleExecutionRecord first = spy.ExecutionRecords[0];
        first.RuleCode.Should().Be("SPY_001");
        first.IsSuccess.Should().BeTrue();
        first.Duration.Should().BeGreaterThanOrEqualTo(TimeSpan.Zero);
        first.Changes.Should().ContainKey("step1");
        first.Changes["step1"].Should().Be((null, "hello"));
        first.Changes["counter"].Should().Be((null, 1));

        MRuleExecutionRecord second = spy.ExecutionRecords[1];
        second.RuleCode.Should().Be("SPY_002");
        second.IsSuccess.Should().BeTrue();
        second.Duration.Should().BeGreaterThanOrEqualTo(TimeSpan.Zero);
        second.Changes["counter"].Should().Be((1, 2));
        second.Changes["step2"].Should().Be((null, "done"));
    }

    [Fact]
    public async Task ExecuteAsync_WithExplicitHooksAndLogger_InvokesHooksAndLogs()
    {
        RecordingHook hook = new();
        IMLog<RuleOrchestrator<string>> logger = Substitute.For<IMLog<RuleOrchestrator<string>>>();
        MRuleOrchestratorSpy<string> spy = new([new FirstRule()], hooks: [hook], logger: logger);

        await spy.ExecuteAsync("payload");

        hook.Calls.Should().Contain((HookPoint.BeforeRule, "SPY_001"));
        hook.Calls.Should().Contain((HookPoint.AfterRule, "SPY_001"));
        spy.ExecutionRecords.Should().ContainSingle(r => r.RuleCode == "SPY_001" && r.IsSuccess);
    }

    [Fact]
    public async Task ExecuteAsync_WhenRuleFails_RecordsFailedExecutionAndThrowsMInternalException()
    {
        RecordingHook hook = new();
        MRuleOrchestratorSpy<string> spy = new([new FailingSpyRule()], hooks: [hook]);

        Func<Task> act = () => spy.ExecuteAsync("bad");

        await act.Should().ThrowAsync<MInternalException>()
            .WithMessage("*Validation failed.*");

        spy.ExecutionRecords.Should().ContainSingle();
        spy.ExecutionRecords[0].RuleCode.Should().Be("SPY_FAIL");
        spy.ExecutionRecords[0].IsSuccess.Should().BeFalse();
        spy.ExecutionRecords[0].Changes.Should().ContainKey("attempted");
        hook.Calls.Should().Contain((HookPoint.Error, "SPY_FAIL"));
    }
}
