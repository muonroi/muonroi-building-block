using Muonroi.RuleEngine.Abstractions.Execution;

namespace Muonroi.RuleEngine.Core.Tests;

/// <summary>
/// Unified idempotency + trace API on the Core orchestrator: one call with an
/// idempotency key and limits returns facts plus the explanation trace;
/// replays return the same trace without re-running, concurrent duplicates
/// execute once, copies are isolated, and error/timeout results carry an
/// error trace and are not cached.
/// </summary>
public sealed class UnifiedIdempotentTraceTests
{
    public sealed class Ctx
    {
        public string? TenantId { get; init; }
    }

    private sealed class CountingRule(string code, int order, Action<FactBag>? apply = null) : IRule<Ctx>
    {
        public int Executions;
        public string Code { get; } = code;
        public int Order { get; } = order;
        public string Name { get; } = code;

        public Task<RuleResult> EvaluateAsync(Ctx context, FactBag facts, CancellationToken ct)
        {
            Interlocked.Increment(ref Executions);
            apply?.Invoke(facts);
            return Task.FromResult(RuleResult.Applied($"{Code} applied."));
        }

        public Task ExecuteAsync(Ctx context, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class DelegateAsyncRule(
        string code, int order, Func<FactBag, CancellationToken, Task<RuleResult>> evaluate) : IRule<Ctx>
    {
        public int Executions;
        public string Code { get; } = code;
        public int Order { get; } = order;
        public string Name { get; } = code;

        public async Task<RuleResult> EvaluateAsync(Ctx context, FactBag facts, CancellationToken ct)
        {
            Interlocked.Increment(ref Executions);
            return await evaluate(facts, ct);
        }

        public Task ExecuteAsync(Ctx context, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    [Fact]
    public async Task Unified_SameKey_ReplaysSameTraceWithoutRerunning_AndIsolatesCopies()
    {
        CountingRule rule = new("price", 1, facts => facts.Set("finalPrice", 900d));
        RuleOrchestrator<Ctx> orchestrator = new([rule], []);
        DecisionExecutionOptions options = new() { IdempotencyKey = "order-1" };

        DecisionExecutionResult first = await orchestrator.ExecuteAsync(new Ctx(), options);
        first.WasReplayed.Should().BeFalse();
        first.IdempotencyKey.Should().Be("order-1");
        first.IsSuccess.Should().BeTrue();
        first.Trace.FindByCode("price")!.Outcome.Should().Be(TraceOutcome.Applied);

        // Mutating the first copy must not leak into the stored snapshot.
        first.Facts.Set("finalPrice", 1d);
        ((Dictionary<string, string>)first.Trace.Root.Metadata)["injected"] = "x";

        DecisionExecutionResult replay = await orchestrator.ExecuteAsync(new Ctx(), options);
        replay.WasReplayed.Should().BeTrue();
        replay.Trace.TraceId.Should().Be(first.Trace.TraceId);
        replay.Facts.Get<double>("finalPrice").Should().Be(900d);
        replay.Trace.Root.Children.Should().ContainSingle();
        replay.Trace.Root.Metadata.Should().NotContainKey("injected");
        rule.Executions.Should().Be(1);

        DecisionExecutionResult otherKey = await orchestrator.ExecuteAsync(
            new Ctx(), new DecisionExecutionOptions { IdempotencyKey = "order-2" });
        otherKey.WasReplayed.Should().BeFalse();
        otherKey.Trace.TraceId.Should().NotBe(first.Trace.TraceId);
        rule.Executions.Should().Be(2);
    }

    [Fact]
    public async Task Unified_ConcurrentSameKey_ExecutesExactlyOnce()
    {
        DelegateAsyncRule rule = new("slow", 1, async (facts, ct) =>
        {
            await Task.Delay(100, ct);
            facts.Set("done", true);
            return RuleResult.Applied();
        });
        RuleOrchestrator<Ctx> orchestrator = new([rule], []);
        DecisionExecutionOptions options = new() { IdempotencyKey = "burst" };

        DecisionExecutionResult[] results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => orchestrator.ExecuteAsync(new Ctx(), options)));

        rule.Executions.Should().Be(1);
        results.Count(r => !r.WasReplayed).Should().Be(1);
        results.Select(r => r.Trace.TraceId).Distinct().Should().ContainSingle();
        results.Should().OnlyContain(r => r.IsSuccess && r.Facts.Get<bool>("done"));
    }

    [Fact]
    public async Task Unified_RequestOverload_SharesScopeWithDecisionExecutorApi()
    {
        CountingRule rule = new("price", 1, facts => facts.Set("finalPrice", 900d));
        RuleOrchestrator<Ctx> orchestrator = new([rule], []);

        OrchestratorResult first = await orchestrator.ExecuteWithTraceAsync(
            new Ctx(), new RuleExecutionRequest { IdempotencyKey = "shared-1" });
        first.WasReplayed.Should().BeFalse();
        first.Trace.Should().NotBeNull();

        DecisionExecutionResult replay = await orchestrator.ExecuteAsync(
            new Ctx(), new DecisionExecutionOptions { IdempotencyKey = "shared-1" });
        replay.WasReplayed.Should().BeTrue();
        replay.Trace.TraceId.Should().Be(first.Trace!.TraceId);
        rule.Executions.Should().Be(1);
    }

    [Fact]
    public async Task Unified_StepLimit_ReturnsErrorTrace_AndRetryReruns()
    {
        CountingRule first = new("one", 1);
        CountingRule second = new("two", 2);
        RuleOrchestrator<Ctx> orchestrator = new([first, second], []);

        DecisionExecutionResult limited = await orchestrator.ExecuteAsync(
            new Ctx(),
            new DecisionExecutionOptions
            {
                IdempotencyKey = "limited-1",
                Limits = new RuleExecutionLimits { MaxSteps = 1 }
            });

        limited.IsSuccess.Should().BeFalse();
        limited.WasReplayed.Should().BeFalse();
        limited.Trace.Root.Outcome.Should().Be(TraceOutcome.Error);
        limited.Trace.Root.Metadata[IdempotentDecisionExecution.ErrorKindMetadataKey]
            .Should().Be(IdempotentDecisionExecution.LimitExceededErrorKind);
        limited.Trace.Root.Reason.Should().Contain("MaxSteps");
        limited.Trace.FindByCode("one")!.Outcome.Should().Be(TraceOutcome.Applied);
        limited.Trace.FindByCode("two")!.Outcome.Should().Be(TraceOutcome.Skipped);
        limited.Errors.Should().ContainSingle();

        // Not cached: same key with headroom re-runs and succeeds.
        DecisionExecutionResult retry = await orchestrator.ExecuteAsync(
            new Ctx(), new DecisionExecutionOptions { IdempotencyKey = "limited-1" });
        retry.IsSuccess.Should().BeTrue();
        retry.WasReplayed.Should().BeFalse();
        first.Executions.Should().Be(2);
        second.Executions.Should().Be(1);
    }

    [Fact]
    public async Task Unified_Timeout_ReturnsErrorTrace_AndRetryReruns()
    {
        bool slow = true;
        DelegateAsyncRule rule = new("maybe-slow", 1, async (facts, ct) =>
        {
            if (slow)
            {
                await Task.Delay(5_000, ct);
            }

            facts.Set("done", true);
            return RuleResult.Applied();
        });
        CountingRule after = new("after", 2);
        RuleOrchestrator<Ctx> orchestrator = new([rule, after], []);
        DecisionExecutionOptions options = new()
        {
            IdempotencyKey = "timeout-1",
            Limits = new RuleExecutionLimits { Timeout = TimeSpan.FromMilliseconds(50) }
        };

        DecisionExecutionResult timedOut = await orchestrator.ExecuteAsync(new Ctx(), options);

        timedOut.IsSuccess.Should().BeFalse();
        timedOut.Trace.Root.Outcome.Should().Be(TraceOutcome.Error);
        timedOut.Trace.Root.Metadata[IdempotentDecisionExecution.ErrorKindMetadataKey]
            .Should().Be(IdempotentDecisionExecution.TimeoutErrorKind);
        timedOut.Trace.FindByCode("maybe-slow")!.Outcome.Should().Be(TraceOutcome.Error);
        timedOut.Trace.FindByCode("after")!.Outcome.Should().Be(TraceOutcome.Skipped);

        slow = false;
        DecisionExecutionResult retry = await orchestrator.ExecuteAsync(new Ctx(), options);
        retry.IsSuccess.Should().BeTrue();
        retry.WasReplayed.Should().BeFalse();
        rule.Executions.Should().Be(2);
    }

    [Fact]
    public async Task Unified_Timeout_IsAlwaysClassifiedAsTimeout_EvenWhenTimerFiresBeforeStopwatch()
    {
        // The timeout is delivered by CancelAfter (coarse OS timer); it can
        // fire a few ms before the guard's stopwatch passes the limit. Every
        // run must still report errorKind=timeout, never executionError.
        DelegateAsyncRule rule = new("slow", 1, async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return RuleResult.Applied();
        });
        RuleOrchestrator<Ctx> orchestrator = new([rule], []);

        List<string> kinds = [];
        for (int i = 0; i < 60; i++)
        {
            DecisionExecutionResult result = await orchestrator.ExecuteAsync(new Ctx(), new DecisionExecutionOptions
            {
                IdempotencyKey = $"timeout-race-{i}",
                Limits = new RuleExecutionLimits { Timeout = TimeSpan.FromMilliseconds(16) }
            });
            kinds.Add(result.Trace.Root.Metadata[IdempotentDecisionExecution.ErrorKindMetadataKey]);
        }

        kinds.Should().AllBe(IdempotentDecisionExecution.TimeoutErrorKind);
    }

    [Fact]
    public async Task Unified_RuleError_IsNotCached_ValidationFailureIs()
    {
        bool fail = true;
        DelegateAsyncRule flaky = new("flaky", 1, (_, _) =>
            fail
                ? throw new InvalidOperationException("kaboom")
                : Task.FromResult(RuleResult.Applied()));
        RuleOrchestrator<Ctx> orchestrator = new([flaky], []);
        DecisionExecutionOptions options = new() { IdempotencyKey = "flaky-1" };

        DecisionExecutionResult errored = await orchestrator.ExecuteAsync(new Ctx(), options);
        errored.IsSuccess.Should().BeFalse();
        errored.Trace.FindByCode("flaky")!.Outcome.Should().Be(TraceOutcome.Error);

        fail = false;
        DecisionExecutionResult retry = await orchestrator.ExecuteAsync(new Ctx(), options);
        retry.IsSuccess.Should().BeTrue();
        retry.WasReplayed.Should().BeFalse();
        flaky.Executions.Should().Be(2);

        // A completed decision whose rule failed validation replays.
        CountingRule never = new("never", 1);
        DelegateAsyncRule validator = new("validator", 1,
            (_, _) => Task.FromResult(RuleResult.Failure("amount must be positive")));
        RuleOrchestrator<Ctx> validating = new([validator], []);
        DecisionExecutionResult first = await validating.ExecuteAsync(new Ctx(), options);
        DecisionExecutionResult replay = await validating.ExecuteAsync(new Ctx(), options);
        first.IsSuccess.Should().BeFalse();
        replay.WasReplayed.Should().BeTrue();
        replay.Trace.TraceId.Should().Be(first.Trace.TraceId);
        validator.Executions.Should().Be(1);
        never.Executions.Should().Be(0);
    }

    [Fact]
    public async Task Unified_NoKey_AlwaysExecutes_AndCallerCancellationThrows()
    {
        CountingRule rule = new("price", 1);
        RuleOrchestrator<Ctx> orchestrator = new([rule], []);

        await orchestrator.ExecuteAsync(new Ctx(), DecisionExecutionOptions.None);
        await orchestrator.ExecuteAsync(new Ctx(), new DecisionExecutionOptions { IdempotencyKey = "  " });
        rule.Executions.Should().Be(2);

        DelegateAsyncRule slow = new("slow", 1, async (_, ct) =>
        {
            await Task.Delay(5_000, ct);
            return RuleResult.Applied();
        });
        RuleOrchestrator<Ctx> slowOrchestrator = new([slow], []);
        using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(50));
        Func<Task> act = () => slowOrchestrator.ExecuteAsync(
            new Ctx(), DecisionExecutionOptions.None, cancellationToken: cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
