namespace Muonroi.RuleEngine.DecisionTable;

/// <summary>
/// Executes a decision table against a set of input facts.
/// </summary>
/// <param name="feelEvaluator">Optional FEEL evaluator for input expressions.</param>
public sealed class DecisionTableExecutor(IFeelCellEvaluator? feelEvaluator = null)
    : IDecisionTableExecutor, IDecisionExecutor<DecisionTableExecutionRequest>
{
    private readonly IFeelCellEvaluator _feelEvaluator =
        feelEvaluator ?? new FullFeelCellEvaluator(new SimplifiedFeelCellEvaluator());

    /// <inheritdoc/>
    public string Source => "Muonroi.RuleEngine.DecisionTable.DecisionTableExecutor";

    /// <summary>
    /// Evaluates the decision table and returns matched rows and outputs.
    /// </summary>
    /// <param name="table">Decision table to execute.</param>
    /// <param name="inputFacts">Input facts keyed by column name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Execution result containing matches and outputs.</returns>
    public Task<DecisionTableExecutionResult> ExecuteAsync(
        DecisionTableModel table,
        IReadOnlyDictionary<string, object?> inputFacts,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(ExecuteCore(table, inputFacts, collectTrace: false, cancellationToken));
    }

    /// <summary>
    /// Evaluates the decision table like <see cref="ExecuteAsync"/> and additionally
    /// populates <see cref="DecisionTableExecutionResult.Trace"/>: one node per row
    /// (applied / not-applied with the first failing condition / skipped when disabled
    /// or matched-but-not-selected by the hit policy), condition children per evaluated
    /// input cell, and before/after output changes. Condition evaluation short-circuits
    /// at the first non-matching cell, exactly like plain execution, so later cells of
    /// a non-matching row have no condition node.
    /// </summary>
    /// <param name="table">Decision table to execute.</param>
    /// <param name="inputFacts">Input facts keyed by column name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Execution result with the explanation trace populated.</returns>
    public Task<DecisionTableExecutionResult> ExecuteWithTraceAsync(
        DecisionTableModel table,
        IReadOnlyDictionary<string, object?> inputFacts,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(ExecuteCore(table, inputFacts, collectTrace: true, cancellationToken));
    }

    /// <inheritdoc/>
    public async Task<DecisionExecutionResult> ExecuteWithTraceAsync(
        DecisionTableExecutionRequest context,
        IReadOnlyDictionary<string, object?>? initialFacts = null,
        CancellationToken cancellationToken = default)
    {
        Dictionary<string, object?> inputs = new(context.InputFacts, StringComparer.OrdinalIgnoreCase);
        if (initialFacts is not null)
        {
            foreach ((string key, object? value) in initialFacts)
            {
                inputs[key] = value;
            }
        }

        DecisionTableExecutionResult result = await ExecuteWithTraceAsync(context.Table, inputs, cancellationToken);
        FactBag facts = new();
        foreach ((string key, object? value) in inputs)
        {
            facts.Set<object?>(key, value);
        }

        foreach (DecisionTableOutputRow outputRow in result.Outputs)
        {
            foreach ((string key, object? value) in outputRow.Outputs)
            {
                facts.Set<object?>(key, value);
            }
        }

        // IsSuccess means "executed without error"; whether a row applied is in the trace.
        return new DecisionExecutionResult(true, facts, MGuard.NotNull(result.Trace), []);
    }

    private DecisionTableExecutionResult ExecuteCore(
        DecisionTableModel table,
        IReadOnlyDictionary<string, object?> inputFacts,
        bool collectTrace,
        CancellationToken cancellationToken)
    {
        MGuard.NotNull(table);
        MGuard.NotNull(inputFacts);
        cancellationToken.ThrowIfCancellationRequested();

        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        Stopwatch stopwatch = Stopwatch.StartNew();
        List<RowEvaluation> evaluations = [];
        List<(DecisionTableRow Row, IReadOnlyDictionary<string, object?> Outputs)> matchedRows = [];

        foreach (DecisionTableRow row in table.Rows.OrderBy(x => x.Order))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!row.IsEnabled)
            {
                if (collectTrace)
                {
                    evaluations.Add(new RowEvaluation(row, Matched: false, Outputs: null, Conditions: [],
                        DateTimeOffset.UtcNow, TimeSpan.Zero, Disabled: true));
                }

                continue;
            }

            DateTimeOffset rowStartedAt = DateTimeOffset.UtcNow;
            Stopwatch rowStopwatch = Stopwatch.StartNew();
            List<ConditionEvaluation> conditions = [];
            bool matched = IsMatch(table, row, inputFacts, collectTrace ? conditions : null);
            IReadOnlyDictionary<string, object?>? outputs = matched ? BuildOutputs(table, row, inputFacts) : null;
            rowStopwatch.Stop();
            if (matched)
            {
                matchedRows.Add((row, MGuard.NotNull(outputs)));
            }

            if (collectTrace)
            {
                evaluations.Add(new RowEvaluation(row, matched, outputs, conditions,
                    rowStartedAt, rowStopwatch.Elapsed, Disabled: false));
            }
        }

        IReadOnlyList<(DecisionTableRow Row, IReadOnlyDictionary<string, object?> Outputs)> selected =
            SelectByHitPolicy(table.HitPolicy, matchedRows);

        stopwatch.Stop();

        return new DecisionTableExecutionResult
        {
            Matched = selected.Count > 0,
            HitPolicy = table.HitPolicy,
            EvaluationTime = stopwatch.Elapsed,
            MatchedRowIds = [.. selected.Select(x => x.Row.Id)],
            Outputs = [.. selected.Select(x => new DecisionTableOutputRow
            {
                RowId = x.Row.Id,
                Outputs = x.Outputs
            })],
            Trace = collectTrace
                ? BuildTrace(table, inputFacts, evaluations, selected, startedAt, stopwatch.Elapsed)
                : null
        };
    }

    private DecisionTrace BuildTrace(
        DecisionTableModel table,
        IReadOnlyDictionary<string, object?> inputFacts,
        List<RowEvaluation> evaluations,
        IReadOnlyList<(DecisionTableRow Row, IReadOnlyDictionary<string, object?> Outputs)> selected,
        DateTimeOffset startedAt,
        TimeSpan duration)
    {
        HashSet<DecisionTableRow> selectedRows = new(ReferenceEqualityComparer.Instance);
        foreach ((DecisionTableRow row, _) in selected)
        {
            selectedRows.Add(row);
        }

        Dictionary<string, object?> merged = new(inputFacts, StringComparer.OrdinalIgnoreCase);
        foreach ((_, IReadOnlyDictionary<string, object?> outputs) in selected)
        {
            foreach ((string key, object? value) in outputs)
            {
                merged[key] = value;
            }
        }

        TraceNodeBuilder root = new()
        {
            Code = table.Id,
            Name = table.Name,
            Kind = TraceNodeKind.DecisionTable,
            Outcome = selected.Count > 0 ? TraceOutcome.Applied : TraceOutcome.NotApplied,
            Reason = selected.Count > 0
                ? $"Hit policy {table.HitPolicy} selected row(s): {string.Join(", ", selected.Select(x => x.Row.Id))}."
                : "No row matched.",
            StartedAt = startedAt,
            Duration = duration,
            Changes = DecisionTraceDiff.Compute(inputFacts, merged)
        };
        root.SetMetadata("hitPolicy", table.HitPolicy.ToString());
        root.SetMetadata("version", table.Version.ToString(CultureInfo.InvariantCulture));

        foreach (RowEvaluation evaluation in evaluations)
        {
            root.AddChild(BuildRowNode(table, inputFacts, evaluation, selectedRows.Contains(evaluation.Row)));
        }

        return new DecisionTrace
        {
            Source = Source,
            StartedAt = startedAt,
            Duration = duration,
            Root = root.Build()
        };
    }

    private static TraceNode BuildRowNode(
        DecisionTableModel table,
        IReadOnlyDictionary<string, object?> inputFacts,
        RowEvaluation evaluation,
        bool selected)
    {
        TraceOutcome outcome;
        string reason;
        IReadOnlyList<TraceValueChange> changes = [];
        if (evaluation.Disabled)
        {
            outcome = TraceOutcome.Skipped;
            reason = "Row is disabled.";
        }
        else if (!evaluation.Matched)
        {
            outcome = TraceOutcome.NotApplied;
            ConditionEvaluation? failing = evaluation.Conditions.LastOrDefault(x => !x.Matched);
            reason = failing is null
                ? "Row did not match."
                : $"Condition on '{failing.ColumnName}' did not match: expression '{failing.Expression}' " +
                  $"against value '{FormatValue(failing.Actual)}'.";
        }
        else if (!selected)
        {
            outcome = TraceOutcome.Skipped;
            reason = $"Row matched but hit policy {table.HitPolicy} selected another row.";
        }
        else
        {
            outcome = TraceOutcome.Applied;
            reason = $"All conditions matched; selected by hit policy {table.HitPolicy}.";
            Dictionary<string, object?> after = new(inputFacts, StringComparer.OrdinalIgnoreCase);
            foreach ((string key, object? value) in MGuard.NotNull(evaluation.Outputs))
            {
                after[key] = value;
            }

            changes = DecisionTraceDiff.Compute(inputFacts, after);
        }

        TraceNodeBuilder builder = new()
        {
            Code = evaluation.Row.Id,
            Name = evaluation.Row.Description,
            Kind = TraceNodeKind.DecisionTableRow,
            Outcome = outcome,
            Reason = reason,
            StartedAt = evaluation.StartedAt,
            Duration = evaluation.Duration,
            Changes = changes
        };
        builder.SetMetadata("order", evaluation.Row.Order.ToString(CultureInfo.InvariantCulture));
        if (evaluation.Matched && evaluation.Outputs is not null)
        {
            builder.SetMetadata("outputs",
                string.Join(", ", evaluation.Outputs.Select(x => $"{x.Key}={FormatValue(x.Value)}")));
        }

        foreach (ConditionEvaluation condition in evaluation.Conditions)
        {
            TraceNodeBuilder conditionNode = new()
            {
                Code = condition.ColumnName,
                Kind = TraceNodeKind.Condition,
                Outcome = condition.Matched ? TraceOutcome.Applied : TraceOutcome.NotApplied,
                Reason = condition.Matched
                    ? $"Expression '{condition.Expression}' matched value '{FormatValue(condition.Actual)}'."
                    : $"Expression '{condition.Expression}' did not match value '{FormatValue(condition.Actual)}'.",
                StartedAt = evaluation.StartedAt
            };
            conditionNode.SetMetadata("expression", condition.Expression);
            conditionNode.SetMetadata("actual", FormatValue(condition.Actual));
            builder.AddChild(conditionNode.Build());
        }

        return builder.Build();
    }

    private static string FormatValue(object? value) =>
        value switch
        {
            null => "<null>",
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "<null>"
        };

    private bool IsMatch(
        DecisionTableModel table,
        DecisionTableRow row,
        IReadOnlyDictionary<string, object?> inputFacts,
        List<ConditionEvaluation>? conditions)
    {
        int count = Math.Min(row.InputCells.Count, table.InputColumns.Count);
        for (int i = 0; i < count; i++)
        {
            DecisionTableColumn column = table.InputColumns[i];
            DecisionTableCell cell = row.InputCells[i];
            inputFacts.TryGetValue(column.Name, out object? actual);
            bool matched = _feelEvaluator.Evaluate(cell.Expression, actual, column.DataType);
            conditions?.Add(new ConditionEvaluation(column.Name, cell.Expression, actual, matched));
            if (!matched)
            {
                return false;
            }
        }

        return true;
    }

    private static IReadOnlyDictionary<string, object?> BuildOutputs(
        DecisionTableModel table,
        DecisionTableRow row,
        IReadOnlyDictionary<string, object?> inputFacts)
    {
        Dictionary<string, object?> variables = new(inputFacts, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, object?> outputs = new(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < row.OutputCells.Count && i < table.OutputColumns.Count; i++)
        {
            DecisionTableColumn column = table.OutputColumns[i];
            DecisionTableCell cell = row.OutputCells[i];
            object? value = DecisionTableExpressionEvaluator.EvaluateOutput(cell.Expression, variables, column.DataType);
            outputs[column.Name] = value;
            variables[column.Name] = value;
        }

        return outputs;
    }

    private static IReadOnlyList<(DecisionTableRow Row, IReadOnlyDictionary<string, object?> Outputs)> SelectByHitPolicy(
        HitPolicy hitPolicy,
        IReadOnlyList<(DecisionTableRow Row, IReadOnlyDictionary<string, object?> Outputs)> matches)
    {
        if (matches.Count == 0)
        {
            return [];
        }

        if (hitPolicy == HitPolicy.Unique)
        {
            MGuard.State(matches.Count <= 1, $"Hit policy '{HitPolicy.Unique}' requires a single match, but found {matches.Count}.");
        }

        return hitPolicy switch
        {
            HitPolicy.First => [matches[0]],
            HitPolicy.Unique => [matches[0]],
            HitPolicy.Collect => [.. matches],
            HitPolicy.Priority => [matches.OrderBy(x => x.Row.Order).First()],
            _ => [matches[0]]
        };
    }

    private sealed record ConditionEvaluation(string ColumnName, string Expression, object? Actual, bool Matched);

    private sealed record RowEvaluation(
        DecisionTableRow Row,
        bool Matched,
        IReadOnlyDictionary<string, object?>? Outputs,
        List<ConditionEvaluation> Conditions,
        DateTimeOffset StartedAt,
        TimeSpan Duration,
        bool Disabled);
}
