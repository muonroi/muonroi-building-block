namespace Muonroi.RuleEngine.Abstractions.Models;

/// <summary>
/// Defines the hit policies for raw decision tables (legacy/import support).
/// </summary>
public enum RawHitPolicy
{
    /// <summary>
    /// The first rule that matches is used.
    /// </summary>
    First,

    /// <summary>
    /// Only one rule should match; otherwise, an error occurs.
    /// </summary>
    Unique,

    /// <summary>
    /// Multiple rules may match only when they all produce identical outputs;
    /// otherwise, an error occurs. (DMN "ANY".)
    /// </summary>
    Any,

    /// <summary>
    /// Collect the outputs of every matched rule. (DMN "COLLECT".)
    /// </summary>
    Collect,

    /// <summary>
    /// Select the matched rule with the highest priority (lowest order).
    /// (DMN "PRIORITY".)
    /// </summary>
    Priority,

    /// <summary>
    /// Collect the outputs of every matched rule in rule order.
    /// (DMN "RULE ORDER".)
    /// </summary>
    RuleOrder,

    /// <summary>
    /// Collect the outputs of every matched rule ordered by output values.
    /// (DMN "OUTPUT ORDER".)
    /// </summary>
    OutputOrder,

    /// <summary>Collect matched outputs aggregated by sum. (DMN "COLLECT" + SUM.)</summary>
    CollectSum,

    /// <summary>Collect matched outputs aggregated by minimum. (DMN "COLLECT" + MIN.)</summary>
    CollectMin,

    /// <summary>Collect matched outputs aggregated by maximum. (DMN "COLLECT" + MAX.)</summary>
    CollectMax,

    /// <summary>Collect matched outputs aggregated by count. (DMN "COLLECT" + COUNT.)</summary>
    CollectCount
}

/// <summary>
/// Represents a single rule in a raw decision table.
/// </summary>
/// <param name="Inputs">The input values for the rule.</param>
/// <param name="Outputs">The output values for the rule.</param>
public record RawDecisionRule(Dictionary<string, string> Inputs, Dictionary<string, string> Outputs);

/// <summary>
/// Represents a raw decision table structure for import/export operations.
/// </summary>
public class RawDecisionTable
{
    /// <summary>
    /// Gets or sets the hit policy for the decision table.
    /// </summary>
    public RawHitPolicy HitPolicy { get; set; }

    /// <summary>
    /// Gets the list of input headers.
    /// </summary>
    public List<string> InputHeaders { get; } = [];

    /// <summary>
    /// Gets the list of output headers.
    /// </summary>
    public List<string> OutputHeaders { get; } = [];

    /// <summary>
    /// Gets the list of rules in the decision table.
    /// </summary>
    public List<RawDecisionRule> Rules { get; } = [];

    /// <summary>
    /// Gets the list of warnings generated during import.
    /// </summary>
    public List<string> Warnings { get; } = [];
}
