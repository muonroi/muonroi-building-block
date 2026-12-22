using Muonroi.RuleEngine.Abstractions.Execution;

namespace Muonroi.RuleEngine.Abstractions.Exceptions;

/// <summary>
/// Thrown when a rule execution exceeds one of its
/// <see cref="RuleExecutionLimits"/>. This is a hard stop: it is never
/// converted into a per-rule failure result, because continuing after a
/// resource limit would defeat the guard.
/// </summary>
public sealed class RuleExecutionLimitExceededException : MException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RuleExecutionLimitExceededException"/> class.
    /// </summary>
    /// <param name="kind">Which limit was exceeded.</param>
    /// <param name="limit">The configured limit value, rendered for diagnostics.</param>
    /// <param name="actual">The observed value that crossed the limit, rendered for diagnostics.</param>
    public RuleExecutionLimitExceededException(RuleExecutionLimitKind kind, string limit, string actual)
        : base(
            "RuleEngine:LimitExceeded",
            $"Rule execution exceeded the {kind} limit (limit: {limit}, actual: {actual}).",
            MExceptionCategory.Infrastructure,
            500)
    {
        Kind = kind;
        Limit = limit;
        Actual = actual;
    }

    /// <summary>Which limit was exceeded.</summary>
    public RuleExecutionLimitKind Kind { get; }

    /// <summary>The configured limit value, rendered for diagnostics.</summary>
    public string Limit { get; }

    /// <summary>The observed value that crossed the limit, rendered for diagnostics.</summary>
    public string Actual { get; }
}
