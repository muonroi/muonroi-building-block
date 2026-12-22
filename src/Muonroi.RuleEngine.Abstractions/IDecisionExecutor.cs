using Muonroi.Core.Abstractions.Guards;
using Muonroi.RuleEngine.Abstractions.Execution;

namespace Muonroi.RuleEngine.Abstractions;

/// <summary>
/// Result of executing a decision through <see cref="IDecisionExecutor{TContext}"/>,
/// unified across engines: final facts, errors, and the explanation trace.
/// </summary>
/// <param name="IsSuccess">
/// Whether execution completed without a rule failure/error. Note this is not the
/// same as "a rule applied": a decision where nothing matched can still succeed;
/// applied/not-applied is expressed per node in <paramref name="Trace"/>.
/// </param>
/// <param name="Facts">Final fact bag after execution (initial facts plus everything rules wrote).</param>
/// <param name="Trace">Explanation tree for this execution.</param>
/// <param name="Errors">Failure/error messages, empty on success.</param>
/// <param name="RuleResults">Per-rule results keyed by rule code, when the engine produces them.</param>
/// <param name="CompensationErrors">Compensation errors, when the engine supports compensation.</param>
public sealed record DecisionExecutionResult(
    bool IsSuccess,
    FactBag Facts,
    DecisionTrace Trace,
    IReadOnlyList<string> Errors,
    IReadOnlyDictionary<string, RuleResult>? RuleResults = null,
    IReadOnlyList<string>? CompensationErrors = null)
{
    /// <summary>
    /// <c>true</c> when this result was replayed from the idempotency store
    /// (an earlier call with the same key already executed) instead of being
    /// executed by this call. Only set by the unified
    /// <see cref="IDecisionExecutor{TContext}.ExecuteAsync(TContext, DecisionExecutionOptions, IReadOnlyDictionary{string, object?}?, CancellationToken)"/>
    /// path; plain traced execution always reports <c>false</c>.
    /// </summary>
    public bool WasReplayed { get; init; }

    /// <summary>The idempotency key this result was executed/replayed under, when one was supplied.</summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>
    /// Returns an isolated copy: facts, errors, per-rule results and the trace
    /// tree (same trace/node ids) are copied so mutating the copy cannot
    /// affect a stored snapshot or another caller's copy. Fact values
    /// themselves are shared, like <see cref="FactBag.Clone"/>.
    /// </summary>
    /// <returns>An independent copy of this result.</returns>
    public DecisionExecutionResult DeepCopy() => this with
    {
        Facts = Facts.Clone(),
        Trace = Trace.DeepCopy(),
        Errors = [.. Errors],
        RuleResults = RuleResults is null
            ? null
            : new Dictionary<string, RuleResult>(RuleResults, StringComparer.OrdinalIgnoreCase),
        CompensationErrors = CompensationErrors is null ? null : [.. CompensationErrors]
    };
}

/// <summary>
/// Common execution contract shared by the Core orchestrator, the Runtime
/// engines, and the decision-table executor: run a decision over a context and
/// initial facts, and always get back final facts plus a <see cref="DecisionTrace"/>
/// explanation tree in the same shape, whichever engine ran it.
/// Engine-specific entry points (existing <c>ExecuteAsync</c> methods) are unchanged;
/// this interface is the additive, trace-emitting path.
/// </summary>
/// <typeparam name="TContext">Engine-specific execution context type.</typeparam>
public interface IDecisionExecutor<in TContext>
{
    /// <summary>Stable identifier of the engine behind this executor (also stamped on the trace).</summary>
    string Source { get; }

    /// <summary>
    /// Executes the decision and returns final facts, errors, and the explanation trace.
    /// Rule failures are reported in the result instead of thrown, so the trace is
    /// always available; infrastructure/cancellation exceptions may still throw.
    /// </summary>
    /// <param name="context">Engine-specific execution context.</param>
    /// <param name="initialFacts">Optional facts seeded before execution.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Unified execution result including the trace.</returns>
    Task<DecisionExecutionResult> ExecuteWithTraceAsync(
        TContext context,
        IReadOnlyDictionary<string, object?>? initialFacts = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Unified execution: runs the decision with per-call
    /// <see cref="DecisionExecutionOptions"/> (idempotency key + resource
    /// limits) and always returns final facts plus the
    /// <see cref="DecisionTrace"/> explanation tree in one call.
    /// With an idempotency key, concurrent duplicates execute exactly once and
    /// later duplicates replay an isolated copy of the stored result (same
    /// trace id, <see cref="DecisionExecutionResult.WasReplayed"/> set).
    /// Executions that error or breach a limit (including timeout) are
    /// returned as a failed result whose trace root is
    /// <see cref="TraceOutcome.Error"/> with the reason and an
    /// <c>errorKind</c> metadata entry, and are not stored, so a retry with
    /// the same key re-runs. Caller cancellation still throws.
    /// </summary>
    /// <remarks>
    /// The default implementation preserves compatibility for existing custom
    /// implementers: with no idempotency key and no limit overrides it
    /// delegates to <see cref="ExecuteWithTraceAsync(TContext, IReadOnlyDictionary{string, object?}?, CancellationToken)"/>;
    /// supplying either requires the engine to override this method (all
    /// bundled engines do, via <see cref="IdempotentDecisionExecution"/>).
    /// </remarks>
    /// <param name="context">Engine-specific execution context.</param>
    /// <param name="options">Idempotency key and resource-limit overrides for this call.</param>
    /// <param name="initialFacts">Optional facts seeded before execution.</param>
    /// <param name="cancellationToken">Cancellation token (cancels this caller's wait).</param>
    /// <returns>Unified execution result including the trace and replay metadata.</returns>
    async Task<DecisionExecutionResult> ExecuteAsync(
        TContext context,
        DecisionExecutionOptions options,
        IReadOnlyDictionary<string, object?>? initialFacts = null,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(options.IdempotencyKey) || options.Limits is not null)
        {
            MGuard.State(false,
                $"{GetType().FullName} does not support idempotency keys or per-call limits; " +
                "override IDecisionExecutor.ExecuteAsync(context, options, ...) " +
                "(see IdempotentDecisionExecution) or call ExecuteWithTraceAsync without options.");
        }

        DecisionExecutionResult result = await ExecuteWithTraceAsync(context, initialFacts, cancellationToken)
            .ConfigureAwait(false);
        return result with { WasReplayed = false, IdempotencyKey = null };
    }
}

/// <summary>
/// Sink that collects child trace nodes for the rule currently executing.
/// Engines push a sink via <see cref="DecisionTraceScope"/> while a rule runs so
/// nested executions (e.g. a decision table invoked from a rule, or a sub-flow)
/// attach their trace tree under that rule's node instead of being lost.
/// </summary>
public interface IDecisionTraceSink
{
    /// <summary>Attaches a completed child trace node to the currently executing rule node.</summary>
    /// <param name="node">Root node of the nested execution's trace.</param>
    void AddChild(TraceNode node);
}

/// <summary>
/// Ambient (AsyncLocal) trace scope. When an engine executes a rule with tracing
/// enabled it pushes a sink; nested traced executions discover it through
/// <see cref="Current"/> and attach their tree as children. When no scope is
/// active, nested executions run without trace collection (zero overhead path).
/// </summary>
public static class DecisionTraceScope
{
    private static readonly AsyncLocal<IDecisionTraceSink?> CurrentSink = new();

    /// <summary>The sink for the rule currently executing in this async flow, or null when tracing is inactive.</summary>
    public static IDecisionTraceSink? Current => CurrentSink.Value;

    /// <summary>Pushes <paramref name="sink"/> as the current sink until the returned scope is disposed.</summary>
    /// <param name="sink">Sink collecting children for the executing rule.</param>
    /// <returns>A disposable that restores the previous sink.</returns>
    public static IDisposable Push(IDecisionTraceSink sink)
    {
        IDecisionTraceSink? previous = CurrentSink.Value;
        CurrentSink.Value = sink;
        return new Scope(previous);
    }

    private sealed class Scope(IDecisionTraceSink? previous) : IDisposable
    {
        public void Dispose() => CurrentSink.Value = previous;
    }
}
