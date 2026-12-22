using Microsoft.Extensions.Options;
using Muonroi.RuleEngine.Abstractions.Execution;
using Muonroi.RuleEngine.Abstractions.Exceptions;

namespace Muonroi.RuleEngine.Core.Tests;

/// <summary>
/// Integration seams between the DecisionTrace explanation tree and the
/// idempotency / resource-limit guard on the orchestrator: the traced path
/// runs through the same guard as plain execution.
/// </summary>
public sealed class TraceLimitsIdempotencyIntegrationTests
{
    public sealed class Ctx;

    private sealed class CountingRule(string code, int order) : IRule<Ctx>
    {
        public int Evaluations;
        public string Code { get; } = code;
        public int Order { get; } = order;

        public Task<RuleResult> EvaluateAsync(Ctx context, FactBag facts, CancellationToken ct)
        {
            Interlocked.Increment(ref Evaluations);
            facts.Set(Code, true);
            return Task.FromResult(RuleResult.Applied());
        }
    }

    [Fact]
    public async Task ExecuteWithTraceAsync_ConfiguredStepLimit_ThrowsLikePlainExecution()
    {
        CountingRule[] rules = [new("R1", 1), new("R2", 2), new("R3", 3)];
        RuleOrchestrator<Ctx> orchestrator = new(
            rules, [],
            engineOptions: Options.Create(new MRuleEngineOptions
            {
                ExecutionLimits = new RuleExecutionLimits { MaxSteps = 1 }
            }));

        Func<Task> traced = () => orchestrator.ExecuteWithTraceAsync(new Ctx(), ExecutionMode.AllOrNothing);
        Func<Task> plain = () => orchestrator.ExecuteWithResultAsync(new Ctx());

        await traced.Should().ThrowAsync<RuleExecutionLimitExceededException>();
        await plain.Should().ThrowAsync<RuleExecutionLimitExceededException>();
    }

    [Fact]
    public async Task ExecuteWithTraceAsync_WithinLimits_TracePopulatedAndFactsApplied()
    {
        CountingRule rule = new("R1", 1);
        RuleOrchestrator<Ctx> orchestrator = new([rule], []);

        OrchestratorResult result =
            await orchestrator.ExecuteWithTraceAsync(new Ctx(), ExecutionMode.AllOrNothing);

        result.IsSuccess.Should().BeTrue();
        result.Trace.Should().NotBeNull();
        result.Trace!.FindByCode("R1")!.Outcome.Should().Be(TraceOutcome.Applied);
        rule.Evaluations.Should().Be(1);
    }

    [Fact]
    public async Task ExecuteWithResultAsync_IdempotentReplay_DoesNotRerunAndCarriesNoTrace()
    {
        CountingRule rule = new("R1", 1);
        RuleOrchestrator<Ctx> orchestrator = new([rule], []);
        RuleExecutionRequest request = new() { IdempotencyKey = "trace-seam-1" };

        OrchestratorResult first =
            await orchestrator.ExecuteWithResultAsync(new Ctx(), ExecutionMode.AllOrNothing, request);
        OrchestratorResult replay =
            await orchestrator.ExecuteWithResultAsync(new Ctx(), ExecutionMode.AllOrNothing, request);

        rule.Evaluations.Should().Be(1);
        first.Trace.Should().BeNull();
        replay.Trace.Should().BeNull();
        replay.Facts.Get<bool>("R1").Should().BeTrue();
    }
}
