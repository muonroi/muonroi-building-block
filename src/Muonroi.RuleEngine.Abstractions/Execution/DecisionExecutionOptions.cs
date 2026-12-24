namespace Muonroi.RuleEngine.Abstractions.Execution;

/// <summary>
/// Per-call controls for the unified traced execution API
/// (<see cref="IDecisionExecutor{TContext}.ExecuteAsync(TContext, DecisionExecutionOptions, IReadOnlyDictionary{string, object?}?, CancellationToken)"/>):
/// an optional idempotency key and optional resource-limit overrides, applied
/// in the same call that returns the <see cref="DecisionTrace"/>.
/// </summary>
/// <remarks>
/// When <see cref="IdempotencyKey"/> is set, the first execution for that key
/// (scoped by engine, context/table/workflow identity and tenant where the
/// engine knows it) runs normally and its result — facts, errors and the full
/// explanation trace — is stored. A later call with the same key returns an
/// isolated copy of that stored result (same <see cref="DecisionTrace.TraceId"/>,
/// <see cref="DecisionExecutionResult.WasReplayed"/> = <c>true</c>) without
/// re-running any rule, so retries and duplicate submissions cannot apply side
/// effects twice. Concurrent calls with the same key execute exactly once;
/// the other callers wait and receive the same result. The caller is
/// responsible for choosing a key that uniquely identifies the logical
/// request — reusing a key for a different payload returns the first
/// payload's result.
/// <para>
/// Executions that error or breach a resource limit (including timeout) are
/// <b>not</b> stored: the caller still receives a result whose trace explains
/// the failure (root outcome <see cref="TraceOutcome.Error"/> with the reason
/// and an <c>errorKind</c> metadata entry), and a retry with the same key
/// re-runs. Completed decisions — including ones where rules failed
/// validation or did not apply — are stored and replayed.
/// </para>
/// </remarks>
public sealed class DecisionExecutionOptions
{
    /// <summary>
    /// Caller-supplied key identifying the logical request, or <c>null</c> to
    /// always execute. Blank keys are treated as <c>null</c>.
    /// </summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>
    /// Resource limits for this call. <c>null</c> falls back to the limits
    /// configured on the engine, then to <see cref="RuleExecutionLimits.Default"/>
    /// where the engine applies defaults.
    /// </summary>
    public RuleExecutionLimits? Limits { get; init; }

    /// <summary>Options with no idempotency key and no limit overrides.</summary>
    public static DecisionExecutionOptions None => new();
}
