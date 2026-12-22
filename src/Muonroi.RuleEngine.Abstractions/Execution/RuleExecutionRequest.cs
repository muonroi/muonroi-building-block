namespace Muonroi.RuleEngine.Abstractions.Execution;

/// <summary>
/// Per-call execution controls for the rule orchestrator: an optional
/// idempotency key and optional resource-limit overrides.
/// </summary>
/// <remarks>
/// When <see cref="IdempotencyKey"/> is set, the first execution for that key
/// runs normally and its result is stored; a later call with the same key
/// (same context type, tenant and hook-point filter) returns the stored
/// result without re-running any rule, so retries and duplicate submissions
/// cannot apply side effects twice. The caller is responsible for choosing a
/// key that uniquely identifies the logical request — reusing a key for a
/// different payload returns the first payload's result. Failed executions
/// are not stored, so a retry after a failure runs again.
/// </remarks>
public sealed class RuleExecutionRequest
{
    /// <summary>
    /// Caller-supplied key identifying the logical request, or <c>null</c> to
    /// always execute. Blank keys are treated as <c>null</c>.
    /// </summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>
    /// Resource limits for this call. <c>null</c> falls back to the limits
    /// configured on the engine options, then to
    /// <see cref="RuleExecutionLimits.Default"/>.
    /// </summary>
    public RuleExecutionLimits? Limits { get; init; }

    /// <summary>Optional hook-point filter, mirroring the legacy parameter.</summary>
    public HookPoint? FilterPoint { get; init; }
}
