namespace Muonroi.RuleEngine.Proliferation.Brain;

/// <summary>
/// Coverage report for a ruleset's input fields and behavioral scenario axes across generated scenarios.
/// </summary>
public sealed record CoverageReport(
    IReadOnlyList<string> CoveredFields,
    IReadOnlyList<string> UncoveredFields,
    double CoveragePercentage)
{
    /// <summary>Coverage status keyed by behavioral axis (<c>happyPath</c>, <c>boundary</c>, <c>negative</c>, <c>chaos</c>, <c>business</c>, <c>technical</c>).</summary>
    public IReadOnlyDictionary<string, bool> CoveredAxes { get; init; } =
        new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Core behavioral axes that have not yet been exercised.</summary>
    public IReadOnlyList<string> UncoveredAxes { get; init; } = [];

    /// <summary>Number of happy-path / positive scenarios.</summary>
    public int HappyPathCount { get; init; }

    /// <summary>Number of boundary / edge-value scenarios.</summary>
    public int BoundaryCount { get; init; }

    /// <summary>Number of negative / rejection scenarios.</summary>
    public int NegativeCount { get; init; }

    /// <summary>Number of chaos / adversarial scenarios.</summary>
    public int ChaosCount { get; init; }

    /// <summary>Number of business-classified scenarios.</summary>
    public int BusinessScenarioCount { get; init; }

    /// <summary>Number of technical-classified scenarios.</summary>
    public int TechnicalScenarioCount { get; init; }

    /// <summary>Number of scenario results whose outcome matched expectations.</summary>
    public int VerifiedExpectationCount { get; init; }

    /// <summary>Percentage (0–100) of the four core behavioral axes (<c>happyPath</c>, <c>boundary</c>, <c>negative</c>, <c>chaos</c>) covered.</summary>
    public double AxisCoveragePercentage { get; init; }

    /// <summary>Composite percentage (0–100) combining input field coverage and core behavioral axis coverage.</summary>
    public double MultiAxisCoveragePercentage { get; init; }
}

/// <summary>
/// Coverage report for flow graph nodes and edges.
/// </summary>
public sealed record FlowCoverageReport(
    IReadOnlyList<NodeCoverage> Nodes,
    IReadOnlyList<EdgeCoverage> Edges,
    double NodeCoveragePercentage,
    double EdgeCoveragePercentage)
{
    /// <summary>Node identifiers that were executed at least once.</summary>
    public IReadOnlyList<string> ExecutedNodes => [.. Nodes.Where(n => n.IsCovered).Select(n => n.NodeId)];

    /// <summary>Node identifiers that were never executed.</summary>
    public IReadOnlyList<string> UncoveredNodes => [.. Nodes.Where(n => !n.IsCovered).Select(n => n.NodeId)];

    /// <summary>Uncovered branch edges and unreachable node paths.</summary>
    public IReadOnlyList<string> UncoveredPaths { get; init; } = [];
}

/// <summary>Coverage status for a single flow node.</summary>
public sealed record NodeCoverage
{
    /// <summary>Identifier of the node.</summary>
    public string NodeId { get; init; } = string.Empty;
    /// <summary>Display label for the node.</summary>
    public string Label { get; init; } = string.Empty;
    /// <summary>Indicates whether the node was exercised.</summary>
    public bool IsCovered { get; init; }

    /// <summary>
    /// Creates a node coverage record.
    /// </summary>
    /// <param name="nodeId">Node identifier.</param>
    /// <param name="label">Node label.</param>
    /// <param name="isCovered">Whether the node was covered.</param>
    public NodeCoverage(string nodeId, string label, bool isCovered)
    {
        NodeId = nodeId;
        Label = label;
        IsCovered = isCovered;
    }

    /// <summary>
    /// Initializes a node coverage record for object-initializer use.
    /// </summary>
    public NodeCoverage()
    {
    }
}

/// <summary>Coverage status for a single flow edge.</summary>
public sealed record EdgeCoverage
{
    /// <summary>Identifier of the edge.</summary>
    public string EdgeId { get; init; } = string.Empty;
    /// <summary>Source node identifier.</summary>
    public string Source { get; init; } = string.Empty;
    /// <summary>Target node identifier.</summary>
    public string Target { get; init; } = string.Empty;
    /// <summary>Type of the edge.</summary>
    public string EdgeType { get; init; } = string.Empty;
    /// <summary>Indicates whether the edge was exercised.</summary>
    public bool IsCovered { get; init; }

    /// <summary>
    /// Creates an edge coverage record.
    /// </summary>
    /// <param name="edgeId">Edge identifier.</param>
    /// <param name="source">Source node identifier.</param>
    /// <param name="target">Target node identifier.</param>
    /// <param name="edgeType">Edge type.</param>
    /// <param name="isCovered">Whether the edge was covered.</param>
    public EdgeCoverage(string edgeId, string source, string target, string edgeType, bool isCovered)
    {
        EdgeId = edgeId;
        Source = source;
        Target = target;
        EdgeType = edgeType;
        IsCovered = isCovered;
    }

    /// <summary>
    /// Initializes an edge coverage record for object-initializer use.
    /// </summary>
    public EdgeCoverage()
    {
    }
}

/// <summary>
/// Tracks input field, multi-axis scenario, and flow-graph node/branch coverage across proliferation runs.
/// </summary>
public interface ICoverageTracker
{
    /// <summary>Calculates field and multi-axis coverage for a ruleset.</summary>
    CoverageReport GetCoverage(
        string seedRuleCode,
        IReadOnlyList<NeuronScenario> scenarios,
        RuleSetSchema schema);

    /// <summary>Calculates field and multi-axis coverage incorporating runtime scenario execution results.</summary>
    CoverageReport GetCoverage(
        string seedRuleCode,
        IReadOnlyList<NeuronScenario> scenarios,
        RuleSetSchema schema,
        IReadOnlyList<ScenarioResult>? results);

    /// <summary>Calculates node and edge coverage for a flow graph.</summary>
    FlowCoverageReport GetFlowCoverage(
        string seedRuleCode,
        IReadOnlyList<NeuronScenario> scenarios,
        string ruleSetJson);

    /// <summary>Calculates node and edge coverage for a flow graph using executed scenario results.</summary>
    FlowCoverageReport GetFlowCoverage(
        string ruleFlowGraphJson,
        IReadOnlyList<NeuronScenario> scenarios,
        IReadOnlyList<ScenarioResult> results);

    /// <summary>Calculates node and edge coverage for a flow graph with explicit seed code and executed scenario results.</summary>
    FlowCoverageReport GetFlowCoverage(
        string seedRuleCode,
        IReadOnlyList<NeuronScenario> scenarios,
        string ruleSetJson,
        IReadOnlyList<ScenarioResult> results);
}

/// <summary>
/// Analyzes scenario inputs, scenario classifications, and runtime <see cref="ScenarioResult.OutputFacts"/>
/// to determine field, behavioral-axis, and flow-graph node/branch coverage.
/// </summary>
public sealed class DefaultCoverageTracker(IMLog<DefaultCoverageTracker>? logger = null) : ICoverageTracker
{
    private static readonly string[] CoreAxes = ["happyPath", "boundary", "negative", "chaos"];

    /// <summary>Calculates field and multi-axis coverage for a ruleset.</summary>
    public CoverageReport GetCoverage(
        string seedRuleCode,
        IReadOnlyList<NeuronScenario> scenarios,
        RuleSetSchema schema)
    {
        return GetCoverage(seedRuleCode, scenarios, schema, results: null);
    }

    /// <summary>Calculates field and multi-axis coverage incorporating runtime scenario execution results.</summary>
    public CoverageReport GetCoverage(
        string seedRuleCode,
        IReadOnlyList<NeuronScenario> scenarios,
        RuleSetSchema schema,
        IReadOnlyList<ScenarioResult>? results)
    {
        _ = seedRuleCode;

        Dictionary<string, ScenarioResult> resultsByScenarioId = new(StringComparer.OrdinalIgnoreCase);
        if (results is not null)
        {
            foreach (ScenarioResult res in results)
            {
                if (!string.IsNullOrWhiteSpace(res.ScenarioId))
                {
                    resultsByScenarioId[res.ScenarioId] = res;
                }
            }
        }

        HashSet<string> testedFields = new(StringComparer.OrdinalIgnoreCase);
        int happyPathCount = 0;
        int boundaryCount = 0;
        int negativeCount = 0;
        int chaosCount = 0;
        int businessCount = 0;
        int technicalCount = 0;
        int verifiedCount = 0;

        foreach (NeuronScenario scenario in scenarios)
        {
            if (scenario.Status == ScenarioStatus.Skipped)
            {
                continue;
            }

            if (scenario.Type == ScenarioType.Business)
            {
                businessCount++;
            }
            else
            {
                technicalCount++;
            }

            CollectInputPaths(scenario.InputFacts, prefix: string.Empty, testedFields);

            resultsByScenarioId.TryGetValue(scenario.Id, out ScenarioResult? scenarioResult);
            if (scenarioResult?.MatchesExpectation == true)
            {
                verifiedCount++;
            }

            bool isChaos = IsChaosScenario(scenario, schema);
            bool isBoundary = IsBoundaryScenario(scenario, schema);
            bool isNegative = IsNegativeScenario(scenario, scenarioResult);
            bool isHappyPath = IsHappyPathScenario(scenario, scenarioResult, isNegative, isChaos);

            if (isChaos) chaosCount++;
            if (isBoundary) boundaryCount++;
            if (isNegative) negativeCount++;
            if (isHappyPath) happyPathCount++;
        }

        // Also count standalone results not paired in scenarios list
        if (results is not null)
        {
            HashSet<string> seenIds = new(scenarios.Select(s => s.Id), StringComparer.OrdinalIgnoreCase);
            foreach (ScenarioResult orphan in results)
            {
                if (seenIds.Contains(orphan.ScenarioId))
                {
                    continue;
                }

                if (orphan.MatchesExpectation)
                {
                    verifiedCount++;
                }

                if (!orphan.IsSuccess)
                {
                    negativeCount++;
                }
                else
                {
                    happyPathCount++;
                }
            }
        }

        List<string> covered = [];
        List<string> uncovered = [];

        foreach (FieldSchema field in schema.InputFields)
        {
            if (testedFields.Contains(field.Name))
                covered.Add(field.Name);
            else
                uncovered.Add(field.Name);
        }

        double fieldPercentage = schema.InputFields.Count > 0
            ? Math.Round((double)covered.Count / schema.InputFields.Count * 100, 1)
            : 0;

        Dictionary<string, bool> coveredAxes = new(StringComparer.OrdinalIgnoreCase)
        {
            ["happyPath"] = happyPathCount > 0,
            ["boundary"] = boundaryCount > 0,
            ["negative"] = negativeCount > 0,
            ["chaos"] = chaosCount > 0,
            ["business"] = businessCount > 0,
            ["technical"] = technicalCount > 0
        };

        List<string> uncoveredAxes = [.. CoreAxes.Where(axis => !coveredAxes[axis])];
        int coveredCoreAxisCount = CoreAxes.Length - uncoveredAxes.Count;
        double axisPct = scenarios.Count == 0 && (results is null || results.Count == 0)
            ? 0
            : Math.Round((double)coveredCoreAxisCount / CoreAxes.Length * 100, 1);

        double multiAxisPct = schema.InputFields.Count > 0
            ? Math.Round(fieldPercentage * 0.5 + axisPct * 0.5, 1)
            : axisPct;

        return new CoverageReport(covered, uncovered, fieldPercentage)
        {
            CoveredAxes = coveredAxes,
            UncoveredAxes = uncoveredAxes,
            HappyPathCount = happyPathCount,
            BoundaryCount = boundaryCount,
            NegativeCount = negativeCount,
            ChaosCount = chaosCount,
            BusinessScenarioCount = businessCount,
            TechnicalScenarioCount = technicalCount,
            VerifiedExpectationCount = verifiedCount,
            AxisCoveragePercentage = axisPct,
            MultiAxisCoveragePercentage = multiAxisPct
        };
    }

    /// <summary>Calculates node and edge coverage for a flow graph.</summary>
    public FlowCoverageReport GetFlowCoverage(
        string seedRuleCode,
        IReadOnlyList<NeuronScenario> scenarios,
        string ruleSetJson)
    {
        _ = seedRuleCode;
        return GetFlowCoverage(ruleSetJson, scenarios, results: []);
    }

    /// <summary>Calculates node and edge coverage for a flow graph with explicit seed code and executed scenario results.</summary>
    public FlowCoverageReport GetFlowCoverage(
        string seedRuleCode,
        IReadOnlyList<NeuronScenario> scenarios,
        string ruleSetJson,
        IReadOnlyList<ScenarioResult> results)
    {
        _ = seedRuleCode;
        return GetFlowCoverage(ruleSetJson, scenarios, results);
    }

    /// <summary>Calculates node and edge coverage for a flow graph using executed scenario results.</summary>
    public FlowCoverageReport GetFlowCoverage(
        string ruleFlowGraphJson,
        IReadOnlyList<NeuronScenario> scenarios,
        IReadOnlyList<ScenarioResult> results)
    {
        if (string.IsNullOrWhiteSpace(ruleFlowGraphJson))
            return new FlowCoverageReport([], [], 0, 0);

        try
        {
            using JsonDocument doc = JsonDocument.Parse(ruleFlowGraphJson);
            JsonElement root = doc.RootElement;

            JsonElement graphRoot = root.ValueKind == JsonValueKind.Object &&
                                    root.TryGetProperty("flowGraph", out JsonElement fg) &&
                                    fg.ValueKind == JsonValueKind.Object
                ? fg
                : root.ValueKind == JsonValueKind.Object &&
                  root.TryGetProperty("FlowGraph", out JsonElement fgUpper) &&
                  fgUpper.ValueKind == JsonValueKind.Object
                    ? fgUpper
                    : root;

            if (graphRoot.ValueKind != JsonValueKind.Object ||
                (!graphRoot.TryGetProperty("nodes", out JsonElement nodesEl) &&
                 !graphRoot.TryGetProperty("Nodes", out nodesEl)) ||
                nodesEl.ValueKind != JsonValueKind.Array)
            {
                return new FlowCoverageReport([], [], 0, 0);
            }

            // Collect all node IDs, labels, and types
            List<(string id, string label, string type)> allNodes = [];
            foreach (JsonElement node in nodesEl.EnumerateArray())
            {
                if (node.ValueKind != JsonValueKind.Object) continue;
                string? id = node.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString()
                    : node.TryGetProperty("Id", out JsonElement idUpper) ? idUpper.GetString() : null;
                if (string.IsNullOrWhiteSpace(id)) continue;

                string label = node.TryGetProperty("label", out JsonElement labelEl)
                    ? labelEl.GetString() ?? id
                    : node.TryGetProperty("Label", out JsonElement labelUpper)
                        ? labelUpper.GetString() ?? id
                        : id;
                string type = node.TryGetProperty("type", out JsonElement typeEl)
                    ? typeEl.GetString() ?? string.Empty
                    : node.TryGetProperty("Type", out JsonElement typeUpper)
                        ? typeUpper.GetString() ?? string.Empty
                        : string.Empty;

                allNodes.Add((id, label, type));
            }

            HashSet<string> knownNodeIds = new(allNodes.Select(n => n.id), StringComparer.OrdinalIgnoreCase);

            // Collect all edges
            List<(string id, string source, string target, string edgeType)> allEdges = [];
            if ((graphRoot.TryGetProperty("edges", out JsonElement edgesEl) ||
                 graphRoot.TryGetProperty("Edges", out edgesEl)) &&
                edgesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement edge in edgesEl.EnumerateArray())
                {
                    if (edge.ValueKind != JsonValueKind.Object) continue;
                    string? eid = edge.TryGetProperty("id", out JsonElement eidEl) ? eidEl.GetString()
                        : edge.TryGetProperty("Id", out JsonElement eidUpper) ? eidUpper.GetString() : null;
                    string? source = edge.TryGetProperty("source", out JsonElement srcEl) ? srcEl.GetString()
                        : edge.TryGetProperty("Source", out JsonElement srcUpper) ? srcUpper.GetString() : null;
                    string? target = edge.TryGetProperty("target", out JsonElement tgtEl) ? tgtEl.GetString()
                        : edge.TryGetProperty("Target", out JsonElement tgtUpper) ? tgtUpper.GetString() : null;
                    string edgeType = edge.TryGetProperty("edgeType", out JsonElement etEl)
                        ? etEl.GetString() ?? "always"
                        : edge.TryGetProperty("EdgeType", out JsonElement etUpper)
                            ? etUpper.GetString() ?? "always"
                            : "always";

                    if (string.IsNullOrWhiteSpace(eid) || string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(target))
                        continue;

                    allEdges.Add((eid, source, target, edgeType));
                }
            }

            List<FlowExecutionTrace> traces = [];

            // Primary source: ScenarioResult.OutputFacts (runtime execution markers)
            foreach (ScenarioResult result in results)
            {
                if (result.OutputFacts is JsonElement outputFacts && outputFacts.ValueKind == JsonValueKind.Object)
                {
                    FlowExecutionTrace trace = ScanExecutionFacts(outputFacts, knownNodeIds);
                    if (trace.ExecutedNodes.Count > 0)
                    {
                        PropagateStructuralNodes(trace, allNodes, allEdges);
                        traces.Add(trace);
                    }
                }
            }

            // Backward-compatibility source: scenario.InputFacts (when pre-populated with execution markers)
            foreach (NeuronScenario scenario in scenarios)
            {
                if (scenario.InputFacts.ValueKind == JsonValueKind.Object)
                {
                    FlowExecutionTrace trace = ScanExecutionFacts(scenario.InputFacts, knownNodeIds);
                    if (trace.ExecutedNodes.Count > 0)
                    {
                        PropagateStructuralNodes(trace, allNodes, allEdges);
                        traces.Add(trace);
                    }
                }
            }

            HashSet<string> executedNodes = new(StringComparer.OrdinalIgnoreCase);
            HashSet<string> coveredEdges = new(StringComparer.OrdinalIgnoreCase);

            foreach (FlowExecutionTrace trace in traces)
            {
                executedNodes.UnionWith(trace.ExecutedNodes);
                foreach ((string eid, string source, string target, string edgeType) in allEdges)
                {
                    if (IsEdgeCoveredInTrace(trace, source, target, edgeType))
                    {
                        coveredEdges.Add(eid);
                    }
                }
            }

            List<NodeCoverage> nodeCoverage = [.. allNodes
                .Select(n => new NodeCoverage
                {
                    NodeId = n.id,
                    Label = n.label,
                    IsCovered = executedNodes.Contains(n.id)
                })];

            List<EdgeCoverage> edgeCoverage = [.. allEdges
                .Select(e => new EdgeCoverage
                {
                    EdgeId = e.id,
                    Source = e.source,
                    Target = e.target,
                    EdgeType = e.edgeType,
                    IsCovered = coveredEdges.Contains(e.id)
                })];

            List<string> uncoveredPaths = [];
            foreach (EdgeCoverage edge in edgeCoverage.Where(e => !e.IsCovered))
            {
                uncoveredPaths.Add($"{edge.Source} -> {edge.Target} ({edge.EdgeType})");
            }

            HashSet<string> nodesReferencedInUncoveredEdges = new(
                edgeCoverage.Where(e => !e.IsCovered).SelectMany(e => new[] { e.Source, e.Target }),
                StringComparer.OrdinalIgnoreCase);
            foreach (NodeCoverage node in nodeCoverage.Where(n => !n.IsCovered && !nodesReferencedInUncoveredEdges.Contains(n.NodeId)))
            {
                uncoveredPaths.Add($"node:{node.NodeId}");
            }

            double nodePct = allNodes.Count > 0
                ? Math.Round((double)nodeCoverage.Count(n => n.IsCovered) / allNodes.Count * 100, 1)
                : 0;
            double edgePct = allEdges.Count > 0
                ? Math.Round((double)edgeCoverage.Count(e => e.IsCovered) / allEdges.Count * 100, 1)
                : 0;

            return new FlowCoverageReport(nodeCoverage, edgeCoverage, nodePct, edgePct)
            {
                UncoveredPaths = uncoveredPaths
            };
        }
        catch (JsonException ex)
        {
            logger?.Warn("Invalid ruleFlowGraphJson supplied to GetFlowCoverage: {Message}", ex.Message);
            return new FlowCoverageReport([], [], 0, 0);
        }
    }

    private sealed class FlowExecutionTrace
    {
        public HashSet<string> ExecutedNodes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> PassedNodes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> FailedNodes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ErroredNodes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ExplicitOutcomeNodes { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static FlowExecutionTrace ScanExecutionFacts(JsonElement facts, HashSet<string> knownNodeIds)
    {
        FlowExecutionTrace trace = new();
        if (facts.ValueKind != JsonValueKind.Object) return trace;

        const string graphPrefix = "__graph.node.";
        const string executedSuffix = ".executed";
        const string passedSuffix = ".passed";
        const string erroredSuffix = ".errored";
        const string nodeOutputPrefix = "__node.";
        const string traceNodePrefix = "__trace.node.";

        HashSet<string> explicitlySkippedNodes = new(StringComparer.OrdinalIgnoreCase);

        foreach (JsonProperty prop in facts.EnumerateObject())
        {
            string name = prop.Name;

            // 1. __graph.node.{nodeId}.executed / .passed / .errored
            if (name.StartsWith(graphPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (name.EndsWith(executedSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    string nodeId = name[graphPrefix.Length..^executedSuffix.Length];
                    if (!string.IsNullOrWhiteSpace(nodeId))
                    {
                        if (IsJsonTruthy(prop.Value))
                        {
                            trace.ExecutedNodes.Add(nodeId);
                        }
                        else if (IsJsonExplicitFalse(prop.Value))
                        {
                            explicitlySkippedNodes.Add(nodeId);
                        }
                    }
                }
                else if (name.EndsWith(passedSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    string nodeId = name[graphPrefix.Length..^passedSuffix.Length];
                    if (!string.IsNullOrWhiteSpace(nodeId))
                    {
                        trace.ExplicitOutcomeNodes.Add(nodeId);
                        if (IsJsonTruthy(prop.Value))
                        {
                            trace.PassedNodes.Add(nodeId);
                        }
                        else if (IsJsonExplicitFalse(prop.Value))
                        {
                            trace.FailedNodes.Add(nodeId);
                        }
                    }
                }
                else if (name.EndsWith(erroredSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    string nodeId = name[graphPrefix.Length..^erroredSuffix.Length];
                    if (!string.IsNullOrWhiteSpace(nodeId) && IsJsonTruthy(prop.Value))
                    {
                        trace.ExplicitOutcomeNodes.Add(nodeId);
                        trace.ErroredNodes.Add(nodeId);
                    }
                }

                continue;
            }

            // 2. executedNodes: ["node-1", "node-2"] or {"node-1": true}
            if (string.Equals(name, "executedNodes", StringComparison.OrdinalIgnoreCase))
            {
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in prop.Value.EnumerateArray())
                    {
                        string? nodeId = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(nodeId))
                        {
                            trace.ExecutedNodes.Add(nodeId);
                        }
                    }
                }
                else if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty entry in prop.Value.EnumerateObject())
                    {
                        if (!string.IsNullOrWhiteSpace(entry.Name) && IsJsonTruthy(entry.Value))
                        {
                            trace.ExecutedNodes.Add(entry.Name);
                        }
                    }
                }

                continue;
            }

            // 3. __node.{nodeId}.{field}
            if (name.StartsWith(nodeOutputPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string remainder = name[nodeOutputPrefix.Length..];
                int dotIdx = remainder.IndexOf('.');
                string nodeId = dotIdx > 0 ? remainder[..dotIdx] : remainder;
                if (!string.IsNullOrWhiteSpace(nodeId))
                {
                    trace.ExecutedNodes.Add(nodeId);
                }

                continue;
            }

            // 4. __trace.node.{nodeId}.input / .output
            if (name.StartsWith(traceNodePrefix, StringComparison.OrdinalIgnoreCase))
            {
                string remainder = name[traceNodePrefix.Length..];
                int dotIdx = remainder.IndexOf('.');
                string nodeId = dotIdx > 0 ? remainder[..dotIdx] : remainder;
                if (!string.IsNullOrWhiteSpace(nodeId))
                {
                    trace.ExecutedNodes.Add(nodeId);
                }

                continue;
            }

            // 5. Direct output key matching a graph node ID
            if (knownNodeIds.Contains(name) && prop.Value.ValueKind != JsonValueKind.Undefined)
            {
                trace.ExecutedNodes.Add(name);
            }
        }

        // Remove any node that was explicitly recorded as skipped (__graph.node.{id}.executed = false)
        foreach (string skipped in explicitlySkippedNodes)
        {
            trace.ExecutedNodes.Remove(skipped);
        }

        return trace;
    }

    private static void PropagateStructuralNodes(
        FlowExecutionTrace trace,
        List<(string id, string label, string type)> allNodes,
        List<(string id, string source, string target, string edgeType)> allEdges)
    {
        foreach ((string id, _, string type) in allNodes)
        {
            if (string.Equals(type, "trigger", StringComparison.OrdinalIgnoreCase))
            {
                bool anyTargetRan = allEdges.Any(e =>
                    string.Equals(e.source, id, StringComparison.OrdinalIgnoreCase) &&
                    trace.ExecutedNodes.Contains(e.target));
                if (anyTargetRan)
                {
                    trace.ExecutedNodes.Add(id);
                    trace.PassedNodes.Add(id);
                }
            }
        }

        foreach ((string id, _, string type) in allNodes)
        {
            if (string.Equals(type, "end", StringComparison.OrdinalIgnoreCase))
            {
                bool anySourceReached = allEdges.Any(e =>
                    string.Equals(e.target, id, StringComparison.OrdinalIgnoreCase) &&
                    trace.ExecutedNodes.Contains(e.source) &&
                    DoesSourceSatisfyBranch(trace, e.source, e.edgeType));
                if (anySourceReached)
                {
                    trace.ExecutedNodes.Add(id);
                }
            }
        }
    }

    private static bool IsEdgeCoveredInTrace(
        FlowExecutionTrace trace,
        string source,
        string target,
        string edgeType)
    {
        if (!trace.ExecutedNodes.Contains(source) || !trace.ExecutedNodes.Contains(target))
        {
            return false;
        }

        return DoesSourceSatisfyBranch(trace, source, edgeType);
    }

    private static bool DoesSourceSatisfyBranch(FlowExecutionTrace trace, string source, string edgeType)
    {
        if (string.IsNullOrWhiteSpace(edgeType) ||
            string.Equals(edgeType, "always", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!trace.ExplicitOutcomeNodes.Contains(source))
        {
            // When only node names/outputs were provided without explicit .passed/.errored flags
            return true;
        }

        if (string.Equals(edgeType, "on-true", StringComparison.OrdinalIgnoreCase))
        {
            return trace.PassedNodes.Contains(source) && !trace.ErroredNodes.Contains(source);
        }

        if (string.Equals(edgeType, "on-false", StringComparison.OrdinalIgnoreCase))
        {
            return trace.FailedNodes.Contains(source) && !trace.ErroredNodes.Contains(source);
        }

        if (string.Equals(edgeType, "on-error", StringComparison.OrdinalIgnoreCase))
        {
            return trace.ErroredNodes.Contains(source);
        }

        return true;
    }

    private static void CollectInputPaths(JsonElement element, string prefix, HashSet<string> paths)
    {
        if (element.ValueKind != JsonValueKind.Object) return;

        foreach (JsonProperty prop in element.EnumerateObject())
        {
            string fullPath = string.IsNullOrEmpty(prefix) ? prop.Name : $"{prefix}.{prop.Name}";
            paths.Add(prop.Name);
            paths.Add(fullPath);

            if (prop.Value.ValueKind == JsonValueKind.Object)
            {
                CollectInputPaths(prop.Value, fullPath, paths);
            }
        }
    }

    private static bool IsChaosScenario(NeuronScenario scenario, RuleSetSchema schema)
    {
        if (ContainsAnyKeyword(scenario.ScenarioName, "chaos", "overflow", "type coercion", "injection", "malformed", "adversarial") ||
            ContainsAnyKeyword(scenario.ProliferationReason, "chaos", "overflow", "type coercion", "injection", "malformed", "unknown field"))
        {
            return true;
        }

        if (scenario.InputFacts.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (JsonProperty prop in scenario.InputFacts.EnumerateObject())
        {
            if (prop.Name.StartsWith("__chaos", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (FieldSchema field in schema.InputFields)
        {
            if (!scenario.InputFacts.TryGetProperty(field.Name, out JsonElement val) ||
                val.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                continue;
            }

            if (IsNumericFieldType(field.DataType) && val.ValueKind == JsonValueKind.String)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsBoundaryScenario(NeuronScenario scenario, RuleSetSchema schema)
    {
        if (ContainsAnyKeyword(scenario.ScenarioName, "boundary", "min ", "max ", "zero", "empty", "null ", "negative ", "limit", "threshold", "edge") ||
            ContainsAnyKeyword(scenario.ProliferationReason, "boundary", "minimum", "maximum", "threshold", "edge case", "limit"))
        {
            return true;
        }

        if (scenario.InputFacts.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (FieldSchema field in schema.InputFields)
        {
            if (!scenario.InputFacts.TryGetProperty(field.Name, out JsonElement val))
            {
                continue;
            }

            if (val.ValueKind == JsonValueKind.Null)
            {
                return true;
            }

            if (val.ValueKind == JsonValueKind.String)
            {
                string str = val.GetString() ?? string.Empty;
                if (str.Length == 0 || str.Length >= 256)
                {
                    return true;
                }
            }
            else if (val.ValueKind == JsonValueKind.Number && val.TryGetDecimal(out decimal num))
            {
                if (num == 0m || num == -1m || num >= int.MaxValue || num <= int.MinValue)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsNegativeScenario(NeuronScenario scenario, ScenarioResult? result)
    {
        if (ContainsAnyKeyword(scenario.ExpectedBehavior, "should fail", "should reject", "should be rejected", "should deny", "invalid", "reject", "fail validation") ||
            ContainsAnyKeyword(scenario.ScenarioName, "invalid", "reject", "fail", "missing", "unauthorized", "forbidden") ||
            ContainsAnyKeyword(scenario.ProliferationReason, "should fail", "negative", "rejection", "invalid"))
        {
            return true;
        }

        if (result is not null && !result.IsSuccess)
        {
            return true;
        }

        return scenario.Status == ScenarioStatus.Failed;
    }

    private static bool IsHappyPathScenario(
        NeuronScenario scenario,
        ScenarioResult? result,
        bool isNegative,
        bool isChaos)
    {
        if (isNegative || isChaos)
        {
            return false;
        }

        if (ContainsAnyKeyword(scenario.ExpectedBehavior, "should pass", "should succeed", "valid"))
        {
            return true;
        }

        if (result is not null)
        {
            return result.IsSuccess;
        }

        return scenario.Status == ScenarioStatus.Passed || scenario.Type == ScenarioType.Business;
    }

    private static bool IsNumericFieldType(string dataType) =>
        dataType.Equals("number", StringComparison.OrdinalIgnoreCase) ||
        dataType.Equals("integer", StringComparison.OrdinalIgnoreCase) ||
        dataType.Equals("int", StringComparison.OrdinalIgnoreCase) ||
        dataType.Equals("decimal", StringComparison.OrdinalIgnoreCase) ||
        dataType.Equals("double", StringComparison.OrdinalIgnoreCase) ||
        dataType.Equals("float", StringComparison.OrdinalIgnoreCase) ||
        dataType.Equals("long", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsAnyKeyword(string? text, params string[] keywords)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (string kw in keywords)
        {
            if (text.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsJsonTruthy(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.String => bool.TryParse(element.GetString(), out bool b) && b,
        _ => false
    };

    private static bool IsJsonExplicitFalse(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.False => true,
        JsonValueKind.String => bool.TryParse(element.GetString(), out bool b) && !b,
        _ => false
    };
}
