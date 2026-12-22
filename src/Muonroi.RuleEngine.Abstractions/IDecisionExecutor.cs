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
    IReadOnlyList<string>? CompensationErrors = null);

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
