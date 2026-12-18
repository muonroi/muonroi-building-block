namespace Muonroi.RuleEngine.Proliferation.Tests.Brain;

public sealed class CoverageTrackerExtendedTests
{
    private static JsonElement Parse(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static NeuronScenario MakeScenario(
        string id,
        string name,
        string json,
        ScenarioType type = ScenarioType.Business,
        ScenarioStatus status = ScenarioStatus.Pending,
        string? expected = null,
        string reason = "General") => new()
        {
            Id = id,
            SeedRuleCode = "SEED",
            ScenarioName = name,
            Type = type,
            Status = status,
            ExpectedBehavior = expected,
            ProliferationReason = reason,
            InputFacts = Parse(json),
            CreatedAt = DateTimeOffset.UtcNow
        };

    [Fact]
    public void GetCoverage_AllAxesNestedFieldsSkippedAndOrphanResults()
    {
        DefaultCoverageTracker tracker = new();
        RuleSetSchema schema = new(
            RuleSetKind.FlowGraph,
            InputFields:
            [
                new FieldSchema("amount", "decimal", true, null),
                new FieldSchema("customer.tier", "string", false, null),
                new FieldSchema("note", "string", false, null),
                new FieldSchema("unusedField", "int", false, null)
            ],
            OutputFields: []);

        string longStr = new('x', 260);
        List<NeuronScenario> scenarios =
        [
            // Skipped scenario must be ignored
            MakeScenario("s-skip", "Skipped", """{"unusedField":1}""", status: ScenarioStatus.Skipped),
            // Happy path + nested object path
            MakeScenario("s-happy", "Normal order", """{"amount":50,"customer":{"tier":"gold"}}""",
                type: ScenarioType.Business, status: ScenarioStatus.Passed, expected: "should pass"),
            // Boundary via null / empty / long string / zero / -1
            MakeScenario("s-bound-null", "Plain name", """{"amount":null}""", type: ScenarioType.Technical),
            MakeScenario("s-bound-empty", "Plain name 2", """{"note":""}""", type: ScenarioType.Technical),
            MakeScenario("s-bound-long", "Plain name 3", $$"""{"note":"{{longStr}}"}""", type: ScenarioType.Technical),
            MakeScenario("s-bound-zero", "Plain name 4", """{"amount":0}""", type: ScenarioType.Technical),
            // Chaos via __chaos property AND numeric type coercion
            MakeScenario("s-chaos-prop", "Weird", """{"__chaosMarker":true}""", type: ScenarioType.Technical),
            MakeScenario("s-chaos-type", "Coercion", """{"amount":"not-a-number"}""", type: ScenarioType.Technical),
            // Negative via status Failed + non-object InputFacts
            new NeuronScenario
            {
                Id = "s-neg",
                SeedRuleCode = "SEED",
                ScenarioName = "Plain",
                Type = ScenarioType.Technical,
                Status = ScenarioStatus.Failed,
                ProliferationReason = "Check",
                InputFacts = default,
                CreatedAt = DateTimeOffset.UtcNow
            }
        ];

        List<ScenarioResult> results =
        [
            new ScenarioResult { ScenarioId = "s-happy", IsSuccess = true, MatchesExpectation = true },
            new ScenarioResult { ScenarioId = "s-bound-zero", IsSuccess = false, MatchesExpectation = false },
            new ScenarioResult { ScenarioId = "", IsSuccess = true, MatchesExpectation = false },
            new ScenarioResult { ScenarioId = "orphan-pass", IsSuccess = true, MatchesExpectation = true },
            new ScenarioResult { ScenarioId = "orphan-fail", IsSuccess = false, MatchesExpectation = true }
        ];

        CoverageReport report = tracker.GetCoverage("SEED", scenarios, schema, results);

        report.CoveredFields.Should().Contain(["amount", "customer.tier", "note"]);
        report.UncoveredFields.Should().ContainSingle().Which.Should().Be("unusedField");
        report.CoveragePercentage.Should().Be(75.0);
        report.HappyPathCount.Should().BeGreaterThan(0);
        report.BoundaryCount.Should().BeGreaterThanOrEqualTo(4);
        report.ChaosCount.Should().BeGreaterThanOrEqualTo(2);
        report.NegativeCount.Should().BeGreaterThanOrEqualTo(3);
        report.BusinessScenarioCount.Should().Be(1);
        report.TechnicalScenarioCount.Should().Be(7);
        report.VerifiedExpectationCount.Should().Be(3);
        report.AxisCoveragePercentage.Should().Be(100.0);
        report.MultiAxisCoveragePercentage.Should().Be(87.5);
        report.UncoveredAxes.Should().BeEmpty();
    }

    [Fact]
    public void GetCoverage_EmptySchemaAndEmptyScenarios_ReturnsZeroMetrics()
    {
        DefaultCoverageTracker tracker = new();
        RuleSetSchema emptySchema = new(RuleSetKind.Unknown, [], []);

        CoverageReport report = tracker.GetCoverage("SEED", [], emptySchema);

        report.CoveragePercentage.Should().Be(0);
        report.AxisCoveragePercentage.Should().Be(0);
        report.MultiAxisCoveragePercentage.Should().Be(0);
        report.UncoveredAxes.Should().HaveCount(4);
    }

    [Fact]
    public void GetFlowCoverage_AllOverloadsAndTraceFormatsAndEdgeTypes()
    {
        Mock<IMLog<DefaultCoverageTracker>> logger = new();
        DefaultCoverageTracker tracker = new(logger.Object);

        // Blank, invalid JSON, missing nodes
        tracker.GetFlowCoverage("", [], []).Nodes.Should().BeEmpty();
        tracker.GetFlowCoverage("{invalid", [], []).Nodes.Should().BeEmpty();
        tracker.GetFlowCoverage("""{"other":1}""", [], []).Nodes.Should().BeEmpty();

        string flowJson = """
            {
              "FlowGraph": {
                "Nodes": [
                  "not-object",
                  { "Id": "", "Label": "NoId" },
                  { "Id": "start", "Label": "Start", "Type": "trigger" },
                  { "Id": "nTrue", "Label": "Check True", "Type": "feel" },
                  { "Id": "nFalse", "Label": "Check False", "Type": "feel" },
                  { "Id": "nErr", "Label": "Error Handler", "Type": "feel" },
                  { "Id": "nTrace", "Label": "Traced", "Type": "feel" },
                  { "Id": "nDirect", "Label": "Direct", "Type": "feel" },
                  { "Id": "nCustom", "Label": "Custom Edge Target", "Type": "feel" },
                  { "Id": "nIsolated", "Label": "Never Reached", "Type": "feel" },
                  { "Id": "end", "Label": "End", "Type": "end" }
                ],
                "Edges": [
                  "not-object",
                  { "Id": "", "Source": "start", "Target": "nTrue" },
                  { "Id": "e1", "Source": "start", "Target": "nTrue", "EdgeType": "always" },
                  { "Id": "e2", "Source": "nTrue", "Target": "nFalse", "EdgeType": "on-true" },
                  { "Id": "e3", "Source": "nFalse", "Target": "nErr", "EdgeType": "on-false" },
                  { "Id": "e4", "Source": "nErr", "Target": "end", "EdgeType": "on-error" },
                  { "Id": "e5", "Source": "nTrace", "Target": "nDirect", "EdgeType": "on-true" },
                  { "Id": "e6", "Source": "nDirect", "Target": "nCustom", "EdgeType": "custom-edge" },
                  { "Id": "e7", "Source": "nCustom", "Target": "end", "EdgeType": "on-false" }
                ]
              }
            }
            """;

        // Result 1: __graph.node markers covering always, on-true, on-false, on-error + skipped node
        ScenarioResult res1 = new()
        {
            ScenarioId = "r1",
            IsSuccess = true,
            OutputFacts = Parse("""
                {
                  "__graph.node.nTrue.executed": true,
                  "__graph.node.nTrue.passed": "true",
                  "__graph.node.nFalse.executed": "true",
                  "__graph.node.nFalse.passed": false,
                  "__graph.node.nErr.executed": true,
                  "__graph.node.nErr.errored": true,
                  "__graph.node.nIsolated.executed": false
                }
                """)
        };

        // Result 2: executedNodes array + __node + __trace.node + direct key (without explicit outcome flags)
        ScenarioResult res2 = new()
        {
            ScenarioId = "r2",
            IsSuccess = true,
            OutputFacts = Parse("""
                {
                  "executedNodes": ["nTrace", ""],
                  "__node.nDirect.out": 1,
                  "__trace.node.nCustom.input": 2
                }
                """)
        };

        // Backward-compat scenario with executedNodes object + direct key
        NeuronScenario scCompat = MakeScenario("sc-compat", "Compat", """{"executedNodes":{"nDirect":true},"nTrace":1}""");

        FlowCoverageReport report = tracker.GetFlowCoverage("SEED", [scCompat], flowJson, [res1, res2]);

        report.ExecutedNodes.Should().Contain(["start", "nTrue", "nFalse", "nErr", "nTrace", "nDirect", "nCustom", "end"]);
        report.UncoveredNodes.Should().ContainSingle().Which.Should().Be("nIsolated");
        report.UncoveredPaths.Should().Contain("node:nIsolated");
        report.NodeCoveragePercentage.Should().BeGreaterThan(80);
        report.EdgeCoveragePercentage.Should().BeGreaterThan(80);

        // Also exercise the 3-arg seed overload and constructors of NodeCoverage / EdgeCoverage
        FlowCoverageReport seedReport = tracker.GetFlowCoverage("SEED", [scCompat], flowJson);
        seedReport.Nodes.Should().NotBeEmpty();

        NodeCoverage nc = new("id1", "Label1", true);
        nc.NodeId.Should().Be("id1");
        EdgeCoverage ec = new("e1", "a", "b", "always", true);
        ec.EdgeId.Should().Be("e1");
    }
}
