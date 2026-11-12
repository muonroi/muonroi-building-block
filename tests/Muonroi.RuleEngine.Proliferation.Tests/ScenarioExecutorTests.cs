using Muonroi.Core.Abstractions.Context;
using Muonroi.Core.Abstractions.SeedWorks;
using Muonroi.RuleEngine.Runtime.Adapters;
using Muonroi.RuleEngine.Runtime.Rules;

namespace Muonroi.RuleEngine.Proliferation.Tests;

public class ScenarioExecutorTests
{
    private const string AmountValidationFlowGraphAlwaysEdge = """
        {
          "workflowName": "ORDER_VALIDATE",
          "flowGraph": {
            "nodes": [
              { "id": "trigger", "type": "trigger", "data": {} },
              {
                "id": "validate-amount",
                "type": "feel",
                "label": "Amount > 0",
                "data": {
                  "expression": {
                    "language": "feel",
                    "body": "amount > 0"
                  },
                  "outputFields": [
                    { "path": "amountApproved", "valueExpression": "true", "dataType": "boolean" }
                  ]
                }
              },
              { "id": "end", "type": "end", "data": {} }
            ],
            "edges": [
              { "id": "e1", "source": "trigger", "target": "validate-amount", "edgeType": "always" },
              { "id": "e2", "source": "validate-amount", "target": "end", "edgeType": "always" }
            ]
          }
        }
        """;

    private const string AmountValidationFlowGraphStrictEdge = """
        {
          "workflowName": "ORDER_VALIDATE_STRICT",
          "flowGraph": {
            "nodes": [
              { "id": "trigger", "type": "trigger", "data": {} },
              {
                "id": "validate-amount",
                "type": "feel",
                "label": "Amount > 0",
                "data": {
                  "expression": {
                    "language": "feel",
                    "body": "amount > 0"
                  }
                }
              },
              { "id": "end", "type": "end", "data": {} }
            ],
            "edges": [
              { "id": "e1", "source": "trigger", "target": "validate-amount", "edgeType": "on-true" },
              { "id": "e2", "source": "validate-amount", "target": "end", "edgeType": "on-true" }
            ]
          }
        }
        """;

    [Theory]
    [InlineData("should pass", true, true)]
    [InlineData("should pass with order total", true, true)]
    [InlineData("should succeed", true, true)]
    [InlineData("should fail", true, false)]
    [InlineData("should fail with validation error", true, false)]
    [InlineData("should pass", false, false)]
    [InlineData("should fail", false, true)]
    [InlineData(null, true, true)]
    [InlineData(null, false, true)]
    [InlineData("", true, true)]
    public void EvaluateExpectation_MatchesCorrectly(string? expected, bool isSuccess, bool shouldMatch)
    {
        OrchestratorResult result = isSuccess
            ? OrchestratorResult.Success(ExecutionMode.BestEffort, new FactBag(), new Dictionary<string, RuleResult>())
            : OrchestratorResult.Failure(ExecutionMode.BestEffort, new FactBag(), new Dictionary<string, RuleResult>(), ["error"], []);

        bool matches = ScenarioExecutor.EvaluateExpectation(expected, result);
        matches.Should().Be(shouldMatch);
    }

    [Fact]
    public async Task ExecuteAsync_NegativeScenarioWithGeneratedFlowGraph_ReturnsFailedAndMatchesExpectationTrue()
    {
        ScenarioExecutor sut = CreateExecutor(new Mock<IRuleSetStore>().Object);
        using JsonDocument inputDoc = JsonDocument.Parse("""{"amount": -25}""");

        NeuronScenario scenario = new()
        {
            Id = "neg-flow-1",
            SeedRuleCode = "ORDER_VALIDATE",
            ScenarioName = "Negative amount rejected",
            Type = ScenarioType.Technical,
            Scope = ProliferationScope.Rule,
            ProliferationReason = "Boundary negative test",
            InputFacts = inputDoc.RootElement.Clone(),
            ExpectedBehavior = "should fail when amount is negative",
            GeneratedRuleFlowGraph = AmountValidationFlowGraphAlwaysEdge,
            Status = ScenarioStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow
        };

        ScenarioResult result = await sut.ExecuteAsync(scenario);

        result.IsSuccess.Should().BeFalse();
        result.MatchesExpectation.Should().BeTrue();
        result.Errors.Should().NotBeEmpty();
        result.ActualBehavior.Should().StartWith("failed:");
    }

    [Fact]
    public async Task ExecuteAsync_NegativeScenarioFromRuleSetStore_ReturnsFailedAndMatchesExpectationTrue()
    {
        Mock<IRuleSetStore> store = new();
        store.Setup(s => s.GetAsync("ORDER_VALIDATE_STRICT", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AmountValidationFlowGraphStrictEdge);

        ScenarioExecutor sut = CreateExecutor(store.Object);
        using JsonDocument inputDoc = JsonDocument.Parse("""{"amount": 0}""");

        NeuronScenario scenario = new()
        {
            Id = "neg-store-1",
            SeedRuleCode = "ORDER_VALIDATE_STRICT",
            ScenarioName = "Zero amount rejected",
            Type = ScenarioType.Technical,
            Scope = ProliferationScope.Rule,
            ProliferationReason = "Zero boundary check",
            InputFacts = inputDoc.RootElement.Clone(),
            ExpectedBehavior = "should fail validation",
            GeneratedRuleFlowGraph = null,
            Status = ScenarioStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow
        };

        ScenarioResult result = await sut.ExecuteAsync(scenario);

        result.IsSuccess.Should().BeFalse();
        result.MatchesExpectation.Should().BeTrue();
        result.Errors.Should().NotBeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_PositiveScenarioWithGeneratedFlowGraph_ReturnsSuccessAndMatchesExpectationTrue()
    {
        ScenarioExecutor sut = CreateExecutor(new Mock<IRuleSetStore>().Object);
        using JsonDocument inputDoc = JsonDocument.Parse("""{"amount": 150}""");

        NeuronScenario scenario = new()
        {
            Id = "pos-flow-1",
            SeedRuleCode = "ORDER_VALIDATE",
            ScenarioName = "Positive amount passes",
            Type = ScenarioType.Business,
            Scope = ProliferationScope.Rule,
            ProliferationReason = "Happy path",
            InputFacts = inputDoc.RootElement.Clone(),
            ExpectedBehavior = "should pass with approved amount",
            GeneratedRuleFlowGraph = AmountValidationFlowGraphAlwaysEdge,
            Status = ScenarioStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow
        };

        ScenarioResult result = await sut.ExecuteAsync(scenario);

        result.IsSuccess.Should().BeTrue();
        result.MatchesExpectation.Should().BeTrue();
        result.Errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData("__error", "Invalid payload")]
    [InlineData("error", "Rejected by rule")]
    [InlineData("validationError", "Missing customerId")]
    public void BuildOrchestratorResult_WhenErrorFactPresent_ReturnsFailure(string key, string message)
    {
        FactBag facts = new();
        facts.Set(key, message);

        OrchestratorResult result = ScenarioExecutor.BuildOrchestratorResult(facts);

        result.IsSuccess.Should().BeFalse();
        result.Errors.Should().Contain(message);
    }

    [Fact]
    public void BuildOrchestratorResult_WhenBooleanFailureFlagsPresent_ReturnsFailure()
    {
        FactBag facts1 = new();
        facts1.Set("isSuccess", false);
        ScenarioExecutor.BuildOrchestratorResult(facts1).IsSuccess.Should().BeFalse();

        FactBag facts2 = new();
        facts2.Set("__rule.failed", true);
        ScenarioExecutor.BuildOrchestratorResult(facts2).IsSuccess.Should().BeFalse();

        FactBag facts3 = new();
        facts3.Set("errors", new List<string> { "First error", "Second error" });
        OrchestratorResult res3 = ScenarioExecutor.BuildOrchestratorResult(facts3);
        res3.IsSuccess.Should().BeFalse();
        res3.Errors.Should().Contain(["First error", "Second error"]);
    }

    private static ScenarioExecutor CreateExecutor(IRuleSetStore store)
    {
        MRuleContextJsonRegistry contextRegistry = new();
        contextRegistry.AddRuleContext<Dictionary<string, object?>>();

        RuleGraphParser graphParser = new(new MJsonSerializeService());
        SystemExecutionContextAccessor accessor = new();

        RulesEngineService engine = new(
            store,
            validator: new PassThroughRuleSetValidator(),
            executionContextAccessor: accessor,
            graphParser: graphParser,
            contextRegistry: contextRegistry);

        return new ScenarioExecutor(engine, store, accessor, new ProliferationOptions());
    }

    private sealed class PassThroughRuleSetValidator : IRuleSetDefinitionValidator
    {
        public RuleSetValidationResult Validate(string workflowName, string json) =>
            new() { WorkflowName = workflowName };
    }
}
