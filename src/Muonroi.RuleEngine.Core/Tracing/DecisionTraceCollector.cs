namespace Muonroi.RuleEngine.Core.Tracing;

/// <summary>
/// Accumulates rule nodes during one traced orchestrator run and freezes them
/// into a <see cref="DecisionTrace"/>. Internal: consumers use
/// <c>RuleOrchestrator.ExecuteWithTraceAsync</c> or <see cref="DecisionTraceHook{TContext}"/>.
/// </summary>
internal sealed class DecisionTraceCollector(string source, string rootCode)
{
    private readonly List<TraceNode> _nodes = [];
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private IReadOnlyDictionary<string, object?> _initialFacts =
        new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

    /// <summary>When the run started (UTC).</summary>
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

    /// <summary>Optional root-level reason (e.g. quota rejection before any rule ran).</summary>
    public string? RootReason { get; set; }

    /// <summary>
    /// Optional root outcome override (e.g. <see cref="TraceOutcome.Error"/>
    /// when a limit/timeout aborted the run). Defaults to applied/failed
    /// from the result's success flag.
    /// </summary>
    public TraceOutcome? RootOutcome { get; set; }

    private readonly Dictionary<string, string> _rootMetadata = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Stamps a metadata entry on the root node (e.g. <c>errorKind</c>).</summary>
    /// <param name="key">Metadata key.</param>
    /// <param name="value">Metadata value.</param>
    public void SetRootMetadata(string key, string value) => _rootMetadata[key] = value;

    /// <summary>Records the facts the run started from, for root-level before/after changes.</summary>
    /// <param name="initialFacts">Snapshot of seeded facts.</param>
    public void Begin(IReadOnlyDictionary<string, object?> initialFacts) => _initialFacts = initialFacts;

    /// <summary>Adds one completed rule node.</summary>
    /// <param name="node">Node to append, in execution order.</param>
    public void Add(TraceNode node) => _nodes.Add(node);

    /// <summary>Creates a sink collecting nested-execution children for one rule node.</summary>
    /// <returns>A sink whose children can be read back after the rule finishes.</returns>
    public ChildSink CreateChildSink() => new();

    /// <summary>Freezes the collected nodes into a trace for <paramref name="result"/>.</summary>
    /// <param name="result">Orchestration result the trace explains.</param>
    /// <returns>The completed decision trace.</returns>
    public DecisionTrace Complete(OrchestratorResult result)
    {
        _stopwatch.Stop();
        TraceNodeBuilder root = new()
        {
            Code = rootCode,
            Kind = TraceNodeKind.Execution,
            Outcome = RootOutcome ?? (result.IsSuccess ? TraceOutcome.Applied : TraceOutcome.Failed),
            Reason = RootReason ?? (result.IsSuccess ? null : string.Join("; ", result.Errors)),
            StartedAt = StartedAt,
            Duration = _stopwatch.Elapsed,
            Changes = DecisionTraceDiff.Compute(_initialFacts, result.Facts.AsReadOnly())
        };
        root.SetMetadata("executionMode", result.ExecutionMode.ToString());
        foreach ((string key, string value) in _rootMetadata)
        {
            root.SetMetadata(key, value);
        }
        foreach (TraceNode node in _nodes)
        {
            root.AddChild(node);
        }

        return new DecisionTrace
        {
            Source = source,
            StartedAt = StartedAt,
            Duration = _stopwatch.Elapsed,
            Root = root.Build()
        };
    }

    /// <summary>Collects child nodes attached by nested traced executions during one rule.</summary>
    internal sealed class ChildSink : IDecisionTraceSink
    {
        private readonly List<TraceNode> _children = [];

        /// <summary>Children collected so far, in attach order.</summary>
        public IReadOnlyList<TraceNode> Children => _children;

        /// <inheritdoc/>
        public void AddChild(TraceNode node) => _children.Add(node);
    }
}

/// <summary>Builds rule trace nodes for the orchestrator, keeping node shape consistent.</summary>
internal static class RuleTraceNodeFactory
{
    /// <summary>Builds one rule node with hook-point/order metadata and nested children.</summary>
    /// <typeparam name="TContext">Execution context type.</typeparam>
    /// <param name="rule">Rule the node explains.</param>
    /// <param name="outcome">Applied / not-applied / skipped / failed / error.</param>
    /// <param name="reason">Explanation of the outcome.</param>
    /// <param name="startedAt">When the rule started (UTC).</param>
    /// <param name="duration">How long the rule took.</param>
    /// <param name="changes">Fact changes produced by the rule.</param>
    /// <param name="children">Nested-execution child nodes.</param>
    /// <returns>The built node.</returns>
    public static TraceNode Build<TContext>(
        IRule<TContext> rule,
        TraceOutcome outcome,
        string? reason,
        DateTimeOffset startedAt,
        TimeSpan duration,
        IReadOnlyList<TraceValueChange> changes,
        IReadOnlyList<TraceNode> children)
    {
        TraceNodeBuilder builder = new()
        {
            Code = rule.Code,
            Name = rule.Name,
            Kind = TraceNodeKind.Rule,
            Outcome = outcome,
            Reason = reason,
            StartedAt = startedAt,
            Duration = duration,
            Changes = changes
        };
        builder.SetMetadata("hookPoint", rule.HookPoint.ToString());
        builder.SetMetadata("order", rule.Order.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (TraceNode child in children)
        {
            builder.AddChild(child);
        }

        return builder.Build();
    }

    /// <summary>Adds skipped nodes for rules from <paramref name="startIndex"/> onwards.</summary>
    /// <typeparam name="TContext">Execution context type.</typeparam>
    /// <param name="traceCollector">Collector receiving the nodes.</param>
    /// <param name="rules">Ordered rules of the run.</param>
    /// <param name="startIndex">First rule index that did not run.</param>
    /// <param name="filterPoint">Active hook-point filter, if any.</param>
    /// <param name="reason">Why execution stopped before these rules.</param>
    public static void AddSkipped<TContext>(
        DecisionTraceCollector traceCollector,
        IReadOnlyList<IRule<TContext>> rules,
        int startIndex,
        HookPoint? filterPoint,
        string reason)
    {
        for (int i = startIndex; i < rules.Count; i++)
        {
            IRule<TContext> rule = rules[i];
            string nodeReason = filterPoint.HasValue && rule.HookPoint != filterPoint.Value
                ? $"Filtered out: rule hook point is {rule.HookPoint}, filter is {filterPoint.Value}."
                : reason;
            traceCollector.Add(Build(
                rule, TraceOutcome.Skipped, nodeReason,
                DateTimeOffset.UtcNow, TimeSpan.Zero, [], []));
        }
    }
}
