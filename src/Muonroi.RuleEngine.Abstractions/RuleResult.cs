namespace Muonroi.RuleEngine.Abstractions;

/// <summary>
/// Result returned by rule execution.
/// </summary>
/// <param name="IsSuccess">Indicates whether the rule passed.</param>
/// <param name="Errors">Collection of error messages.</param>
public sealed record RuleResult(bool IsSuccess, IReadOnlyList<string> Errors)
{
    /// <summary>
    /// Optional explicit trace outcome for this rule (applied vs evaluated-but-not-applied).
    /// When null, engines infer it: success counts as <see cref="TraceOutcome.Applied"/>
    /// and failure as <see cref="TraceOutcome.Failed"/>. Rules whose condition did not
    /// match should return <see cref="NotApplied"/> so the explanation tree can tell
    /// "ran and changed something" apart from "ran and deliberately did nothing".
    /// </summary>
    public TraceOutcome? Outcome { get; init; }

    /// <summary>Optional human-readable explanation carried into the trace node.</summary>
    public string? Reason { get; init; }

    /// <summary>
    /// Creates a successful rule result.
    /// </summary>
    /// <returns>A successful <see cref="RuleResult"/>.</returns>
    public static RuleResult Passed()
    {
        return new RuleResult(true, []);
    }

    /// <summary>
    /// Creates a successful rule result.
    /// </summary>
    /// <returns>A successful <see cref="RuleResult"/>.</returns>
    public static RuleResult Success()
    {
        return new RuleResult(true, []);
    }

    /// <summary>
    /// Creates a failed rule result with the specified error messages.
    /// </summary>
    /// <param name="errors">The error messages.</param>
    /// <returns>A failed <see cref="RuleResult"/>.</returns>
    public static RuleResult Failure(params string[] errors)
    {
        return new RuleResult(false, errors);
    }

    /// <summary>
    /// Creates a successful result stating the rule matched and applied its effect.
    /// </summary>
    /// <param name="reason">Optional explanation for the trace (e.g. which condition matched).</param>
    /// <returns>A successful <see cref="RuleResult"/> with outcome <see cref="TraceOutcome.Applied"/>.</returns>
    public static RuleResult Applied(string? reason = null)
    {
        return new RuleResult(true, []) { Outcome = TraceOutcome.Applied, Reason = reason };
    }

    /// <summary>
    /// Creates a successful result stating the rule was evaluated but its condition
    /// did not match, so it deliberately applied nothing. This is not a failure.
    /// </summary>
    /// <param name="reason">Optional explanation for the trace (e.g. which condition did not match).</param>
    /// <returns>A successful <see cref="RuleResult"/> with outcome <see cref="TraceOutcome.NotApplied"/>.</returns>
    public static RuleResult NotApplied(string? reason = null)
    {
        return new RuleResult(true, []) { Outcome = TraceOutcome.NotApplied, Reason = reason };
    }
}