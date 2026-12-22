namespace Muonroi.RuleEngine.Abstractions.Execution;

/// <summary>
/// Outcome of an idempotent execution: the result plus whether it was
/// replayed from the store instead of being executed by this call.
/// </summary>
/// <typeparam name="T">The execution result type.</typeparam>
/// <param name="Result">The execution result (a private copy the caller may mutate).</param>
/// <param name="WasReplayed">
/// <c>true</c> when another call already executed this key and this call
/// received the stored result without running the work again.
/// </param>
public sealed record RuleIdempotencyOutcome<T>(T Result, bool WasReplayed);

/// <summary>
/// Stores idempotent execution results so a logical request executes at most
/// once per key. Implementations must be thread-safe: concurrent calls with
/// the same key must not run the work twice — late callers wait for the
/// in-flight execution and receive its result.
/// </summary>
/// <remarks>
/// The bundled in-memory implementation
/// (<c>Muonroi.RuleEngine.Core.Execution.InMemoryRuleIdempotencyStore</c>)
/// covers single-process hosts. Multi-instance hosts should register a
/// shared-store implementation (database/Redis) behind this interface; the
/// orchestrator only depends on the interface.
/// </remarks>
public interface IRuleIdempotencyStore
{
    /// <summary>
    /// Runs <paramref name="execute"/> if <paramref name="key"/> has not been
    /// executed, otherwise returns the stored result.
    /// </summary>
    /// <typeparam name="T">The execution result type.</typeparam>
    /// <param name="key">Fully scoped idempotency key.</param>
    /// <param name="execute">
    /// The work to run on first use of the key. If it throws, nothing is
    /// stored and a later call may retry.
    /// </param>
    /// <param name="clone">
    /// Produces a private copy of a result. Applied to every returned result
    /// (including the first caller's) so callers cannot mutate the stored
    /// snapshot or each other's copy.
    /// </param>
    /// <param name="cancellationToken">Cancellation token for waiting on an in-flight execution.</param>
    /// <returns>The result and whether it was replayed.</returns>
    Task<RuleIdempotencyOutcome<T>> ExecuteOnceAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> execute,
        Func<T, T> clone,
        CancellationToken cancellationToken = default);
}
