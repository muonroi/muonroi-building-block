using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Core.Abstractions.Guards;

namespace Muonroi.RuleEngine.Abstractions.Execution;

/// <summary>
/// Signals that a decision execution produced a result (with its explanation
/// trace) that must be returned to the caller but must <b>not</b> be stored
/// under the idempotency key — e.g. a resource-limit breach, a timeout, or a
/// rule that threw — so a retry with the same key re-runs instead of
/// replaying the failure. <see cref="IdempotentDecisionExecution"/> converts
/// it back into a plain result; it is not meant to escape to end callers.
/// </summary>
/// <param name="result">The non-cacheable execution result, trace included.</param>
public sealed class DecisionExecutionFailedException(DecisionExecutionResult result)
    : MException(
        "RuleEngine:DecisionExecutionFailed",
        result.Errors.Count > 0 ? string.Join("; ", result.Errors) : "Decision execution failed.",
        MExceptionCategory.Infrastructure,
        500)
{
    /// <summary>The execution result that must not be cached.</summary>
    public DecisionExecutionResult Result { get; } = result;
}

/// <summary>
/// Shared implementation of the unified idempotency + trace contract used by
/// every bundled engine (Core orchestrator, decision table, Runtime), so
/// replay / concurrent-once / clone-isolation / error semantics stay identical
/// whichever engine ran the decision. Custom engines implementing
/// <see cref="IDecisionExecutor{TContext}"/> should route their unified
/// <c>ExecuteAsync(context, options, ...)</c> through this helper.
/// </summary>
public static class IdempotentDecisionExecution
{
    /// <summary>Metadata key stamped on a trace root when execution errored or breached a limit.</summary>
    public const string ErrorKindMetadataKey = "errorKind";

    /// <summary><see cref="ErrorKindMetadataKey"/> value for a resource-limit breach.</summary>
    public const string LimitExceededErrorKind = "limitExceeded";

    /// <summary><see cref="ErrorKindMetadataKey"/> value for a wall-clock timeout.</summary>
    public const string TimeoutErrorKind = "timeout";

    /// <summary><see cref="ErrorKindMetadataKey"/> value for an execution error (a rule/table threw).</summary>
    public const string ExecutionErrorKind = "executionError";

    /// <summary>
    /// Runs <paramref name="execute"/> under the idempotency contract of
    /// <paramref name="options"/>: no key runs it directly; with a key the
    /// first call for <paramref name="scopedKey"/> runs it and stores the
    /// result, concurrent duplicates wait for that single run, and later
    /// duplicates replay an isolated copy of the stored result (same trace
    /// id, <see cref="DecisionExecutionResult.WasReplayed"/> set). Results
    /// that are not cacheable (see <paramref name="isCacheable"/>) are
    /// returned to every waiting caller but never stored.
    /// </summary>
    /// <param name="store">Idempotency store backing the key.</param>
    /// <param name="scopedKey">
    /// Fully scoped storage key (engine + context/table/workflow + tenant +
    /// caller key). Ignored when no idempotency key is set.
    /// </param>
    /// <param name="options">Per-call options carrying the idempotency key.</param>
    /// <param name="execute">
    /// The traced execution. Receives a token that is <b>not</b> the caller's
    /// when an idempotency key is set: once started, the shared execution
    /// runs to completion (bounded by its own limits) even if one caller
    /// stops waiting, so its result can be stored for the retry.
    /// </param>
    /// <param name="cancellationToken">Cancels this caller's wait, not the shared execution.</param>
    /// <param name="isCacheable">
    /// Decides whether a completed result may be stored/replayed. Defaults to
    /// <see cref="IsCacheableByDefault"/>: errored or limit-breaching
    /// executions are not stored.
    /// </param>
    /// <returns>The execution result, with replay metadata populated.</returns>
    public static async Task<DecisionExecutionResult> ExecuteAsync(
        IRuleIdempotencyStore store,
        string scopedKey,
        DecisionExecutionOptions options,
        Func<CancellationToken, Task<DecisionExecutionResult>> execute,
        CancellationToken cancellationToken = default,
        Func<DecisionExecutionResult, bool>? isCacheable = null)
    {
        MGuard.NotNull(store);
        MGuard.NotNull(options);
        MGuard.NotNull(execute);
        options.Limits?.Validate();
        Func<DecisionExecutionResult, bool> cacheable = isCacheable ?? IsCacheableByDefault;

        if (string.IsNullOrWhiteSpace(options.IdempotencyKey))
        {
            try
            {
                DecisionExecutionResult result = await execute(cancellationToken).ConfigureAwait(false);
                return result with { WasReplayed = false, IdempotencyKey = null };
            }
            catch (DecisionExecutionFailedException failed)
            {
                return failed.Result.DeepCopy() with { WasReplayed = false, IdempotencyKey = null };
            }
        }

        try
        {
            RuleIdempotencyOutcome<DecisionExecutionResult> outcome = await store.ExecuteOnceAsync(
                scopedKey,
                async token =>
                {
                    DecisionExecutionResult result = await execute(token).ConfigureAwait(false);
                    if (!cacheable(result))
                    {
                        // Throwing evicts the entry: every waiting caller gets
                        // the failure result (converted below), nothing is
                        // stored, and a retry re-runs.
                        throw new DecisionExecutionFailedException(result);
                    }

                    return result;
                },
                clone: static result => result.DeepCopy(),
                cancellationToken).ConfigureAwait(false);
            return outcome.Result with
            {
                WasReplayed = outcome.WasReplayed,
                IdempotencyKey = options.IdempotencyKey
            };
        }
        catch (DecisionExecutionFailedException failed)
        {
            return failed.Result.DeepCopy() with
            {
                WasReplayed = false,
                IdempotencyKey = options.IdempotencyKey
            };
        }
    }

    /// <summary>
    /// Default cacheability rule: a result is stored/replayed unless its trace
    /// shows the execution errored or breached a limit (root
    /// <c>errorKind</c> metadata, or any node with
    /// <see cref="TraceOutcome.Error"/>). Completed decisions — applied,
    /// not-applied, skipped, or failed validation — are cacheable.
    /// </summary>
    /// <param name="result">The completed execution result.</param>
    /// <returns><c>true</c> when the result may be stored and replayed.</returns>
    public static bool IsCacheableByDefault(DecisionExecutionResult result)
    {
        MGuard.NotNull(result);
        if (result.Trace.Root.Metadata.ContainsKey(ErrorKindMetadataKey))
        {
            return false;
        }

        return result.Trace.Flatten().All(node => node.Outcome != TraceOutcome.Error);
    }

    /// <summary>
    /// Builds the failure result for an execution that errored or breached a
    /// limit before/without producing a full trace: root outcome
    /// <see cref="TraceOutcome.Error"/>, the reason, and
    /// <c>errorKind</c> metadata, so callers can tell timeout / limit /
    /// execution-error apart without parsing messages.
    /// </summary>
    /// <param name="source">Engine identifier stamped on the trace.</param>
    /// <param name="rootCode">Stable code for the root node (context type, table id, workflow name).</param>
    /// <param name="errorKind">One of the <c>*ErrorKind</c> constants.</param>
    /// <param name="message">Human-readable failure reason.</param>
    /// <param name="facts">Facts observed up to the failure, when available.</param>
    /// <param name="startedAt">When execution started (UTC).</param>
    /// <param name="duration">How long execution ran before failing.</param>
    /// <param name="children">Per-rule/row nodes collected before the failure, when available.</param>
    /// <param name="changes">Fact changes observed before the failure, when available.</param>
    /// <returns>A failed result carrying the error trace.</returns>
    public static DecisionExecutionResult FailureResult(
        string source,
        string rootCode,
        string errorKind,
        string message,
        FactBag? facts = null,
        DateTimeOffset? startedAt = null,
        TimeSpan duration = default,
        IReadOnlyList<TraceNode>? children = null,
        IReadOnlyList<TraceValueChange>? changes = null)
    {
        DateTimeOffset started = startedAt ?? DateTimeOffset.UtcNow;
        TraceNodeBuilder root = new()
        {
            Code = rootCode,
            Kind = TraceNodeKind.Execution,
            Outcome = TraceOutcome.Error,
            Reason = message,
            StartedAt = started,
            Duration = duration,
            Changes = changes ?? []
        };
        root.SetMetadata(ErrorKindMetadataKey, errorKind);
        foreach (TraceNode child in children ?? [])
        {
            root.AddChild(child);
        }

        return new DecisionExecutionResult(
            false,
            facts ?? new FactBag(),
            new DecisionTrace
            {
                Source = source,
                StartedAt = started,
                Duration = duration,
                Root = root.Build()
            },
            [message]);
    }
}
