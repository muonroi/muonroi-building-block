namespace Muonroi.RuleEngine.DecisionTable;

/// <summary>
/// Executes decision tables against input facts.
/// </summary>
public interface IDecisionTableExecutor
{
    /// <summary>
    /// Evaluates the specified table against the provided inputs.
    /// </summary>
    /// <param name="table">Decision table to execute.</param>
    /// <param name="inputFacts">Input facts keyed by column name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Execution result containing matches and outputs.</returns>
    Task<DecisionTableExecutionResult> ExecuteAsync(
        DecisionTableModel table,
        IReadOnlyDictionary<string, object?> inputFacts,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Evaluates the table like <see cref="ExecuteAsync"/> and additionally populates
    /// <see cref="DecisionTableExecutionResult.Trace"/> with the explanation tree
    /// (per-row applied / not-applied / skipped, reasons, condition children,
    /// before/after output changes). The default implementation synthesizes a
    /// minimal tree from the plain result so existing implementers keep compiling
    /// unchanged; <see cref="DecisionTableExecutor"/> overrides it with full detail.
    /// </summary>
    /// <param name="table">Decision table to execute.</param>
    /// <param name="inputFacts">Input facts keyed by column name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Execution result with the explanation trace populated.</returns>
    async Task<DecisionTableExecutionResult> ExecuteWithTraceAsync(
        DecisionTableModel table,
        IReadOnlyDictionary<string, object?> inputFacts,
        CancellationToken cancellationToken = default)
    {
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        DecisionTableExecutionResult result = await ExecuteAsync(table, inputFacts, cancellationToken);
        if (result.Trace is not null)
        {
            return result;
        }

        TraceNodeBuilder root = new()
        {
            Code = table.Id,
            Name = table.Name,
            Kind = TraceNodeKind.DecisionTable,
            Outcome = result.Matched ? TraceOutcome.Applied : TraceOutcome.NotApplied,
            Reason = result.Matched
                ? $"Matched row(s): {string.Join(", ", result.MatchedRowIds)}."
                : "No row matched.",
            StartedAt = startedAt,
            Duration = result.EvaluationTime
        };
        root.SetMetadata("hitPolicy", result.HitPolicy.ToString());
        foreach (DecisionTableOutputRow outputRow in result.Outputs)
        {
            Dictionary<string, object?> after = new(inputFacts, StringComparer.OrdinalIgnoreCase);
            foreach ((string key, object? value) in outputRow.Outputs)
            {
                after[key] = value;
            }

            root.AddChild(new TraceNodeBuilder
            {
                Code = outputRow.RowId,
                Kind = TraceNodeKind.DecisionTableRow,
                Outcome = TraceOutcome.Applied,
                StartedAt = startedAt,
                Changes = DecisionTraceDiff.Compute(inputFacts, after)
            }.Build());
        }

        return new DecisionTableExecutionResult
        {
            Matched = result.Matched,
            Outputs = result.Outputs,
            HitPolicy = result.HitPolicy,
            EvaluationTime = result.EvaluationTime,
            MatchedRowIds = result.MatchedRowIds,
            Trace = new DecisionTrace
            {
                Source = GetType().FullName ?? GetType().Name,
                StartedAt = startedAt,
                Duration = result.EvaluationTime,
                Root = root.Build()
            }
        };
    }
}
