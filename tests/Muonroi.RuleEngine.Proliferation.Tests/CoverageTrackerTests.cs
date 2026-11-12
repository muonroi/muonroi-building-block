namespace Muonroi.RuleEngine.Proliferation.Tests;

public class CoverageTrackerTests
{
    private readonly DefaultCoverageTracker _tracker = new();

    private static readonly RuleSetSchema TestSchema = new(
        RuleSetKind.DecisionTable,
        InputFields:
        [
            new FieldSchema("amount", "number", true, null),
            new FieldSchema("currency", "string", true, null),
            new FieldSchema("region", "string", false, null),
            new FieldSchema("customerId", "string", false, null)
        ],
        OutputFields: []);

    private static NeuronScenario CreateScenario(string inputJson)
    {
        using JsonDocument doc = JsonDocument.Parse(inputJson);
        return new NeuronScenario
        {
            Id = Guid.NewGuid().ToString("N"),
            SeedRuleCode = "TEST",
            ScenarioName = "test",
            ProliferationReason = "test",
            InputFacts = doc.RootElement.Clone(),
            Status = ScenarioStatus.Passed,
            CreatedAt = DateTimeOffset.UtcNow
        };
    }

    [Fact]
    public void GetCoverage_FullCoverage_Returns100Percent()
    {
        List<NeuronScenario> scenarios =
        [
            CreateScenario("""{"amount": 100, "currency": "USD", "region": "US", "customerId": "C001"}""")
        ];

        CoverageReport report = _tracker.GetCoverage("TEST", scenarios, TestSchema);

        report.CoveragePercentage.Should().Be(100);
        report.CoveredFields.Should().HaveCount(4);
        report.UncoveredFields.Should().BeEmpty();
    }

    [Fact]
    public void GetCoverage_PartialCoverage_ReportsUncoveredFields()
    {
        List<NeuronScenario> scenarios =
        [
            CreateScenario("""{"amount": 100, "currency": "USD"}""")
        ];

        CoverageReport report = _tracker.GetCoverage("TEST", scenarios, TestSchema);

        report.CoveragePercentage.Should().Be(50);
        report.CoveredFields.Should().HaveCount(2);
        report.UncoveredFields.Should().Contain("region");
        report.UncoveredFields.Should().Contain("customerId");
    }

    [Fact]
    public void GetCoverage_EmptyScenarios_ReturnsZeroCoverage()
    {
        CoverageReport report = _tracker.GetCoverage("TEST", [], TestSchema);

        report.CoveragePercentage.Should().Be(0);
        report.UncoveredFields.Should().HaveCount(4);
    }

    [Fact]
    public void GetCoverage_EmptySchema_ReturnsZero()
    {
        RuleSetSchema emptySchema = new(RuleSetKind.Unknown, [], []);
        CoverageReport report = _tracker.GetCoverage("TEST", [], emptySchema);

        report.CoveragePercentage.Should().Be(0);
        report.CoveredFields.Should().BeEmpty();
    }

    [Fact]
    public void GetCoverage_MultipleScenarios_AccumulatesCoverage()
    {
        List<NeuronScenario> scenarios =
        [
            CreateScenario("""{"amount": 100}"""),
            CreateScenario("""{"currency": "USD"}"""),
            CreateScenario("""{"region": "EU", "customerId": "C002"}""")
        ];

        CoverageReport report = _tracker.GetCoverage("TEST", scenarios, TestSchema);

        report.CoveragePercentage.Should().Be(100);
        report.CoveredFields.Should().HaveCount(4);
    }

    [Fact]
    public void GetFlowCoverage_WithResultsOutputFacts_ScansRuntimeExecutionMarkersAndSkipsFalseNodes()
    {
        const string graphJson = """
            {
              "flowGraph": {
                "nodes": [
                  { "id": "check-amount", "label": "Check Amount" },
                  { "id": "approve-order", "label": "Approve Order" },
                  { "id": "reject-order", "label": "Reject Order" }
                ],
                "edges": [
                  { "id": "e1", "source": "check-amount", "target": "approve-order", "edgeType": "on-true" },
                  { "id": "e2", "source": "check-amount", "target": "reject-order", "edgeType": "on-false" }
                ]
              }
            }
            """;

        List<NeuronScenario> scenarios = [CreateScenario("""{"amount": 250}""")];
        using JsonDocument outputDoc = JsonDocument.Parse("""
            {
              "__graph.node.check-amount.executed": true,
              "__graph.node.check-amount.passed": true,
              "__graph.node.approve-order.executed": true,
              "__graph.node.approve-order.passed": true,
              "__graph.node.reject-order.executed": false,
              "__graph.node.reject-order.passed": false
            }
            """);

        List<ScenarioResult> results =
        [
            new ScenarioResult
            {
                ScenarioId = scenarios[0].Id,
                IsSuccess = true,
                MatchesExpectation = true,
                OutputFacts = outputDoc.RootElement.Clone(),
                ExecutedAt = DateTimeOffset.UtcNow
            }
        ];

        FlowCoverageReport report = _tracker.GetFlowCoverage(graphJson, scenarios, results);

        report.NodeCoveragePercentage.Should().BeGreaterThan(0);
        report.NodeCoveragePercentage.Should().Be(66.7);
        report.EdgeCoveragePercentage.Should().Be(50.0);
        report.ExecutedNodes.Should().BeEquivalentTo(["check-amount", "approve-order"]);
        report.UncoveredNodes.Should().ContainSingle().Which.Should().Be("reject-order");
        report.UncoveredPaths.Should().Contain("check-amount -> reject-order (on-false)");
    }

    [Fact]
    public void GetFlowCoverage_SupportsExecutedNodesArrayAndNodeOutputKeys()
    {
        const string graphJson = """
            {
              "nodes": [
                { "id": "node-a", "label": "Node A" },
                { "id": "node-b", "label": "Node B" }
              ],
              "edges": [
                { "id": "e1", "source": "node-a", "target": "node-b", "edgeType": "always" }
              ]
            }
            """;

        using JsonDocument outputDoc = JsonDocument.Parse("""
            {
              "executedNodes": ["node-a"],
              "__node.node-b.discount": 10
            }
            """);

        List<ScenarioResult> results =
        [
            new ScenarioResult
            {
                ScenarioId = "s-1",
                IsSuccess = true,
                MatchesExpectation = true,
                OutputFacts = outputDoc.RootElement.Clone(),
                ExecutedAt = DateTimeOffset.UtcNow
            }
        ];

        FlowCoverageReport report = _tracker.GetFlowCoverage(graphJson, [], results);

        report.NodeCoveragePercentage.Should().Be(100);
        report.EdgeCoveragePercentage.Should().Be(100);
        report.UncoveredPaths.Should().BeEmpty();
    }

    [Fact]
    public void GetCoverage_MultiAxis_TracksHappyPathBoundaryNegativeAndChaos()
    {
        using JsonDocument happyDoc = JsonDocument.Parse("""{"amount": 250, "currency": "USD", "region": "US", "customerId": "C001"}""");
        using JsonDocument boundaryDoc = JsonDocument.Parse("""{"amount": 0, "currency": ""}""");
        using JsonDocument negativeDoc = JsonDocument.Parse("""{"amount": -50, "currency": "INVALID"}""");
        using JsonDocument chaosDoc = JsonDocument.Parse("""{"amount": "not-a-number", "__chaos_unknown_field": "x"}""");

        NeuronScenario happy = new()
        {
            Id = "sc-happy",
            SeedRuleCode = "TEST",
            ScenarioName = "Valid standard order",
            Type = ScenarioType.Business,
            ProliferationReason = "Happy path validation",
            InputFacts = happyDoc.RootElement.Clone(),
            ExpectedBehavior = "should pass",
            Status = ScenarioStatus.Passed,
            CreatedAt = DateTimeOffset.UtcNow
        };

        NeuronScenario boundary = new()
        {
            Id = "sc-boundary",
            SeedRuleCode = "TEST",
            ScenarioName = "Min amount zero boundary",
            Type = ScenarioType.Technical,
            ProliferationReason = "Synthetic boundary case",
            InputFacts = boundaryDoc.RootElement.Clone(),
            ExpectedBehavior = "should handle minimum boundary",
            Status = ScenarioStatus.Passed,
            CreatedAt = DateTimeOffset.UtcNow
        };

        NeuronScenario negative = new()
        {
            Id = "sc-negative",
            SeedRuleCode = "TEST",
            ScenarioName = "Invalid negative amount",
            Type = ScenarioType.Technical,
            ProliferationReason = "Negative test case",
            InputFacts = negativeDoc.RootElement.Clone(),
            ExpectedBehavior = "should fail validation",
            Status = ScenarioStatus.Failed,
            CreatedAt = DateTimeOffset.UtcNow
        };

        NeuronScenario chaos = new()
        {
            Id = "sc-chaos",
            SeedRuleCode = "TEST",
            ScenarioName = "Chaos: type coercion amount",
            Type = ScenarioType.Technical,
            ProliferationReason = "Type coercion chaos test",
            InputFacts = chaosDoc.RootElement.Clone(),
            ExpectedBehavior = "Should handle gracefully without crashing",
            Status = ScenarioStatus.Failed,
            CreatedAt = DateTimeOffset.UtcNow
        };

        List<ScenarioResult> results =
        [
            new ScenarioResult { ScenarioId = "sc-happy", IsSuccess = true, MatchesExpectation = true, ExecutedAt = DateTimeOffset.UtcNow },
            new ScenarioResult { ScenarioId = "sc-boundary", IsSuccess = true, MatchesExpectation = true, ExecutedAt = DateTimeOffset.UtcNow },
            new ScenarioResult { ScenarioId = "sc-negative", IsSuccess = false, MatchesExpectation = true, ExecutedAt = DateTimeOffset.UtcNow },
            new ScenarioResult { ScenarioId = "sc-chaos", IsSuccess = false, MatchesExpectation = false, ExecutedAt = DateTimeOffset.UtcNow }
        ];

        CoverageReport fullReport = _tracker.GetCoverage("TEST", [happy, boundary, negative, chaos], TestSchema, results);

        fullReport.CoveragePercentage.Should().Be(100);
        fullReport.HappyPathCount.Should().BeGreaterThanOrEqualTo(1);
        fullReport.BoundaryCount.Should().BeGreaterThanOrEqualTo(1);
        fullReport.NegativeCount.Should().BeGreaterThanOrEqualTo(1);
        fullReport.ChaosCount.Should().BeGreaterThanOrEqualTo(1);
        fullReport.BusinessScenarioCount.Should().Be(1);
        fullReport.TechnicalScenarioCount.Should().Be(3);
        fullReport.VerifiedExpectationCount.Should().Be(3);
        fullReport.AxisCoveragePercentage.Should().Be(100);
        fullReport.MultiAxisCoveragePercentage.Should().Be(100);
        fullReport.UncoveredAxes.Should().BeEmpty();

        // Single happy-path scenario covers 100% fields, but only 1 of 4 core axes (25% axis coverage)
        CoverageReport happyOnlyReport = _tracker.GetCoverage("TEST", [happy], TestSchema);
        happyOnlyReport.CoveragePercentage.Should().Be(100);
        happyOnlyReport.AxisCoveragePercentage.Should().Be(25);
        happyOnlyReport.MultiAxisCoveragePercentage.Should().Be(62.5);
        happyOnlyReport.UncoveredAxes.Should().Contain(["boundary", "negative", "chaos"]);
    }
}
