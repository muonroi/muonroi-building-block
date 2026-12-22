using Muonroi.Core.Abstractions.Guards;

namespace Muonroi.RuleEngine.Abstractions.Execution;

/// <summary>
/// Resource limits applied to a single rule-engine execution. Every limit is
/// optional: a <c>null</c> value disables that particular guard. The engine
/// applies <see cref="Default"/> when neither the call site nor the host
/// configuration supplies limits, so runaway executions are bounded out of
/// the box; hosts that legitimately need more headroom raise (or disable)
/// the individual values instead of opting out of the whole mechanism.
/// </summary>
/// <remarks>
/// Enforcement is cooperative: the timeout is delivered through the
/// <see cref="CancellationToken"/> handed to rules and is also checked
/// between steps, so a rule that ignores its token and never returns cannot
/// be pre-empted in-process. Step and fact limits are checked by the engine
/// itself and cannot be bypassed by rule code.
/// </remarks>
public sealed class RuleExecutionLimits
{
    /// <summary>Default wall-clock budget for one execution (60 seconds).</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Default maximum number of evaluation steps (rules or table cells).</summary>
    public const int DefaultMaxSteps = 100_000;

    /// <summary>Default maximum number of facts held during one execution.</summary>
    public const int DefaultMaxFacts = 10_000;

    /// <summary>Default maximum length, in characters, of a single cell expression.</summary>
    public const int DefaultMaxExpressionLength = 16_384;

    /// <summary>
    /// Wall-clock budget for the whole execution, or <c>null</c> for no timeout.
    /// </summary>
    public TimeSpan? Timeout { get; init; } = DefaultTimeout;

    /// <summary>
    /// Maximum number of evaluation steps. One step is one rule evaluation in
    /// the orchestrator, or one input/output cell evaluation in a decision
    /// table. <c>null</c> disables the guard.
    /// </summary>
    public int? MaxSteps { get; init; } = DefaultMaxSteps;

    /// <summary>
    /// Maximum number of facts (input facts for a decision table, fact-bag
    /// entries for the orchestrator). <c>null</c> disables the guard.
    /// </summary>
    public int? MaxFacts { get; init; } = DefaultMaxFacts;

    /// <summary>
    /// Maximum length, in characters, of a single expression evaluated by the
    /// engine (decision-table cells). <c>null</c> disables the guard.
    /// </summary>
    public int? MaxExpressionLength { get; init; } = DefaultMaxExpressionLength;

    /// <summary>The limits applied when nothing else is configured.</summary>
    public static RuleExecutionLimits Default => new();

    /// <summary>Limits with every guard disabled. Use only for trusted, bounded workloads.</summary>
    public static RuleExecutionLimits Unlimited => new()
    {
        Timeout = null,
        MaxSteps = null,
        MaxFacts = null,
        MaxExpressionLength = null
    };

    /// <summary>
    /// Validates that every configured limit is positive.
    /// </summary>
    public void Validate()
    {
        MGuard.State(Timeout is null || Timeout > TimeSpan.Zero, "Timeout must be positive or null.");
        MGuard.State(MaxSteps is null or > 0, "MaxSteps must be positive or null.");
        MGuard.State(MaxFacts is null or > 0, "MaxFacts must be positive or null.");
        MGuard.State(MaxExpressionLength is null or > 0, "MaxExpressionLength must be positive or null.");
    }
}

/// <summary>Identifies which resource limit an execution exceeded.</summary>
public enum RuleExecutionLimitKind
{
    /// <summary>The wall-clock timeout elapsed.</summary>
    Timeout,

    /// <summary>The maximum number of evaluation steps was exceeded.</summary>
    MaxSteps,

    /// <summary>The maximum number of facts was exceeded.</summary>
    MaxFacts,

    /// <summary>A single expression exceeded the maximum allowed length.</summary>
    MaxExpressionLength
}
