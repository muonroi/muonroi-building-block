using Muonroi.RuleEngine.Abstractions.Execution;
using Muonroi.RuleEngine.Abstractions.Exceptions;

namespace Muonroi.RuleEngine.DecisionTable;

/// <summary>
/// Executes a decision table against a set of input facts, applying the
/// table's DMN hit policy to the matched rows.
/// </summary>
/// <param name="feelEvaluator">Optional FEEL evaluator for input expressions.</param>
/// <param name="limits">
/// Optional resource limits (timeout, max cell-evaluation steps, max input
/// facts, max expression length). Takes precedence over
/// <see cref="DecisionTableEngineOptions.ExecutionLimits"/>; when neither is
/// supplied, <see cref="RuleExecutionLimits.Default"/> applies.
/// </param>
/// <param name="options">Optional engine options carrying configured limits.</param>
public sealed class DecisionTableExecutor(
    IFeelCellEvaluator? feelEvaluator = null,
    RuleExecutionLimits? limits = null,
    IOptions<DecisionTableEngineOptions>? options = null) : IDecisionTableExecutor
{
    private readonly IFeelCellEvaluator _feelEvaluator =
        feelEvaluator ?? new FullFeelCellEvaluator(new SimplifiedFeelCellEvaluator());

    private readonly RuleExecutionLimits _limits =
        limits ?? options?.Value.ExecutionLimits ?? RuleExecutionLimits.Default;

    /// <summary>
    /// Evaluates the decision table and returns matched rows and outputs.
    /// </summary>
    /// <param name="table">Decision table to execute.</param>
    /// <param name="inputFacts">Input facts keyed by column name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Execution result containing matches and outputs.</returns>
    /// <exception cref="RuleExecutionLimitExceededException">
    /// A configured resource limit (timeout, steps, facts, expression length) was exceeded.
    /// </exception>
    /// <remarks>
    /// Hit-policy violations (UNIQUE/ANY with conflicting matches, Collect
    /// aggregation over non-numeric outputs, unknown policy value) throw via
    /// <c>MGuard.State</c>, consistent with the existing UNIQUE behaviour.
    /// </remarks>
    public Task<DecisionTableExecutionResult> ExecuteAsync(
        DecisionTableModel table,
        IReadOnlyDictionary<string, object?> inputFacts,
        CancellationToken cancellationToken = default)
    {
        MGuard.NotNull(table);
        MGuard.NotNull(inputFacts);
        cancellationToken.ThrowIfCancellationRequested();
        _limits.Validate();

        if (_limits.MaxFacts is { } maxFacts && inputFacts.Count > maxFacts)
        {
            throw new RuleExecutionLimitExceededException(
                RuleExecutionLimitKind.MaxFacts, maxFacts.ToString(CultureInfo.InvariantCulture),
                inputFacts.Count.ToString(CultureInfo.InvariantCulture));
        }

        Stopwatch stopwatch = Stopwatch.StartNew();
        StepCounter steps = new(_limits, stopwatch);
        List<(DecisionTableRow Row, IReadOnlyDictionary<string, object?> Outputs)> matchedRows = [];

        foreach (DecisionTableRow row in table.Rows
                     .Where(x => x.IsEnabled)
                     .OrderBy(x => x.Order))
        {
            cancellationToken.ThrowIfCancellationRequested();
            steps.CheckTimeout();
            if (!IsMatch(table, row, inputFacts, steps))
            {
                continue;
            }

            matchedRows.Add((row, BuildOutputs(table, row, inputFacts, steps)));
        }

        (IReadOnlyList<string> matchedRowIds, IReadOnlyList<DecisionTableOutputRow> outputs) =
            SelectByHitPolicy(table, matchedRows);

        stopwatch.Stop();

        DecisionTableExecutionResult result = new()
        {
            Matched = matchedRowIds.Count > 0,
            HitPolicy = table.HitPolicy,
            EvaluationTime = stopwatch.Elapsed,
            MatchedRowIds = matchedRowIds,
            Outputs = outputs
        };

        return Task.FromResult(result);
    }

    private bool IsMatch(
        DecisionTableModel table,
        DecisionTableRow row,
        IReadOnlyDictionary<string, object?> inputFacts,
        StepCounter steps)
    {
        int count = Math.Min(row.InputCells.Count, table.InputColumns.Count);
        for (int i = 0; i < count; i++)
        {
            DecisionTableColumn column = table.InputColumns[i];
            DecisionTableCell cell = row.InputCells[i];
            steps.Step(cell.Expression);
            inputFacts.TryGetValue(column.Name, out object? actual);
            if (!_feelEvaluator.Evaluate(cell.Expression, actual, column.DataType))
            {
                return false;
            }
        }

        return true;
    }

    private static IReadOnlyDictionary<string, object?> BuildOutputs(
        DecisionTableModel table,
        DecisionTableRow row,
        IReadOnlyDictionary<string, object?> inputFacts,
        StepCounter steps)
    {
        Dictionary<string, object?> variables = new(inputFacts, StringComparer.OrdinalIgnoreCase);
        Dictionary<string, object?> outputs = new(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < row.OutputCells.Count && i < table.OutputColumns.Count; i++)
        {
            DecisionTableColumn column = table.OutputColumns[i];
            DecisionTableCell cell = row.OutputCells[i];
            steps.Step(cell.Expression);
            object? value = DecisionTableExpressionEvaluator.EvaluateOutput(cell.Expression, variables, column.DataType);
            outputs[column.Name] = value;
            variables[column.Name] = value;
        }

        return outputs;
    }

    /// <summary>
    /// Applies the DMN hit policy. Aggregation policies return one synthetic
    /// output row (empty <see cref="DecisionTableOutputRow.RowId"/>) while
    /// <c>MatchedRowIds</c> still lists every contributing row, so callers
    /// can audit which rules fed the amount.
    /// </summary>
    private static (IReadOnlyList<string> MatchedRowIds, IReadOnlyList<DecisionTableOutputRow> Outputs)
        SelectByHitPolicy(
            DecisionTableModel table,
            IReadOnlyList<(DecisionTableRow Row, IReadOnlyDictionary<string, object?> Outputs)> matches)
    {
        if (matches.Count == 0)
        {
            return ([], []);
        }

        switch (table.HitPolicy)
        {
            case HitPolicy.First:
            case HitPolicy.Priority:
                // Matches are already in ascending row Order, so the first is
                // both FIRST and the highest-priority row. DMN PRIORITY ranks
                // by output priority list; the model carries no such list, so
                // row order is the priority order (documented limitation).
                return Single(matches[0]);

            case HitPolicy.Unique:
                MGuard.State(
                    matches.Count <= 1,
                    $"Hit policy '{HitPolicy.Unique}' requires a single match, but found {matches.Count}.");
                return Single(matches[0]);

            case HitPolicy.Any:
                for (int i = 1; i < matches.Count; i++)
                {
                    MGuard.State(
                        OutputsEqual(matches[0].Outputs, matches[i].Outputs),
                        $"Hit policy '{HitPolicy.Any}' requires identical outputs from all matches, " +
                        $"but rows '{matches[0].Row.Id}' and '{matches[i].Row.Id}' differ.");
                }

                return Single(matches[0]);

            case HitPolicy.Collect:
            case HitPolicy.RuleOrder:
                // Matches are collected in ascending row Order, which is
                // exactly RULE ORDER; plain COLLECT keeps the same stable order.
                return Many(matches);

            case HitPolicy.OutputOrder:
                return Many([.. matches
                    .OrderBy(x => x, Comparer<(DecisionTableRow Row, IReadOnlyDictionary<string, object?> Outputs)>
                        .Create((a, b) => CompareByOutputs(table, a, b)))]);

            case HitPolicy.CollectSum:
            case HitPolicy.CollectMin:
            case HitPolicy.CollectMax:
            case HitPolicy.CollectCount:
                return Aggregate(table, matches);

            default:
                MGuard.State(false, $"Unknown hit policy '{table.HitPolicy}'.");
                return Single(matches[0]); // unreachable: MGuard.State(false, ...) always throws
        }
    }

    private static (IReadOnlyList<string>, IReadOnlyList<DecisionTableOutputRow>) Single(
        (DecisionTableRow Row, IReadOnlyDictionary<string, object?> Outputs) match) =>
        ([match.Row.Id], [new DecisionTableOutputRow { RowId = match.Row.Id, Outputs = match.Outputs }]);

    private static (IReadOnlyList<string>, IReadOnlyList<DecisionTableOutputRow>) Many(
        IReadOnlyList<(DecisionTableRow Row, IReadOnlyDictionary<string, object?> Outputs)> matches) =>
        ([.. matches.Select(x => x.Row.Id)],
         [.. matches.Select(x => new DecisionTableOutputRow { RowId = x.Row.Id, Outputs = x.Outputs })]);

    private static (IReadOnlyList<string>, IReadOnlyList<DecisionTableOutputRow>) Aggregate(
        DecisionTableModel table,
        IReadOnlyList<(DecisionTableRow Row, IReadOnlyDictionary<string, object?> Outputs)> matches)
    {
        Dictionary<string, object?> aggregated = new(StringComparer.OrdinalIgnoreCase);

        foreach (DecisionTableColumn column in table.OutputColumns)
        {
            if (table.HitPolicy == HitPolicy.CollectCount)
            {
                aggregated[column.Name] = matches.Count;
                continue;
            }

            decimal? acc = null;
            foreach ((DecisionTableRow row, IReadOnlyDictionary<string, object?> outputs) in matches)
            {
                outputs.TryGetValue(column.Name, out object? raw);
                bool numeric = RuleNumericValue.TryToDecimal(raw, out decimal value);
                MGuard.State(
                    numeric,
                    $"Hit policy '{table.HitPolicy}' can only aggregate numeric outputs, " +
                    $"but column '{column.Name}' produced '{raw ?? "<null>"}' in row '{row.Id}'.");

                acc = acc is null
                    ? value
                    : table.HitPolicy switch
                    {
                        HitPolicy.CollectSum => acc.Value + value,
                        HitPolicy.CollectMin => Math.Min(acc.Value, value),
                        _ => Math.Max(acc.Value, value)
                    };
            }

            aggregated[column.Name] = acc;
        }

        return ([.. matches.Select(x => x.Row.Id)],
                [new DecisionTableOutputRow { RowId = string.Empty, Outputs = aggregated }]);
    }

    private static bool OutputsEqual(
        IReadOnlyDictionary<string, object?> left,
        IReadOnlyDictionary<string, object?> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        foreach ((string key, object? value) in left)
        {
            if (!right.TryGetValue(key, out object? other) || !RuleNumericValue.ValuesEqual(value, other))
            {
                return false;
            }
        }

        return true;
    }

    private static int CompareByOutputs(
        DecisionTableModel table,
        (DecisionTableRow Row, IReadOnlyDictionary<string, object?> Outputs) a,
        (DecisionTableRow Row, IReadOnlyDictionary<string, object?> Outputs) b)
    {
        foreach (DecisionTableColumn column in table.OutputColumns)
        {
            a.Outputs.TryGetValue(column.Name, out object? av);
            b.Outputs.TryGetValue(column.Name, out object? bv);
            int cmp = RuleNumericValue.CompareValues(av, bv);
            if (cmp != 0)
            {
                return cmp;
            }
        }

        // Stable, deterministic tie-break: rule order.
        return a.Row.Order.CompareTo(b.Row.Order);
    }

    /// <summary>Counts cell evaluations and enforces step/expression/timeout limits.</summary>
    private sealed class StepCounter(RuleExecutionLimits limits, Stopwatch stopwatch)
    {
        private int _steps;

        public void Step(string? expression)
        {
            if (limits.MaxExpressionLength is { } maxLength && expression is { Length: > 0 } &&
                expression.Length > maxLength)
            {
                throw new RuleExecutionLimitExceededException(
                    RuleExecutionLimitKind.MaxExpressionLength,
                    maxLength.ToString(CultureInfo.InvariantCulture),
                    expression.Length.ToString(CultureInfo.InvariantCulture));
            }

            _steps++;
            if (limits.MaxSteps is { } maxSteps && _steps > maxSteps)
            {
                throw new RuleExecutionLimitExceededException(
                    RuleExecutionLimitKind.MaxSteps,
                    maxSteps.ToString(CultureInfo.InvariantCulture),
                    _steps.ToString(CultureInfo.InvariantCulture));
            }

            CheckTimeout();
        }

        public void CheckTimeout()
        {
            if (limits.Timeout is { } timeout && stopwatch.Elapsed > timeout)
            {
                throw new RuleExecutionLimitExceededException(
                    RuleExecutionLimitKind.Timeout,
                    timeout.ToString(),
                    stopwatch.Elapsed.ToString());
            }
        }
    }
}
