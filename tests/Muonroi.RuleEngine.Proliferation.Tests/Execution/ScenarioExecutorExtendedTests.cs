using System.Collections;
using System.Collections.ObjectModel;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Core.Abstractions.SeedWorks;
using Muonroi.RuleEngine.Runtime.Adapters;
using Muonroi.RuleEngine.Runtime.Rules;
using Muonroi.Tenancy.Core;

namespace Muonroi.RuleEngine.Proliferation.Tests.Execution;

public sealed class ScenarioExecutorExtendedTests
{
    private sealed class PassThroughValidator : IRuleSetDefinitionValidator
    {
        public RuleSetValidationResult Validate(string workflowName, string json) =>
            new() { WorkflowName = workflowName };
    }

    /// <summary>Implements IDictionary without IReadOnlyDictionary to exercise the IDictionary branch.</summary>
    private sealed class MutableOnlyDict(Dictionary<string, object?> inner) : IDictionary<string, object?>
    {
        public object? this[string key] { get => inner[key]; set => inner[key] = value; }
        public ICollection<string> Keys => inner.Keys;
        public ICollection<object?> Values => inner.Values;
        public int Count => inner.Count;
        public bool IsReadOnly => false;
        public void Add(string key, object? value) => inner.Add(key, value);
        public void Add(KeyValuePair<string, object?> item) => ((ICollection<KeyValuePair<string, object?>>)inner).Add(item);
        public void Clear() => inner.Clear();
        public bool Contains(KeyValuePair<string, object?> item) => ((ICollection<KeyValuePair<string, object?>>)inner).Contains(item);
        public bool ContainsKey(string key) => inner.ContainsKey(key);
        public void CopyTo(KeyValuePair<string, object?>[] array, int arrayIndex) => ((ICollection<KeyValuePair<string, object?>>)inner).CopyTo(array, arrayIndex);
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => inner.GetEnumerator();
        public bool Remove(string key) => inner.Remove(key);
        public bool Remove(KeyValuePair<string, object?> item) => ((ICollection<KeyValuePair<string, object?>>)inner).Remove(item);
        public bool TryGetValue(string key, out object? value) => inner.TryGetValue(key, out value);
        IEnumerator IEnumerable.GetEnumerator() => inner.GetEnumerator();
    }

    private static ScenarioExecutor CreateExecutor(
        IRuleSetStore store,
        ProliferationOptions? options = null,
        IMLog<ScenarioExecutor>? logger = null)
    {
        MRuleContextJsonRegistry contextRegistry = new();
        contextRegistry.AddRuleContext<Dictionary<string, object?>>();
        RuleGraphParser graphParser = new(new MJsonSerializeService());
        SystemExecutionContextAccessor accessor = new();
        RulesEngineService engine = new(
            store,
            validator: new PassThroughValidator(),
            executionContextAccessor: accessor,
            graphParser: graphParser,
            contextRegistry: contextRegistry);

        return new ScenarioExecutor(engine, store, accessor, options ?? new ProliferationOptions(), logger);
    }

    private static NeuronScenario MakeScenario(
        string id,
        string? graph = null,
        string? expected = "should pass",
        string? tenantId = null)
    {
        using JsonDocument doc = JsonDocument.Parse("""{"amount":10}""");
        return new NeuronScenario
        {
            Id = id,
            SeedRuleCode = "WF_TEST",
            ScenarioName = "Test",
            ProliferationReason = "Reason",
            InputFacts = doc.RootElement.Clone(),
            ExpectedBehavior = expected,
            GeneratedRuleFlowGraph = graph,
            TenantId = tenantId,
            CreatedAt = DateTimeOffset.UtcNow
        };
    }

    [Fact]
    public async Task ExecuteAsync_SetsAndRestoresTenantId_AndHandlesMissingRuleSetError()
    {
        TenantContext.CurrentTenantId = "original-tenant";
        try
        {
            Mock<IRuleSetStore> store = new();
            string? observedTenant = null;
            store.Setup(s => s.GetAsync("WF_TEST", null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    observedTenant = TenantContext.CurrentTenantId;
                    return null;
                });

            Mock<IMLog<ScenarioExecutor>> logger = new();
            ScenarioExecutor sut = CreateExecutor(store.Object, logger: logger.Object);

            ScenarioResult result = await sut.ExecuteAsync(MakeScenario("sc-missing", tenantId: "tenant-xyz"));

            observedTenant.Should().Be("tenant-xyz");
            TenantContext.CurrentTenantId.Should().Be("original-tenant");
            result.IsSuccess.Should().BeFalse();
            result.MatchesExpectation.Should().BeFalse();
            result.ActualBehavior.Should().StartWith("error:");
        }
        finally
        {
            TenantContext.CurrentTenantId = null;
        }
    }

    [Fact]
    public async Task ExecuteAsync_Timeout_ReturnsTimeoutResult()
    {
        Mock<IRuleSetStore> store = new();
        store.Setup(s => s.GetAsync("WF_TEST", null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        Mock<IMLog<ScenarioExecutor>> logger = new();
        ScenarioExecutor sut = CreateExecutor(store.Object, new ProliferationOptions { ScenarioExecutionTimeoutSeconds = 5 }, logger.Object);

        ScenarioResult result = await sut.ExecuteAsync(MakeScenario("sc-timeout"), CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.MatchesExpectation.Should().BeFalse();
        result.ActualBehavior.Should().Be("timeout");
        result.Errors.Should().ContainSingle(e => e.Contains("timed out"));
    }

    [Fact]
    public async Task ExecuteAsync_RuleEvaluationMInternalException_ReturnsFailedAndEvaluatesExpectation()
    {
        Mock<IRuleSetStore> store = new();
        store.Setup(s => s.GetAsync("WF_TEST", null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new MInternalException("Credit score below threshold"));

        Mock<IMLog<ScenarioExecutor>> logger = new();
        ScenarioExecutor sut = CreateExecutor(store.Object, logger: logger.Object);

        ScenarioResult result = await sut.ExecuteAsync(MakeScenario("sc-rej", expected: "should reject"));

        result.IsSuccess.Should().BeFalse();
        result.MatchesExpectation.Should().BeTrue();
        result.ActualBehavior.Should().Be("failed: Credit score below threshold");
        result.Errors.Should().Equal("Credit score below threshold");
        result.OutputFacts.Should().NotBeNull();
    }

    [Theory]
    [InlineData("Rule is not registered")]
    [InlineData("Unknown rule code FOO")]
    [InlineData("No rule implementations found")]
    [InlineData("Engine not available")]
    [InlineData("Invalid or empty graph JSON")]
    [InlineData("Rule requires 'contextType'")]
    [InlineData("Context type mismatch detected")]
    public async Task ExecuteAsync_InfrastructureMInternalException_TreatedAsErrorNotRuleFailure(string message)
    {
        Mock<IRuleSetStore> store = new();
        store.Setup(s => s.GetAsync("WF_TEST", null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new MInternalException(message));

        ScenarioExecutor sut = CreateExecutor(store.Object);

        ScenarioResult result = await sut.ExecuteAsync(MakeScenario("sc-infra", expected: "should fail"));

        result.IsSuccess.Should().BeFalse();
        result.MatchesExpectation.Should().BeFalse();
        result.ActualBehavior.Should().StartWith("error:");
    }

    [Theory]
    [InlineData("should reject invalid order", false, true)]
    [InlineData("should be rejected by policy", false, true)]
    [InlineData("should deny access", false, true)]
    [InlineData("should deny access", true, false)]
    [InlineData("custom behavior text", true, true)]
    [InlineData("custom behavior text", false, false)]
    public void EvaluateExpectation_CoversAllPrefixesAndDefault(string expected, bool isSuccess, bool expectedMatch)
    {
        OrchestratorResult res = isSuccess
            ? OrchestratorResult.Success(ExecutionMode.BestEffort, new FactBag(), new Dictionary<string, RuleResult>())
            : OrchestratorResult.Failure(ExecutionMode.BestEffort, new FactBag(), new Dictionary<string, RuleResult>(), ["err"], []);

        ScenarioExecutor.EvaluateExpectation(expected, res).Should().Be(expectedMatch);
    }

    [Fact]
    public void BuildOrchestratorResult_InspectsExplicitFailureFacts_AllValueKinds()
    {
        using JsonDocument falseDoc = JsonDocument.Parse("false");
        using JsonDocument trueDoc = JsonDocument.Parse("true");
        using JsonDocument strDoc = JsonDocument.Parse("\"json-error-msg\"");
        using JsonDocument arrDoc = JsonDocument.Parse("""["arrErr1", 42, "   "]""");

        FactBag facts = new();
        facts.Set("__trace.skipMe", "ignored");
        facts.Set("isValid", falseDoc.RootElement.Clone());
        facts.Set("approved", "false");
        facts.Set("passed", true); // not false -> ignored
        facts.Set("isError", trueDoc.RootElement.Clone());
        facts.Set("rejected", "true");
        facts.Set("errorMessage", strDoc.RootElement.Clone());
        facts.Set("failureReason", "   "); // whitespace -> ignored
        facts.Set("errorCode", 123); // non-string -> ignored
        facts.Set("__errors", "single-err-string");
        facts.Set("validationErrors", arrDoc.RootElement.Clone());
        facts.Set("status", "denied");
        facts.Set("outcome", "ok"); // not in FailureStatusStrings -> ignored
        facts.Set("evaluationResult", "invalid");

        OrchestratorResult result = ScenarioExecutor.BuildOrchestratorResult(facts);

        result.IsSuccess.Should().BeFalse();
        result.Errors.Should().Contain("Fact 'isValid' indicated failure (false).");
        result.Errors.Should().Contain("Fact 'approved' indicated failure (false).");
        result.Errors.Should().Contain("Fact 'isError' indicated failure (true).");
        result.Errors.Should().Contain("Fact 'rejected' indicated failure (true).");
        result.Errors.Should().Contain("json-error-msg");
        result.Errors.Should().Contain("single-err-string");
        result.Errors.Should().Contain("arrErr1");
        result.Errors.Should().Contain("42");
        result.Errors.Should().Contain("Fact 'status' reported 'denied'.");
        result.Errors.Should().Contain("Fact 'evaluationResult' reported 'invalid'.");
    }

    [Fact]
    public void BuildOrchestratorResult_GraphNodes_PassedErroredAndOnFalseHandled()
    {
        // Case 1: Node fails but is handled by a passing on-false branch target
        string graphWithOnFalse = """
            {
              "FlowGraph": {
                "Edges": [
                  "not-an-object",
                  { "EdgeType": "always", "Source": "n1", "Target": "n2" },
                  { "EdgeType": "on-false", "Source": "", "Target": "fallback" },
                  { "EdgeType": "on-false", "Source": "check", "Target": "fallback" }
                ]
              }
            }
            """;

        FactBag handledFacts = new();
        handledFacts.Set("__graph.node.check.executed", true);
        handledFacts.Set("__graph.node.check.passed", false);
        handledFacts.Set("__graph.node.fallback.executed", true);
        handledFacts.Set("__graph.node.fallback.passed", true);
        handledFacts.Set("__graph.routedFailures", new object[]
        {
            new Dictionary<string, object?> { ["nodeId"] = "check", ["errors"] = new[] { "handled error" } }
        });

        OrchestratorResult handledResult = ScenarioExecutor.BuildOrchestratorResult(handledFacts, graphWithOnFalse);
        handledResult.IsSuccess.Should().BeTrue();
        handledResult.RuleResults["check"].IsSuccess.Should().BeTrue();

        // Case 2: Errored node with IReadOnlyDictionary result message + failed node with MutableOnlyDict result message + routed failures
        FactBag errFacts = new();
        errFacts.Set("__graph.node.nErr.executed", true);
        errFacts.Set("__graph.node.nErr.errored", true);
        errFacts.Set("__graph.node.nErr.result", new ReadOnlyDictionary<string, object?>(
            new Dictionary<string, object?> { ["message"] = "Node exploded" }));

        errFacts.Set("__graph.node.nErrNoMsg.executed", true);
        errFacts.Set("__graph.node.nErrNoMsg.errored", true);
        errFacts.Set("__graph.node.nErrNoMsg.result", "plain-string-not-dict");

        errFacts.Set("__graph.node.nFail.executed", true);
        errFacts.Set("__graph.node.nFail.passed", false);
        errFacts.Set("__graph.node.nFail.result", new MutableOnlyDict(
            new Dictionary<string, object?> { ["message"] = "Mutable dict message" }));

        errFacts.Set("__graph.routedFailures", new object[]
        {
            new ReadOnlyDictionary<string, object?>(new Dictionary<string, object?>
            {
                ["nodeId"] = "r1",
                ["errors"] = new[] { "routed-1" }
            }),
            new MutableOnlyDict(new Dictionary<string, object?>
            {
                // missing nodeId and errors -> default message
            })
        });

        Mock<IMLog<ScenarioExecutor>> logger = new();
        OrchestratorResult errResult = ScenarioExecutor.BuildOrchestratorResult(errFacts, "{invalid json", logger.Object);

        errResult.IsSuccess.Should().BeFalse();
        errResult.Errors.Should().Contain("Node exploded");
        errResult.Errors.Should().Contain("Node 'nErrNoMsg' errored during execution.");
        errResult.Errors.Should().Contain("Mutable dict message");
        errResult.Errors.Should().Contain("routed-1");
        errResult.Errors.Should().Contain("Routed failure at node 'unknown'.");
    }

    [Fact]
    public void BuildOrchestratorResult_ResultSummaryObject_HandlesReadOnlyMutableAndJsonElement()
    {
        // IReadOnlyDictionary with message
        FactBag f1 = new();
        f1.Set("result", new ReadOnlyDictionary<string, object?>(new Dictionary<string, object?>
        {
            ["isPass"] = false,
            ["message"] = "RO dict fail"
        }));
        ScenarioExecutor.BuildOrchestratorResult(f1).Errors.Should().Contain("RO dict fail");

        // MutableOnlyDict with errorCode only
        FactBag f2 = new();
        f2.Set("result", new MutableOnlyDict(new Dictionary<string, object?>
        {
            ["isSuccess"] = false,
            ["errorCode"] = "ERR_42"
        }));
        ScenarioExecutor.BuildOrchestratorResult(f2).Errors.Should().Contain("ERR_42");

        // JsonElement with isPass=false and no message/errorCode -> fallback message
        using JsonDocument jDoc = JsonDocument.Parse("""{"isPass":false}""");
        FactBag f3 = new();
        f3.Set("result", jDoc.RootElement.Clone());
        ScenarioExecutor.BuildOrchestratorResult(f3).Errors.Should().Contain("Rule evaluation returned isPass=false.");

        // JsonElement with errorCode and message
        using JsonDocument jDoc2 = JsonDocument.Parse("""{"isSuccess":false,"errorCode":"E1","message":"Json summary fail"}""");
        FactBag f4 = new();
        f4.Set("result", jDoc2.RootElement.Clone());
        ScenarioExecutor.BuildOrchestratorResult(f4).Errors.Should().Contain("Json summary fail");
    }

    [Fact]
    public void BuildOrchestratorResult_LegacyWorkflowOutputActionsCheck()
    {
        string legacyArray = """[{"Rules":["bad",{"Actions":{"OnSuccess":{"Name":"OutputExpression"}}}]}]""";
        OrchestratorResult r1 = ScenarioExecutor.BuildOrchestratorResult(new FactBag(), legacyArray);
        r1.IsSuccess.Should().BeFalse();
        r1.Errors.Should().Contain("No rules matched in legacy workflow.");

        string legacyLower = """{"rules":[{"actions":{"onSuccess":{}}}]}""";
        ScenarioExecutor.BuildOrchestratorResult(new FactBag(), legacyLower).IsSuccess.Should().BeFalse();

        string flowGraphEmpty = """{"flowGraph":{"nodes":[]}}""";
        ScenarioExecutor.BuildOrchestratorResult(new FactBag(), flowGraphEmpty).IsSuccess.Should().BeTrue();

        string noRules = """{"rules":[]}""";
        ScenarioExecutor.BuildOrchestratorResult(new FactBag(), noRules).IsSuccess.Should().BeTrue();

        string nonObject = """[123]""";
        ScenarioExecutor.BuildOrchestratorResult(new FactBag(), nonObject).IsSuccess.Should().BeTrue();

        Mock<IMLog<ScenarioExecutor>> logger = new();
        ScenarioExecutor.BuildOrchestratorResult(new FactBag(), "{bad-json", logger.Object).IsSuccess.Should().BeTrue();
    }
}
