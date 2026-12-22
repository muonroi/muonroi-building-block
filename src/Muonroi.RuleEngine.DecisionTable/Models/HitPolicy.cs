namespace Muonroi.RuleEngine.DecisionTable.Models;

/// <summary>
/// Determines how multiple matched rows are handled. Mirrors the DMN hit
/// policies: UNIQUE, ANY, PRIORITY, FIRST, RULE ORDER, OUTPUT ORDER and
/// COLLECT (optionally aggregated by SUM/MIN/MAX/COUNT).
/// </summary>
/// <remarks>
/// Member order is part of the persisted contract for numeric payloads, so
/// new members are only ever appended.
/// </remarks>
public enum HitPolicy
{
    /// <summary>Take the first matched row.</summary>
    First,
    /// <summary>Require exactly one match.</summary>
    Unique,
    /// <summary>Collect all matched rows.</summary>
    Collect,
    /// <summary>Select match based on priority order.</summary>
    Priority,
    /// <summary>Collect all matched rows ordered by their output values (DMN OUTPUT ORDER).</summary>
    OutputOrder,
    /// <summary>Aggregate numeric outputs by sum.</summary>
    CollectSum,
    /// <summary>Aggregate numeric outputs by minimum.</summary>
    CollectMin,
    /// <summary>Aggregate numeric outputs by maximum.</summary>
    CollectMax,
    /// <summary>Aggregate matched rows by count (DMN COLLECT + COUNT).</summary>
    CollectCount,
    /// <summary>
    /// Multiple rows may match only when they all produce identical outputs;
    /// differing outputs are an error (DMN ANY).
    /// </summary>
    Any,
    /// <summary>Collect all matched rows in rule (row order) sequence (DMN RULE ORDER).</summary>
    RuleOrder
}
