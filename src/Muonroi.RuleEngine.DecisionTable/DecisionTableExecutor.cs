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
/// <param name="idempotencyStore">
/// Optional idempotency store for the unified options overload. DI registers
/// a singleton so keys dedupe across requests; a manually constructed
/// executor dedupes within its own lifetime.
/// </param>
public sealed class DecisionTableExecutor(
    IFeelCellEvaluator? feelEvaluator = null,
    RuleExecutionLimits? limits = null,
    IOptions<DecisionTableEngineOptions>? options = null,
    IRuleIdempotencyStore? idempotencyStore = null)
    : IDecisionTableExecutor, IDecisionExecutor<DecisionTableExecutionRequest>
{
    private readonly IFeelCellEvaluator _feelEvaluator =
        feelEvaluator ?? new FullFeelCellEvaluator(new SimplifiedFeelCellEvaluator());

    private readonly RuleExecutionLimits _limits =
        limits ?? options?.Value.ExecutionLimits ?? RuleExecutionLimits.Default;

    private readonly IRuleIdempotencyStore _idempotencyStore =
        idempotencyStore ?? new InMemoryDecisionIdempotencyStore();

    /// <inheritdoc/>
    public string Source => "Muonroi.RuleEngine.DecisionTable.DecisionTableExecutor";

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
        return Task.FromResult(ExecuteCore(
            table, inputFacts, collectTrace: false, _limits, returnErrorsAsResult: false, cancellationToken));
    }

    /// <summary>
    /// Evaluates the decision table like <see cref="ExecuteAsync(DecisionTableModel, IReadOnlyDictionary{string, object?}, CancellationToken)"/> and additionally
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
        return Task.FromResult(ExecuteCore(
            table, inputFacts, collectTrace: true, _limits, returnErrorsAsResult: false, cancellationToken));
    }

    /// <inheritdoc/>
    public async Task<DecisionTableExecutionResult> ExecuteWithTraceAsync(
        DecisionTableModel table,
        IReadOnlyDictionary<string, object?> inputFacts,
        DecisionExecutionOptions options,
        CancellationToken cancellationToken = default)
    {
        MGuard.NotNull(table);
        MGuard.NotNull(inputFacts);
        MGuard.NotNull(options);
        options.Limits?.Validate();
        RuleExecutionLimits limits = options.Limits ?? _limits;

        DecisionTableExecutionResult RunOnce(CancellationToken token) => ExecuteCore(
            table, inputFacts, collectTrace: true, limits, returnErrorsAsResult: true, token);

        if (string.IsNullOrWhiteSpace(options.IdempotencyKey))
        {
            return RunOnce(cancellationToken);
        }

        string scopedKey =
            $"exec-trace-table|{Source}|{table.Id}|{table.Version}|{options.IdempotencyKey}";
        try
        {
            RuleIdempotencyOutcome<DecisionTableExecutionResult> outcome =
                await _idempotencyStore.ExecuteOnceAsync(
                    scopedKey,
                    token =>
                    {
                        DecisionTableExecutionResult result = RunOnce(token);
                        if (result.Trace?.Root.Metadata.ContainsKey(
                                IdempotentDecisionExecution.ErrorKindMetadataKey) == true)
                        {
                            // Error/limit results are returned to every
                            // waiting caller but never stored: retry re-runs.
                            throw new NonCacheableTableResultException(result);
                        }

                        return Task.FromResult(result);
                    },
                    clone: CloneResult,
                    cancellationToken).ConfigureAwait(false);
            return WithReplayed(outcome.Result, outcome.WasReplayed);
        }
        catch (NonCacheableTableResultException failed)
        {
            return WithReplayed(CloneResult(failed.Result), wasReplayed: false);
        }
    }

    private static DecisionTableExecutionResult WithReplayed(
        DecisionTableExecutionResult result, bool wasReplayed) => new()
    {
        Matched = result.Matched,
        Outputs = result.Outputs,
        HitPolicy = result.HitPolicy,
        EvaluationTime = result.EvaluationTime,
        MatchedRowIds = result.MatchedRowIds,
        Trace = result.Trace,
        WasReplayed = wasReplayed
    };

    private static DecisionTableExecutionResult CloneResult(DecisionTableExecutionResult result) => new()
    {
        Matched = result.Matched,
        Outputs = [.. result.Outputs.Select(row => new DecisionTableOutputRow
        {
            RowId = row.RowId,
            Outputs = new Dictionary<string, object?>(row.Outputs, StringComparer.OrdinalIgnoreCase)
        })],
        HitPolicy = result.HitPolicy,
        EvaluationTime = result.EvaluationTime,
        MatchedRowIds = [.. result.MatchedRowIds],
        Trace = result.Trace?.DeepCopy(),
        WasReplayed = result.WasReplayed
    };

    /// <summary>Carries a non-cacheable table result out of the idempotency store without storing it.</summary>
    private sealed class NonCacheableTableResultException(DecisionTableExecutionResult result)
        : MException(
            "RuleEngine:DecisionExecutionFailed",
            result.Trace?.Root.Reason ?? "Decision table execution failed.",
            MExceptionCategory.Infrastructure,
            500)
    {
        public DecisionTableExecutionResult Result { get; } = result;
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

    /// <inheritdoc/>
    public async Task<DecisionExecutionResult> ExecuteAsync(
        DecisionTableExecutionRequest context,
        DecisionExecutionOptions options,
        IReadOnlyDictionary<string, object?>? initialFacts = null,
        CancellationToken cancellationToken = default)
    {
        MGuard.NotNull(context);
        MGuard.NotNull(options);
        Dictionary<string, object?> inputs = new(context.InputFacts, StringComparer.OrdinalIgnoreCase);
        if (initialFacts is not null)
        {
            foreach ((string key, object? value) in initialFacts)
            {
                inputs[key] = value;
            }
        }

        string scopedKey =
            $"exec-trace-table-decision|{Source}|{context.Table.Id}|{context.Table.Version}|{options.IdempotencyKey}";
        return await IdempotentDecisionExecution.ExecuteAsync(
            _idempotencyStore,
            scopedKey,
            options,
            async token =>
            {
                // Inner run carries limits but no key: the helper owns
                // idempotency for this entry point's scope.
                DecisionTableExecutionResult result = await ExecuteWithTraceAsync(
                    context.Table, inputs,
                    new DecisionExecutionOptions { Limits = options.Limits }, token)
                    .ConfigureAwait(false);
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

                bool errored = result.Trace?.Root.Metadata.ContainsKey(
                    IdempotentDecisionExecution.ErrorKindMetadataKey) == true;
                return new DecisionExecutionResult(
                    !errored,
                    facts,
                    MGuard.NotNull(result.Trace),
                    errored ? [MGuard.NotNull(result.Trace).Root.Reason ?? "Decision table execution failed."] : []);
            },
            cancellationToken).ConfigureAwait(false);
    }

    private DecisionTableExecutionResult ExecuteCore(
        DecisionTableModel table,
        IReadOnlyDictionary<string, object?> inputFacts,
        bool collectTrace,
        RuleExecutionLimits limits,
        bool returnErrorsAsResult,
        CancellationToken cancellationToken)
    {
        MGuard.NotNull(table);
        MGuard.NotNull(inputFacts);
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        Stopwatch stopwatch = Stopwatch.StartNew();
        List<RowEvaluation> evaluations = [];
        List<DecisionTableRow> orderedRows = [.. table.Rows.OrderBy(x => x.Order)];
        int nextRowIndex = 0;
        DecisionTableRow? currentRow = null;
        List<ConditionEvaluation> currentConditions = [];
        DateTimeOffset currentRowStartedAt = startedAt;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            limits.Validate();

            if (limits.MaxFacts is { } maxFacts && inputFacts.Count > maxFacts)
            {
                throw new RuleExecutionLimitExceededException(
                    RuleExecutionLimitKind.MaxFacts, maxFacts.ToString(CultureInfo.InvariantCulture),
                    inputFacts.Count.ToString(CultureInfo.InvariantCulture));
            }

            StepCounter steps = new(limits, stopwatch);
            List<(DecisionTableRow Row, IReadOnlyDictionary<string, object?> Outputs)> matchedRows = [];

            for (int rowIndex = 0; rowIndex < orderedRows.Count; rowIndex++)
            {
                nextRowIndex = rowIndex;
                DecisionTableRow row = orderedRows[rowIndex];
                cancellationToken.ThrowIfCancellationRequested();
                steps.CheckTimeout();
                if (!row.IsEnabled)
                {
                    if (collectTrace)
                    {
                        evaluations.Add(new RowEvaluation(row, Matched: false, Outputs: null, Conditions: [],
                            DateTimeOffset.UtcNow, TimeSpan.Zero, Disabled: true));
                    }

                    nextRowIndex = rowIndex + 1;
                    continue;
                }

                DateTimeOffset rowStartedAt = DateTimeOffset.UtcNow;
                currentRow = row;
                currentRowStartedAt = rowStartedAt;
                Stopwatch rowStopwatch = Stopwatch.StartNew();
                List<ConditionEvaluation> conditions = [];
                currentConditions = conditions;
                bool matched = IsMatch(table, row, inputFacts, steps, collectTrace ? conditions : null);
                IReadOnlyDictionary<string, object?>? outputs =
                    matched ? BuildOutputs(table, row, inputFacts, steps) : null;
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

                nextRowIndex = rowIndex + 1;
                currentRow = null;
            }

            (IReadOnlyList<string> matchedRowIds, IReadOnlyList<DecisionTableOutputRow> selectedOutputs) =
                SelectByHitPolicy(table, matchedRows);

            stopwatch.Stop();

            return new DecisionTableExecutionResult
            {
                Matched = matchedRowIds.Count > 0,
                HitPolicy = table.HitPolicy,
                EvaluationTime = stopwatch.Elapsed,
                MatchedRowIds = matchedRowIds,
                Outputs = selectedOutputs,
                Trace = collectTrace
                    ? BuildTrace(table, inputFacts, evaluations, matchedRowIds, selectedOutputs, startedAt, stopwatch.Elapsed)
                    : null
            };
        }
        catch (Exception ex) when (returnErrorsAsResult && collectTrace
                                   && !cancellationToken.IsCancellationRequested)
        {
            // Unified path: error/limit/timeout (incl. hit-policy violations)
            // returns a non-matched result whose trace shows rows evaluated
            // so far, the rest skipped, and an Error root with errorKind;
            // the caller layer does not cache it, so a retry re-runs.
            stopwatch.Stop();
            string errorKind = ex is RuleExecutionLimitExceededException limit
                ? (limit.Kind == RuleExecutionLimitKind.Timeout
                    ? IdempotentDecisionExecution.TimeoutErrorKind
                    : IdempotentDecisionExecution.LimitExceededErrorKind)
                : IdempotentDecisionExecution.ExecutionErrorKind;
            int firstSkippedIndex = nextRowIndex;
            if (currentRow is not null && evaluations.All(e => e.Row.Id != currentRow.Id))
            {
                // Aborted mid-row (e.g. step limit): keep the conditions that
                // were evaluated so the trace shows how far the row got.
                evaluations.Add(new RowEvaluation(currentRow, Matched: false, Outputs: null,
                    currentConditions, currentRowStartedAt, stopwatch.Elapsed, Disabled: false,
                    SkipReason: $"Execution aborted while evaluating this row: {ex.Message}"));
                firstSkippedIndex = nextRowIndex + 1;
            }

            for (int i = firstSkippedIndex; i < orderedRows.Count; i++)
            {
                evaluations.Add(new RowEvaluation(orderedRows[i], Matched: false, Outputs: null,
                    Conditions: [], DateTimeOffset.UtcNow, TimeSpan.Zero, Disabled: false,
                    SkipReason: $"Execution aborted before this row was evaluated: {ex.Message}"));
            }

            return new DecisionTableExecutionResult
            {
                Matched = false,
                HitPolicy = table.HitPolicy,
                EvaluationTime = stopwatch.Elapsed,
                MatchedRowIds = [],
                Outputs = [],
                Trace = BuildTrace(
                    table, inputFacts, evaluations, [], [], startedAt, stopwatch.Elapsed,
                    errorKind, ex.Message)
            };
        }
    }

    private DecisionTrace BuildTrace(
        DecisionTableModel table,
        IReadOnlyDictionary<string, object?> inputFacts,
        List<RowEvaluation> evaluations,
        IReadOnlyList<string> matchedRowIds,
        IReadOnlyList<DecisionTableOutputRow> selectedOutputs,
        DateTimeOffset startedAt,
        TimeSpan duration,
        string? errorKind = null,
        string? errorMessage = null)
    {
        // Aggregation hit policies return one synthetic output row while
        // MatchedRowIds lists every contributing row; a row node is
        // "selected" when its id contributed, and root changes reflect the
        // final (possibly aggregated) outputs.
        HashSet<string> selectedRowIds = new(matchedRowIds, StringComparer.Ordinal);

        Dictionary<string, object?> merged = new(inputFacts, StringComparer.OrdinalIgnoreCase);
        foreach (DecisionTableOutputRow outputRow in selectedOutputs)
        {
            foreach ((string key, object? value) in outputRow.Outputs)
            {
                merged[key] = value;
            }
        }

        TraceNodeBuilder root = new()
        {
            Code = table.Id,
            Name = table.Name,
            Kind = TraceNodeKind.DecisionTable,
            Outcome = errorKind is not null
                ? TraceOutcome.Error
                : matchedRowIds.Count > 0 ? TraceOutcome.Applied : TraceOutcome.NotApplied,
            Reason = errorKind is not null
                ? errorMessage
                : matchedRowIds.Count > 0
                    ? $"Hit policy {table.HitPolicy} selected row(s): {string.Join(", ", matchedRowIds)}."
                    : "No row matched.",
            StartedAt = startedAt,
            Duration = duration,
            Changes = DecisionTraceDiff.Compute(inputFacts, merged)
        };
        root.SetMetadata("hitPolicy", table.HitPolicy.ToString());
        if (errorKind is not null)
        {
            root.SetMetadata(IdempotentDecisionExecution.ErrorKindMetadataKey, errorKind);
        }
        root.SetMetadata("version", table.Version.ToString(CultureInfo.InvariantCulture));

        foreach (RowEvaluation evaluation in evaluations)
        {
            root.AddChild(BuildRowNode(table, inputFacts, evaluation, selectedRowIds.Contains(evaluation.Row.Id)));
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
        if (evaluation.SkipReason is not null)
        {
            outcome = TraceOutcome.Skipped;
            reason = evaluation.SkipReason;
        }
        else if (evaluation.Disabled)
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
        StepCounter steps,
        List<ConditionEvaluation>? conditions)
    {
        int count = Math.Min(row.InputCells.Count, table.InputColumns.Count);
        for (int i = 0; i < count; i++)
        {
            DecisionTableColumn column = table.InputColumns[i];
            DecisionTableCell cell = row.InputCells[i];
            steps.Step(cell.Expression);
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

    private sealed record ConditionEvaluation(string ColumnName, string Expression, object? Actual, bool Matched);

    private sealed record RowEvaluation(
        DecisionTableRow Row,
        bool Matched,
        IReadOnlyDictionary<string, object?>? Outputs,
        List<ConditionEvaluation> Conditions,
        DateTimeOffset StartedAt,
        TimeSpan Duration,
        bool Disabled,
        string? SkipReason = null);
}
