using Muonroi.RuleEngine.Abstractions.Execution;

namespace Muonroi.RuleEngine.Core.Execution;

/// <summary>
/// Thread-safe in-memory <see cref="IRuleIdempotencyStore"/> for
/// single-process hosts. Concurrent calls with the same key share one
/// execution; completed results are replayed until they expire
/// (default 24 hours) or are evicted to keep
/// the store within the configured maximum.
/// </summary>
/// <remarks>
/// Kept for compatibility; the implementation lives in
/// <see cref="InMemoryDecisionIdempotencyStore"/> (Abstractions) so every
/// engine — Core, decision table, Runtime — shares one store implementation.
/// Register as a singleton (the default <c>AddRuleEngine</c> registration
/// does) so dedupe spans requests. Multi-instance deployments need a shared
/// store implementation behind <see cref="IRuleIdempotencyStore"/> instead —
/// this store cannot dedupe across processes. Once an execution starts it
/// runs to completion even if the first caller stops waiting, so its result
/// is stored for the retry; the execution's own resource limits still bound
/// it. Failed executions are evicted immediately so retries can re-run.
/// </remarks>
public sealed class InMemoryRuleIdempotencyStore : IRuleIdempotencyStore
{
    private readonly InMemoryDecisionIdempotencyStore _inner;

    /// <summary>
    /// Initializes a new instance of the <see cref="InMemoryRuleIdempotencyStore"/> class.
    /// </summary>
    /// <param name="timeToLive">How long a completed result is replayed. Default 24 hours.</param>
    /// <param name="maxEntries">Maximum stored keys before eviction. Default 10,000.</param>
    public InMemoryRuleIdempotencyStore(TimeSpan? timeToLive = null, int maxEntries = 10_000)
    {
        _inner = new InMemoryDecisionIdempotencyStore(timeToLive, maxEntries);
    }

    /// <inheritdoc />
    public Task<RuleIdempotencyOutcome<T>> ExecuteOnceAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> execute,
        Func<T, T> clone,
        CancellationToken cancellationToken = default)
        => _inner.ExecuteOnceAsync(key, execute, clone, cancellationToken);
}
