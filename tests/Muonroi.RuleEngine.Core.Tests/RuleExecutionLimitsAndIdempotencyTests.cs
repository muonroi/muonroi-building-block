using Muonroi.RuleEngine.Abstractions.Execution;
using Muonroi.RuleEngine.Abstractions.Exceptions;
using Muonroi.RuleEngine.Core.Execution;

namespace Muonroi.RuleEngine.Core.Tests;

/// <summary>
/// Idempotency keys and resource limits on the orchestrator main paths
/// (ExecuteAsync and ExecuteWithResultAsync).
/// </summary>
public sealed class RuleExecutionLimitsAndIdempotencyTests
{
    public sealed class Ctx
    {
        public string? TenantId { get; init; }
    }

    private sealed class CountingRule(
        string code,
        int order,
        Func<FactBag, CancellationToken, Task>? onEvaluate = null) : IRule<Ctx>
    {
        public int Evaluations;
        public string Code { get; } = code;
        public int Order { get; } = order;

        public async Task<RuleResult> EvaluateAsync(Ctx context, FactBag facts, CancellationToken ct)
        {
            Interlocked.Increment(ref Evaluations);
            if (onEvaluate is not null)
            {
                await onEvaluate(facts, ct);
            }

            return RuleResult.Passed();
        }
    }

    private static RuleOrchestrator<Ctx> Orchestrator(params IRule<Ctx>[] rules)
        => new(rules, []);

    [Fact]
    public async Task Idempotent_SameKey_ReplaysWithoutRerunning_AndIsolatesCopies()
    {
        CountingRule rule = new("R1", 1, (facts, _) =>
        {
            facts.Set("amount", 1500m);
            return Task.CompletedTask;
        });
        RuleOrchestrator<Ctx> orchestrator = Orchestrator(rule);
        RuleExecutionRequest request = new() { IdempotencyKey = "order-42" };

        FactBag first = await orchestrator.ExecuteAsync(new Ctx(), request);
        first.Set("amount", 0m); // mutating the returned bag must not corrupt the stored result
        FactBag replay = await orchestrator.ExecuteAsync(new Ctx(), request);

        rule.Evaluations.Should().Be(1);
        replay.Get<decimal>("amount").Should().Be(1500m);
    }

    [Fact]
    public async Task Idempotent_DifferentOrBlankKey_RunsEachTime()
    {
        CountingRule rule = new("R1", 1);
        RuleOrchestrator<Ctx> orchestrator = Orchestrator(rule);

        await orchestrator.ExecuteAsync(new Ctx(), new RuleExecutionRequest { IdempotencyKey = "a" });
        await orchestrator.ExecuteAsync(new Ctx(), new RuleExecutionRequest { IdempotencyKey = "b" });
        await orchestrator.ExecuteAsync(new Ctx(), new RuleExecutionRequest { IdempotencyKey = "  " });
        await orchestrator.ExecuteAsync(new Ctx());

        rule.Evaluations.Should().Be(4);
    }

    [Fact]
    public async Task Idempotent_ConcurrentSameKey_ExecutesOnce()
    {
        CountingRule rule = new("R1", 1, async (_, ct) => await Task.Delay(50, ct));
        RuleOrchestrator<Ctx> orchestrator = Orchestrator(rule);
        RuleExecutionRequest request = new() { IdempotencyKey = "burst" };

        await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => orchestrator.ExecuteAsync(new Ctx(), request)));

        rule.Evaluations.Should().Be(1);
    }

    [Fact]
    public async Task Idempotent_FailureIsNotCached_RetryReruns()
    {
        int attempts = 0;
        CountingRule rule = new("R1", 1, (_, _) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new InvalidOperationException("transient");
            }

            return Task.CompletedTask;
        });
        RuleOrchestrator<Ctx> orchestrator = Orchestrator(rule);
        RuleExecutionRequest request = new() { IdempotencyKey = "flaky" };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => orchestrator.ExecuteAsync(new Ctx(), request));
        await orchestrator.ExecuteAsync(new Ctx(), request);
        await orchestrator.ExecuteAsync(new Ctx(), request);

        attempts.Should().Be(2);
    }

    [Fact]
    public async Task Idempotent_ExecuteWithResult_ReplaysResult()
    {
        CountingRule rule = new("R1", 1, (facts, _) =>
        {
            facts.Set("total", 99m);
            return Task.CompletedTask;
        });
        RuleOrchestrator<Ctx> orchestrator = Orchestrator(rule);
        RuleExecutionRequest request = new() { IdempotencyKey = "result-1" };

        OrchestratorResult first = await orchestrator.ExecuteWithResultAsync(
            new Ctx(), ExecutionMode.AllOrNothing, request);
        OrchestratorResult replay = await orchestrator.ExecuteWithResultAsync(
            new Ctx(), ExecutionMode.AllOrNothing, request);

        rule.Evaluations.Should().Be(1);
        replay.IsSuccess.Should().BeTrue();
        replay.Facts.Get<decimal>("total").Should().Be(99m);
        Assert.NotSame(first.Facts, replay.Facts);
    }

    [Fact]
    public async Task Limits_MaxSteps_ThrowsOnBothPaths_EvenBestEffort()
    {
        RuleOrchestrator<Ctx> orchestrator = Orchestrator(
            new CountingRule("R1", 1), new CountingRule("R2", 2), new CountingRule("R3", 3));
        RuleExecutionRequest request = new()
        {
            Limits = new RuleExecutionLimits { MaxSteps = 2 }
        };

        RuleExecutionLimitExceededException ex = await Assert
            .ThrowsAsync<RuleExecutionLimitExceededException>(
                () => orchestrator.ExecuteAsync(new Ctx(), request));
        ex.Kind.Should().Be(RuleExecutionLimitKind.MaxSteps);

        // BestEffort must not swallow a limit breach as a per-rule failure.
        await Assert.ThrowsAsync<RuleExecutionLimitExceededException>(
            () => orchestrator.ExecuteWithResultAsync(new Ctx(), ExecutionMode.BestEffort, request));
    }

    [Fact]
    public async Task Limits_MaxFacts_ThrowsWhenRuleWritesTooMany()
    {
        CountingRule rule = new("R1", 1, (facts, _) =>
        {
            for (int i = 0; i < 5; i++)
            {
                facts.Set($"f{i}", i);
            }

            return Task.CompletedTask;
        });
        RuleOrchestrator<Ctx> orchestrator = Orchestrator(rule);

        RuleExecutionLimitExceededException ex = await Assert
            .ThrowsAsync<RuleExecutionLimitExceededException>(() => orchestrator.ExecuteAsync(
                new Ctx(),
                new RuleExecutionRequest { Limits = new RuleExecutionLimits { MaxFacts = 3 } }));
        ex.Kind.Should().Be(RuleExecutionLimitKind.MaxFacts);
    }

    [Fact]
    public async Task Limits_MaxFacts_InitialFactsChecked()
    {
        RuleOrchestrator<Ctx> orchestrator = Orchestrator(new CountingRule("R1", 1));
        Dictionary<string, object?> initial = new() { ["a"] = 1, ["b"] = 2, ["c"] = 3, ["d"] = 4 };

        await Assert.ThrowsAsync<RuleExecutionLimitExceededException>(
            () => orchestrator.ExecuteWithResultAsync(
                new Ctx(), ExecutionMode.AllOrNothing,
                new RuleExecutionRequest { Limits = new RuleExecutionLimits { MaxFacts = 3 } },
                initial));
    }

    [Fact]
    public async Task Limits_Timeout_ThrowsLimitExceptionNotCancellation()
    {
        CountingRule slow = new("R1", 1, async (_, ct) => await Task.Delay(10_000, ct));
        RuleOrchestrator<Ctx> orchestrator = Orchestrator(slow);

        RuleExecutionLimitExceededException ex = await Assert
            .ThrowsAsync<RuleExecutionLimitExceededException>(() => orchestrator.ExecuteAsync(
                new Ctx(),
                new RuleExecutionRequest
                {
                    Limits = new RuleExecutionLimits { Timeout = TimeSpan.FromMilliseconds(100) }
                }));
        ex.Kind.Should().Be(RuleExecutionLimitKind.Timeout);
    }

    [Fact]
    public async Task CallerCancellation_StillSurfacesAsCancellation()
    {
        CountingRule slow = new("R1", 1, async (_, ct) => await Task.Delay(10_000, ct));
        RuleOrchestrator<Ctx> orchestrator = Orchestrator(slow);
        using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => orchestrator.ExecuteAsync(
            new Ctx(),
            new RuleExecutionRequest { Limits = RuleExecutionLimits.Unlimited },
            cts.Token));
    }

    [Fact]
    public async Task Limits_InvalidValues_Rejected()
    {
        RuleOrchestrator<Ctx> orchestrator = Orchestrator(new CountingRule("R1", 1));

        await Assert.ThrowsAnyAsync<Exception>(() => orchestrator.ExecuteAsync(
            new Ctx(),
            new RuleExecutionRequest { Limits = new RuleExecutionLimits { MaxSteps = 0 } }));
    }

    [Fact]
    public async Task Di_ConfiguredLimitsAndSingletonStore_ApplyAcrossScopes()
    {
        CountingRule rule = new("R1", 1);
        ServiceCollection services = new();
        services.AddSingleton<IRule<Ctx>>(rule);
        services.AddRuleEngine<Ctx>(options =>
            options.ExecutionLimits = new RuleExecutionLimits { MaxSteps = 10 });
        using ServiceProvider provider = services.BuildServiceProvider();

        RuleExecutionRequest request = new() { IdempotencyKey = "di-1" };
        using (IServiceScope scope1 = provider.CreateScope())
        {
            RuleOrchestrator<Ctx> orchestrator =
                scope1.ServiceProvider.GetRequiredService<RuleOrchestrator<Ctx>>();
            await orchestrator.ExecuteAsync(new Ctx(), request);
        }

        using (IServiceScope scope2 = provider.CreateScope())
        {
            RuleOrchestrator<Ctx> orchestrator =
                scope2.ServiceProvider.GetRequiredService<RuleOrchestrator<Ctx>>();
            await orchestrator.ExecuteAsync(new Ctx(), request);
        }

        // Singleton store: second scope replayed instead of re-running.
        rule.Evaluations.Should().Be(1);
    }

    [Fact]
    public async Task Store_EvictsOldestBeyondMaxEntries_AndExpiresByTtl()
    {
        InMemoryRuleIdempotencyStore store = new(maxEntries: 2);
        int runs = 0;
        Func<CancellationToken, Task<int>> work = _ => Task.FromResult(++runs);

        RuleIdempotencyOutcome<int> a1 = await store.ExecuteOnceAsync("a", work, x => x);
        await store.ExecuteOnceAsync("b", work, x => x);
        await store.ExecuteOnceAsync("c", work, x => x); // evicts "a"
        RuleIdempotencyOutcome<int> a2 = await store.ExecuteOnceAsync("a", work, x => x);

        a1.WasReplayed.Should().BeFalse();
        a2.WasReplayed.Should().BeFalse();
        runs.Should().Be(4);

        InMemoryRuleIdempotencyStore ttlStore = new(timeToLive: TimeSpan.FromMilliseconds(30));
        await ttlStore.ExecuteOnceAsync("k", work, x => x);
        RuleIdempotencyOutcome<int> replay = await ttlStore.ExecuteOnceAsync("k", work, x => x);
        await Task.Delay(60);
        RuleIdempotencyOutcome<int> afterExpiry = await ttlStore.ExecuteOnceAsync("k", work, x => x);

        replay.WasReplayed.Should().BeTrue();
        afterExpiry.WasReplayed.Should().BeFalse();
    }
}
