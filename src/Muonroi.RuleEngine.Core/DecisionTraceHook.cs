namespace Muonroi.RuleEngine.Core;

/// <summary>
/// Collects a <see cref="DecisionTrace"/> through the existing hook/audit pipeline
/// (<see cref="IHookHandler{TContext}"/>, same extension point as
/// <see cref="AuditTrailHook{TContext}"/>), for callers that run the plain
/// <c>ExecuteAsync</c> paths and cannot call a traced entry point.
/// Prefer <c>RuleOrchestrator.ExecuteWithTraceAsync</c> when available: the hook
/// only observes rules that actually run, so filtered-out/skipped rules and
/// nested-execution children are not captured here.
/// One instance collects one run; create a fresh instance per execution.
/// </summary>
/// <typeparam name="TContext">Type of execution context.</typeparam>
public sealed class DecisionTraceHook<TContext> : IHookHandler<TContext>
{
    private readonly List<TraceNode> _nodes = [];
    private readonly Dictionary<string, (DateTimeOffset StartedAt, IReadOnlyDictionary<string, object?> Before)> _pending =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private IReadOnlyDictionary<string, object?>? _initialFacts;

    /// <inheritdoc/>
    public Task HandleAsync(
        HookPoint point,
        IRule<TContext> rule,
        RuleResult result,
        FactBag facts,
        TContext context,
        TimeSpan? duration = null,
        CancellationToken cancellationToken = default)
    {
        switch (point)
        {
            case HookPoint.BeforeRule:
                _initialFacts ??= facts.Snapshot();
                _pending[rule.Code] = (DateTimeOffset.UtcNow, facts.Snapshot());
                break;
            case HookPoint.AfterRule:
            case HookPoint.Error:
                // Error also fires after AfterRule for a failed result in
                // ExecuteWithResultAsync; only record the first terminal hook per rule.
                if (_pending.Remove(rule.Code, out (DateTimeOffset StartedAt, IReadOnlyDictionary<string, object?> Before) pending))
                {
                    _nodes.Add(new TraceNodeBuilder
                    {
                        Code = rule.Code,
                        Name = rule.Name,
                        Kind = TraceNodeKind.Rule,
                        Outcome = result.Outcome ??
                                  (result.IsSuccess ? TraceOutcome.Applied : TraceOutcome.Failed),
                        Reason = result.Reason ??
                                 (result.IsSuccess ? null : string.Join("; ", result.Errors)),
                        StartedAt = pending.StartedAt,
                        Duration = duration ?? TimeSpan.Zero,
                        Changes = DecisionTraceDiff.Compute(pending.Before, facts.AsReadOnly())
                    }.Build());
                }

                break;
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Freezes the nodes collected so far into a <see cref="DecisionTrace"/>.
    /// Call after the orchestration run completes.
    /// </summary>
    /// <param name="finalFacts">Fact bag after the run, for root-level changes. Optional.</param>
    /// <returns>The collected explanation tree.</returns>
    public DecisionTrace BuildTrace(FactBag? finalFacts = null)
    {
        _stopwatch.Stop();
        bool anyFailure = _nodes.Any(x => x.Outcome is TraceOutcome.Failed or TraceOutcome.Error);
        TraceNodeBuilder root = new()
        {
            Code = typeof(TContext).Name,
            Kind = TraceNodeKind.Execution,
            Outcome = anyFailure ? TraceOutcome.Failed : TraceOutcome.Applied,
            StartedAt = _startedAt,
            Duration = _stopwatch.Elapsed,
            Changes = finalFacts is null
                ? []
                : DecisionTraceDiff.Compute(
                    _initialFacts ?? new Dictionary<string, object?>(),
                    finalFacts.AsReadOnly())
        };
        foreach (TraceNode node in _nodes)
        {
            root.AddChild(node);
        }

        return new DecisionTrace
        {
            Source = $"{nameof(DecisionTraceHook<TContext>)}<{typeof(TContext).Name}>",
            StartedAt = _startedAt,
            Duration = _stopwatch.Elapsed,
            Root = root.Build()
        };
    }
}
