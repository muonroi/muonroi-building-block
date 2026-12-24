using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.RuleEngine.Abstractions.Execution;

namespace Muonroi.RuleEngine.Abstractions.Tests;

/// <summary>
/// Shared idempotency + trace helper semantics and the default
/// <see cref="IDecisionExecutor{TContext}.ExecuteAsync(TContext, DecisionExecutionOptions, IReadOnlyDictionary{string, object?}?, CancellationToken)"/>
/// compatibility behaviour for custom engines.
/// </summary>
public sealed class IdempotentDecisionExecutionTests
{
    private static DecisionExecutionResult Result(bool error = false)
    {
        FactBag facts = new();
        facts.Set("price", 900d);
        TraceNodeBuilder root = new()
        {
            Code = "ctx",
            Kind = TraceNodeKind.Execution,
            Outcome = error ? TraceOutcome.Error : TraceOutcome.Applied,
            Reason = error ? "boom" : null
        };
        if (error)
        {
            root.SetMetadata(
                IdempotentDecisionExecution.ErrorKindMetadataKey,
                IdempotentDecisionExecution.ExecutionErrorKind);
        }

        root.AddChild(new TraceNodeBuilder
        {
            Code = "rule-1",
            Kind = TraceNodeKind.Rule,
            Outcome = error ? TraceOutcome.Error : TraceOutcome.Applied,
            Reason = error ? "boom" : "applied"
        }.Build());
        return new DecisionExecutionResult(
            !error,
            facts,
            new DecisionTrace { Source = "test", Root = root.Build() },
            error ? ["boom"] : []);
    }

    [Fact]
    public async Task Helper_ReplayReturnsSameTraceIsolatedCopy()
    {
        InMemoryDecisionIdempotencyStore store = new();
        int executions = 0;
        DecisionExecutionOptions options = new() { IdempotencyKey = "k1" };

        Task<DecisionExecutionResult> Run(CancellationToken _) =>
            IdempotentDecisionExecution.ExecuteAsync(store, "scope|k1", options, _ =>
            {
                executions++;
                return Task.FromResult(Result());
            });

        DecisionExecutionResult first = await Run(CancellationToken.None);
        first.Facts.Set("price", 1d);
        DecisionExecutionResult replay = await Run(CancellationToken.None);

        Assert.Equal(1, executions);
        Assert.False(first.WasReplayed);
        Assert.True(replay.WasReplayed);
        Assert.Equal(first.Trace.TraceId, replay.Trace.TraceId);
        Assert.Equal(900d, replay.Facts.Get<double>("price"));
    }

    [Fact]
    public async Task Helper_ErrorResultIsReturnedButNotCached()
    {
        InMemoryDecisionIdempotencyStore store = new();
        int executions = 0;
        DecisionExecutionOptions options = new() { IdempotencyKey = "k2" };

        Task<DecisionExecutionResult> Run() =>
            IdempotentDecisionExecution.ExecuteAsync(store, "scope|k2", options, _ =>
            {
                executions++;
                return Task.FromResult(Result(error: executions == 1));
            });

        DecisionExecutionResult errored = await Run();
        DecisionExecutionResult retry = await Run();
        DecisionExecutionResult replay = await Run();

        Assert.False(errored.IsSuccess);
        Assert.False(errored.WasReplayed);
        Assert.True(retry.IsSuccess);
        Assert.False(retry.WasReplayed);
        Assert.True(replay.WasReplayed);
        Assert.Equal(2, executions);
    }

    [Fact]
    public async Task Helper_ConcurrentSameKey_ExecutesOnce()
    {
        InMemoryDecisionIdempotencyStore store = new();
        int executions = 0;
        DecisionExecutionOptions options = new() { IdempotencyKey = "k3" };

        DecisionExecutionResult[] results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            IdempotentDecisionExecution.ExecuteAsync(store, "scope|k3", options, async _ =>
            {
                Interlocked.Increment(ref executions);
                await Task.Delay(50);
                return Result();
            })));

        Assert.Equal(1, executions);
        Assert.Equal(1, results.Count(r => !r.WasReplayed));
        Assert.Single(results.Select(r => r.Trace.TraceId).Distinct());
    }

    private sealed class LegacyCustomExecutor : IDecisionExecutor<string>
    {
        public string Source => "custom";

        public Task<DecisionExecutionResult> ExecuteWithTraceAsync(
            string context,
            IReadOnlyDictionary<string, object?>? initialFacts = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(Result());
    }

    [Fact]
    public async Task DefaultUnified_NoOptionsDelegates_KeyOrLimitsRejected()
    {
        IDecisionExecutor<string> executor = new LegacyCustomExecutor();

        DecisionExecutionResult plain = await executor.ExecuteAsync("ctx", DecisionExecutionOptions.None);
        Assert.True(plain.IsSuccess);
        Assert.False(plain.WasReplayed);

        Func<Task> withKey = () => executor.ExecuteAsync(
            "ctx", new DecisionExecutionOptions { IdempotencyKey = "k" });
        MException keyError = await Assert.ThrowsAnyAsync<MException>(withKey);
        Assert.Contains("does not support idempotency keys", keyError.Message);

        Func<Task> withLimits = () => executor.ExecuteAsync(
            "ctx", new DecisionExecutionOptions { Limits = RuleExecutionLimits.Default });
        MException limitsError = await Assert.ThrowsAnyAsync<MException>(withLimits);
        Assert.Contains("does not support idempotency keys", limitsError.Message);
    }

    [Fact]
    public void DeepCopy_PreservesIdsAndIsolatesCollections()
    {
        DecisionExecutionResult original = Result();
        DecisionExecutionResult copy = original.DeepCopy();

        Assert.Equal(original.Trace.TraceId, copy.Trace.TraceId);
        Assert.Equal(original.Trace.Root.NodeId, copy.Trace.Root.NodeId);
        Assert.Equal(original.Trace.Root.Children[0].NodeId, copy.Trace.Root.Children[0].NodeId);

        copy.Facts.Set("price", 1d);
        ((Dictionary<string, string>)copy.Trace.Root.Metadata)["injected"] = "x";
        Assert.Equal(900d, original.Facts.Get<double>("price"));
        Assert.Single(original.Trace.Root.Children);
        Assert.NotSame(original.Trace.Root.Children, copy.Trace.Root.Children);
        Assert.False(original.Trace.Root.Metadata.ContainsKey("injected"));
    }
}
