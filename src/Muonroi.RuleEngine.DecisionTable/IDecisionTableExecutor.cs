using Muonroi.Core.Abstractions.Guards;
using Muonroi.RuleEngine.Abstractions.Execution;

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

    /// <summary>
    /// Unified execution in one call: idempotency key and resource-limit
    /// overrides from <paramref name="options"/>, plus the
    /// <see cref="DecisionTableExecutionResult.Trace"/> explanation tree.
    /// With an idempotency key, concurrent duplicates execute exactly once
    /// and later duplicates replay an isolated copy of the stored result
    /// (same trace id, <see cref="DecisionTableExecutionResult.WasReplayed"/>
    /// set). Executions that error or breach a limit (including timeout) are
    /// returned as a non-matched result whose trace root is
    /// <see cref="TraceOutcome.Error"/> with the reason and an
    /// <c>errorKind</c> metadata entry, and are not stored, so a retry with
    /// the same key re-runs. Caller cancellation still throws.
    /// The default implementation preserves compatibility for existing custom
    /// implementers: with no key and no limit overrides it delegates to
    /// <see cref="ExecuteWithTraceAsync(DecisionTableModel, IReadOnlyDictionary{string, object?}, CancellationToken)"/>;
    /// supplying either requires overriding this method
    /// (<see cref="DecisionTableExecutor"/> does).
    /// </summary>
    /// <param name="table">Decision table to execute.</param>
    /// <param name="inputFacts">Input facts keyed by column name.</param>
    /// <param name="options">Idempotency key and resource-limit overrides for this call.</param>
    /// <param name="cancellationToken">Cancellation token (cancels this caller's wait).</param>
    /// <returns>Execution result with trace and replay metadata populated.</returns>
    async Task<DecisionTableExecutionResult> ExecuteWithTraceAsync(
        DecisionTableModel table,
        IReadOnlyDictionary<string, object?> inputFacts,
        DecisionExecutionOptions options,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(options.IdempotencyKey) || options.Limits is not null)
        {
            MGuard.State(false,
                $"{GetType().FullName} does not support idempotency keys or per-call limits; " +
                "override IDecisionTableExecutor.ExecuteWithTraceAsync(table, inputs, options, ...) " +
                "or call ExecuteWithTraceAsync without options.");
        }

        return await ExecuteWithTraceAsync(table, inputFacts, cancellationToken).ConfigureAwait(false);
    }
}
