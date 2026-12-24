namespace Muonroi.RuleEngine.DecisionTable;

/// <summary>
/// Input for executing a decision table through the common
/// <see cref="IDecisionExecutor{TContext}"/> contract.
/// </summary>
/// <param name="Table">Decision table to execute.</param>
/// <param name="InputFacts">Input facts keyed by input column name.</param>
public sealed record DecisionTableExecutionRequest(
    DecisionTableModel Table,
    IReadOnlyDictionary<string, object?> InputFacts);
