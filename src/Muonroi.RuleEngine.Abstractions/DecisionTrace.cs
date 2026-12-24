namespace Muonroi.RuleEngine.Abstractions;

/// <summary>
/// Kind of node in a <see cref="DecisionTrace"/> explanation tree.
/// </summary>
public enum TraceNodeKind
{
    /// <summary>Root node representing one whole decision execution.</summary>
    Execution = 0,

    /// <summary>A single code rule evaluated by an orchestrator or runtime engine.</summary>
    Rule = 1,

    /// <summary>A decision table evaluated as a whole.</summary>
    DecisionTable = 2,

    /// <summary>One row of a decision table.</summary>
    DecisionTableRow = 3,

    /// <summary>One input-cell condition of a decision table row.</summary>
    Condition = 4,

    /// <summary>A nested sub-flow / child workflow execution.</summary>
    SubFlow = 5
}

/// <summary>
/// Outcome of one node in a <see cref="DecisionTrace"/>: whether the rule/row
/// actually applied, was evaluated but did not apply, was never evaluated,
/// failed validation, or threw.
/// </summary>
public enum TraceOutcome
{
    /// <summary>The rule/row matched and its effect was applied.</summary>
    Applied = 0,

    /// <summary>The rule/row was evaluated but its condition did not match, so nothing was applied.</summary>
    NotApplied = 1,

    /// <summary>The rule/row was not evaluated (filtered out, disabled, not selected by hit policy, or execution stopped earlier).</summary>
    Skipped = 2,

    /// <summary>The rule was evaluated and reported a failure result.</summary>
    Failed = 3,

    /// <summary>The rule/row threw an exception while executing.</summary>
    Error = 4
}

/// <summary>
/// One fact value change observed while a trace node executed.
/// Distinguishes "fact was absent" from "fact was present with a null value".
/// </summary>
/// <param name="Key">Fact key that changed.</param>
/// <param name="BeforeExists">Whether the fact existed before the node ran.</param>
/// <param name="Before">Value before the node ran (meaningful only when <paramref name="BeforeExists"/> is true).</param>
/// <param name="AfterExists">Whether the fact exists after the node ran.</param>
/// <param name="After">Value after the node ran (meaningful only when <paramref name="AfterExists"/> is true).</param>
public sealed record TraceValueChange(
    string Key,
    bool BeforeExists,
    object? Before,
    bool AfterExists,
    object? After);

/// <summary>
/// Computes fact changes between two snapshots, shared by every engine that
/// emits a <see cref="DecisionTrace"/> so before/after semantics stay identical.
/// </summary>
public static class DecisionTraceDiff
{
    /// <summary>
    /// Returns the changes between <paramref name="before"/> and <paramref name="after"/>,
    /// ordered by key. A key present in both with an equal value is not a change.
    /// </summary>
    /// <param name="before">Fact snapshot taken before execution.</param>
    /// <param name="after">Fact snapshot taken after execution.</param>
    /// <returns>Ordered list of value changes.</returns>
    public static IReadOnlyList<TraceValueChange> Compute(
        IReadOnlyDictionary<string, object?> before,
        IReadOnlyDictionary<string, object?> after)
    {
        List<TraceValueChange> changes = [];
        foreach ((string key, object? afterValue) in after)
        {
            bool beforeExists = before.TryGetValue(key, out object? beforeValue);
            if (!beforeExists || !Equals(beforeValue, afterValue))
            {
                changes.Add(new TraceValueChange(key, beforeExists, beforeValue, true, afterValue));
            }
        }

        foreach ((string key, object? beforeValue) in before)
        {
            if (!after.ContainsKey(key))
            {
                changes.Add(new TraceValueChange(key, true, beforeValue, false, null));
            }
        }

        return [.. changes.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)];
    }
}

/// <summary>
/// One immutable node of a <see cref="DecisionTrace"/> explanation tree.
/// </summary>
public sealed record TraceNode
{
    /// <summary>Unique identifier of this node within the trace.</summary>
    public string NodeId { get; init; } = Guid.NewGuid().ToString("N");

    /// <summary>Identifier of the parent node, or null for the root.</summary>
    public string? ParentNodeId { get; init; }

    /// <summary>Stable code of the rule/row/table this node explains (e.g. rule code, decision-table row id).</summary>
    public string Code { get; init; } = string.Empty;

    /// <summary>Human-readable name, when different from <see cref="Code"/>.</summary>
    public string? Name { get; init; }

    /// <summary>Kind of this node.</summary>
    public TraceNodeKind Kind { get; init; }

    /// <summary>Whether this node applied, did not apply, was skipped, failed, or errored.</summary>
    public TraceOutcome Outcome { get; init; }

    /// <summary>
    /// Human-readable explanation of the outcome (why it applied / did not apply /
    /// was skipped / failed), when the engine can provide one.
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>When this node started executing (UTC).</summary>
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>How long this node took. Zero for nodes that were not evaluated.</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>Fact values changed by this node (before/after). Empty when nothing changed or changes are not observable.</summary>
    public IReadOnlyList<TraceValueChange> Changes { get; init; } = [];

    /// <summary>Child nodes (e.g. rows under a table, conditions under a row, a nested table under its rule).</summary>
    public IReadOnlyList<TraceNode> Children { get; init; } = [];

    /// <summary>Engine-specific string metadata (e.g. hit policy, hook point, cell expression, actual value).</summary>
    public IReadOnlyDictionary<string, string> Metadata { get; init; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Returns this node and all descendants in pre-order.</summary>
    /// <returns>Flattened nodes, this node first.</returns>
    public IEnumerable<TraceNode> Flatten()
    {
        yield return this;
        foreach (TraceNode child in Children)
        {
            foreach (TraceNode descendant in child.Flatten())
            {
                yield return descendant;
            }
        }
    }

    /// <summary>
    /// Deep-copies this node and its descendants, preserving node ids so a
    /// replayed trace is recognisably the same trace, while the copy's
    /// children/changes/metadata collections are independent of the original
    /// (fact values themselves are shared, like <see cref="FactBag.Clone"/>).
    /// </summary>
    /// <returns>An isolated copy of this node tree.</returns>
    public TraceNode DeepCopy() => this with
    {
        Changes = [.. Changes],
        Children = [.. Children.Select(child => child.DeepCopy())],
        Metadata = new Dictionary<string, string>(Metadata, StringComparer.OrdinalIgnoreCase)
    };
}

/// <summary>
/// Immutable explanation tree for one decision execution, emitted under the same
/// contract by the Core orchestrator, the Runtime engines, and the decision-table
/// executor, so consumers can render/audit "why did this price/result happen"
/// without knowing which engine produced it.
/// </summary>
public sealed record DecisionTrace
{
    /// <summary>Unique identifier of this trace.</summary>
    public string TraceId { get; init; } = Guid.NewGuid().ToString("N");

    /// <summary>Engine that produced the trace (e.g. <c>Muonroi.RuleEngine.Core.RuleOrchestrator</c>).</summary>
    public string Source { get; init; } = string.Empty;

    /// <summary>When the execution started (UTC).</summary>
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Total execution duration.</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>Root node of the explanation tree; its children are the individual rules/rows.</summary>
    public TraceNode Root { get; init; } = new();

    /// <summary>Returns every node in the tree in pre-order, root first.</summary>
    /// <returns>Flattened nodes.</returns>
    public IEnumerable<TraceNode> Flatten() => Root.Flatten();

    /// <summary>Finds the first node with the given <see cref="TraceNode.Code"/> (case-insensitive), or null.</summary>
    /// <param name="code">Rule/row/table code to find.</param>
    /// <returns>The matching node, or null when absent.</returns>
    public TraceNode? FindByCode(string code) =>
        Flatten().FirstOrDefault(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Deep-copies this trace, preserving <see cref="TraceId"/> and node ids
    /// so an idempotent replay returns the same trace, while the copy's
    /// collections are independent of the stored original.
    /// </summary>
    /// <returns>An isolated copy of this trace.</returns>
    public DecisionTrace DeepCopy() => this with { Root = Root.DeepCopy() };
}

/// <summary>
/// Mutable builder used by engines to assemble a <see cref="TraceNode"/> tree
/// incrementally during execution, then freeze it with <see cref="Build"/>.
/// Custom engines should use this (or construct <see cref="TraceNode"/> directly)
/// so parent ids are wired consistently.
/// </summary>
public sealed class TraceNodeBuilder
{
    private readonly List<TraceNode> _children = [];
    private readonly Dictionary<string, string> _metadata = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Stable code of the node being built.</summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>Human-readable name of the node being built.</summary>
    public string? Name { get; set; }

    /// <summary>Kind of the node being built.</summary>
    public TraceNodeKind Kind { get; set; }

    /// <summary>Outcome of the node being built.</summary>
    public TraceOutcome Outcome { get; set; }

    /// <summary>Explanation of the outcome.</summary>
    public string? Reason { get; set; }

    /// <summary>When the node started executing (UTC).</summary>
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>How long the node took.</summary>
    public TimeSpan Duration { get; set; }

    /// <summary>Fact changes produced by the node.</summary>
    public IReadOnlyList<TraceValueChange> Changes { get; set; } = [];

    /// <summary>Adds an already-built child node; its parent id is rewired on <see cref="Build"/>.</summary>
    /// <param name="child">Child node to attach.</param>
    public void AddChild(TraceNode child) => _children.Add(child);

    /// <summary>Adds a metadata entry.</summary>
    /// <param name="key">Metadata key.</param>
    /// <param name="value">Metadata value.</param>
    public void SetMetadata(string key, string value) => _metadata[key] = value;

    /// <summary>Freezes this builder into an immutable <see cref="TraceNode"/>.</summary>
    /// <param name="parentNodeId">Parent node id, or null for a root node.</param>
    /// <returns>The built node with children parented to it.</returns>
    public TraceNode Build(string? parentNodeId = null)
    {
        string nodeId = Guid.NewGuid().ToString("N");
        return new TraceNode
        {
            NodeId = nodeId,
            ParentNodeId = parentNodeId,
            Code = Code,
            Name = Name,
            Kind = Kind,
            Outcome = Outcome,
            Reason = Reason,
            StartedAt = StartedAt,
            Duration = Duration,
            Changes = Changes,
            Children = [.. _children.Select(child => child with { ParentNodeId = nodeId })],
            Metadata = new Dictionary<string, string>(_metadata, StringComparer.OrdinalIgnoreCase)
        };
    }
}
