namespace Muonroi.RuleEngine.Abstractions;

/// <summary>
/// Orchestrates the execution of rules for a given context.
/// This is the primary entry point for rule execution in the Muonroi ecosystem.
/// </summary>
/// <typeparam name="TContext">The type of context used for rule evaluation.</typeparam>
public interface IMRuleOrchestrator<in TContext> where TContext : IRuleContext
{
    /// <summary>
    /// Executes all registered rules for the provided context asynchronously.
    /// </summary>
    /// <param name="context">The context carrying facts for evaluation.</param>
    /// <param name="cancellationToken">Token to cancel the execution.</param>
    /// <returns>A summary of the execution run.</returns>
    Task<OrchestratorResult> ExecuteAsync(TContext context, CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes all registered rules and returns the result with its
    /// <see cref="DecisionTrace"/> explanation tree populated.
    /// The default implementation synthesizes the tree from per-rule results
    /// (applied/failed, without fact changes or skipped rules); engines with
    /// native trace collection override it with the full tree. Existing
    /// implementers keep compiling unchanged.
    /// </summary>
    /// <param name="context">The context carrying facts for evaluation.</param>
    /// <param name="cancellationToken">Token to cancel the execution.</param>
    /// <returns>A summary of the execution run, with <see cref="OrchestratorResult.Trace"/> set.</returns>
    async Task<OrchestratorResult> ExecuteWithTraceAsync(TContext context, CancellationToken cancellationToken = default)
    {
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
        OrchestratorResult result = await ExecuteAsync(context, cancellationToken);
        stopwatch.Stop();

        if (result.Trace is not null)
        {
            return result;
        }

        TraceNodeBuilder root = new()
        {
            Code = typeof(TContext).Name,
            Kind = TraceNodeKind.Execution,
            Outcome = result.IsSuccess ? TraceOutcome.Applied : TraceOutcome.Failed,
            Reason = result.IsSuccess ? null : string.Join("; ", result.Errors),
            StartedAt = startedAt,
            Duration = stopwatch.Elapsed
        };
        foreach ((string code, RuleResult ruleResult) in result.RuleResults)
        {
            root.AddChild(new TraceNodeBuilder
            {
                Code = code,
                Kind = TraceNodeKind.Rule,
                Outcome = ruleResult.Outcome ??
                          (ruleResult.IsSuccess ? TraceOutcome.Applied : TraceOutcome.Failed),
                Reason = ruleResult.Reason ??
                         (ruleResult.IsSuccess ? null : string.Join("; ", ruleResult.Errors)),
                StartedAt = startedAt
            }.Build());
        }

        return result with
        {
            Trace = new DecisionTrace
            {
                Source = GetType().FullName ?? GetType().Name,
                StartedAt = startedAt,
                Duration = stopwatch.Elapsed,
                Root = root.Build()
            }
        };
    }
}
