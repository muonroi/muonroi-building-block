using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Muonroi.Core.Abstractions.Context;
using Muonroi.RuleEngine.Abstractions;
using Muonroi.RuleEngine.Abstractions.Authoring;
using Muonroi.RuleEngine.Runtime.Rules;
using Muonroi.RuleEngine.Runtime.Web.Controllers;
using Muonroi.RuleEngine.Runtime.Web.Models;
using Muonroi.RuleEngine.Runtime.Web.Services;

namespace Muonroi.RuleEngine.Runtime.Web.Tests;

public sealed class ConfigurableAuthoringManifestProvider(Func<MRuleAuthoringManifest> factory)
    : IRuleAuthoringManifestProvider
{
    public MRuleAuthoringManifest GetManifest() => factory();
}

public sealed class MRuleFlowContractAndExecuteTests
{
    private sealed class ExposedRuleFlowExecuteController(
        RulesEngineService rulesEngineService,
        IRuleDryRunService dryRunService,
        ISystemExecutionContextAccessor executionContextAccessor)
        : MRuleFlowExecuteController(rulesEngineService, dryRunService, executionContextAccessor)
    {
        public static object MapOrchestrator(OrchestratorResult result, long elapsedMs) =>
            MapOrchestratorToMDryRunResponse(result, elapsedMs);

        public static object? Normalize(JsonElement element) => NormalizeJsonElement(element);
    }

    private static MDefaultRuleFlowContractProvider CreateProvider(
        MRuleAuthoringManifest? manifest,
        bool registerRegistryInDi = true,
        bool includeLogger = true)
    {
        ServiceCollection services = new();
        if (manifest is not null)
        {
            services.AddSingleton(new ConfigurableAuthoringManifestProvider(() => manifest));
        }

        ServiceProvider innerProvider = services.BuildServiceProvider();
        if (registerRegistryInDi)
        {
            MRuleAuthoringManifestRegistry registry = manifest is not null
                ? new MRuleAuthoringManifestRegistry(innerProvider, [typeof(ConfigurableAuthoringManifestProvider).Assembly])
                : new MRuleAuthoringManifestRegistry(innerProvider, [typeof(object).Assembly]);
            services.AddSingleton(registry);
        }

        ServiceProvider sp = services.BuildServiceProvider();
        ILogger<MDefaultRuleFlowContractProvider>? logger = includeLogger
            ? new Mock<ILogger<MDefaultRuleFlowContractProvider>>().Object
            : null;

        return new MDefaultRuleFlowContractProvider(sp, logger);
    }

    private static MRuleAuthoringManifest BuildSampleManifest()
    {
        return new MRuleAuthoringManifest
        {
            AssemblyName = "Test.Rules",
            AssemblyVersion = "1.0.0",
            Rules =
            [
                new MRuleAuthoringEntry
                {
                    Code = "NO_SCHEMA_RULE",
                    ContextSchema = null,
                    ProducedFacts = [],
                    ConsumedFacts = []
                },
                new MRuleAuthoringEntry
                {
                    Code = "EMPTY_SCHEMA_RULE",
                    ContextSchema = new MFactSchemaNode { TypeName = "Empty", Fields = [] },
                    ProducedFacts = [],
                    ConsumedFacts = []
                },
                new MRuleAuthoringEntry
                {
                    Code = "FCD_V4_RULES",
                    ContextSchema = new MFactSchemaNode
                    {
                        TypeName = "FlowSelf",
                        Fields = [new MFactSchemaField { Path = "self", Label = "Self", DataType = "string" }]
                    }
                },
                new MRuleAuthoringEntry
                {
                    Code = "FCD_V4_BARGE_VALID",
                    ContextSchema = new MFactSchemaNode
                    {
                        TypeName = "FcdContext",
                        Fields =
                        [
                            new MFactSchemaField
                            {
                                Path = "vessel",
                                Label = "Vessel",
                                DataType = "object",
                                Required = true,
                                Description = "Vessel details",
                                Children =
                                [
                                    new MFactSchemaField
                                    {
                                        Path = "vessel.name",
                                        Label = "Name",
                                        DataType = "string",
                                        Required = true,
                                        Children = []
                                    }
                                ]
                            }
                        ]
                    },
                    ConsumedFacts =
                    [
                        new MFactEntry { Key = "port.code", Label = "Port Code", ClrTypeName = "string" }
                    ],
                    ProducedFacts =
                    [
                        new MFactEntry
                        {
                            Key = "barge.result",
                            Label = "Barge Result",
                            ClrTypeName = "object",
                            Description = "Validation output",
                            Schema = new MFactSchemaNode
                            {
                                TypeName = "BargeResult",
                                Fields =
                                [
                                    new MFactSchemaField { Path = "ok", Label = "OK", DataType = "boolean", Required = true }
                                ]
                            }
                        },
                        new MFactEntry
                        {
                            Key = "barge.note",
                            Label = null,
                            ClrTypeName = null,
                            Description = null,
                            Schema = new MFactSchemaNode { TypeName = "Empty", Fields = [] }
                        },
                        new MFactEntry
                        {
                            Key = "barge.raw",
                            Label = null,
                            ClrTypeName = null,
                            Schema = null
                        }
                    ]
                }
            ]
        };
    }

    [Fact]
    public async Task MRuleFlowContractController_AllEndpoints_ReturnOkOrNotFound()
    {
        Mock<IMRuleFlowContractProvider> provider = new();
        MRuleContractSchema schema = new("Req", [new MRuleContractField("a", "A", "string", true, "desc", null)]);
        MRuleFlowContractLookupResponse lookup = new("rule", "R1", schema, null);
        MRuleFlowNodeContractResponse nodeResp = new("n1", "F1", schema, null, ["k1"]);
        IReadOnlyList<MRuleFlowSummary> summaries = [new MRuleFlowSummary("F1", "Flow 1", 2, 3)];

        provider.Setup(p => p.MGetContractAsync("rule", "R1", It.IsAny<CancellationToken>())).ReturnsAsync(lookup);
        provider.Setup(p => p.MGetContractAsync("rule", "MISSING", It.IsAny<CancellationToken>())).ReturnsAsync((MRuleFlowContractLookupResponse?)null);
        provider.Setup(p => p.MGetFlowContractAsync("F1", It.IsAny<CancellationToken>())).ReturnsAsync(lookup);
        provider.Setup(p => p.MGetFlowContractAsync("MISSING", It.IsAny<CancellationToken>())).ReturnsAsync((MRuleFlowContractLookupResponse?)null);
        provider.Setup(p => p.MGetNodeAuthoringContractAsync("F1", "n1", It.IsAny<CancellationToken>())).ReturnsAsync(nodeResp);
        provider.Setup(p => p.MGetNodeAuthoringContractAsync("F1", "MISSING", It.IsAny<CancellationToken>())).ReturnsAsync((MRuleFlowNodeContractResponse?)null);
        provider.Setup(p => p.MListFlowsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(summaries);

        MRuleFlowContractController controller = new(provider.Object);

        (await controller.MGetRuleContract("rule", "R1", CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>();
        (await controller.MGetRuleContract("rule", "MISSING", CancellationToken.None)).Result.Should().BeOfType<NotFoundResult>();

        (await controller.MGetFlowContract("F1", CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>();
        (await controller.MGetFlowContract("MISSING", CancellationToken.None)).Result.Should().BeOfType<NotFoundResult>();

        (await controller.MGetNodeContract("F1", "n1", CancellationToken.None)).Result.Should().BeOfType<OkObjectResult>();
        (await controller.MGetNodeContract("F1", "MISSING", CancellationToken.None)).Result.Should().BeOfType<NotFoundResult>();

        ActionResult<IReadOnlyList<MRuleFlowSummary>> listRes = await controller.MListFlowSummaries(CancellationToken.None);
        OkObjectResult okList = listRes.Result.Should().BeOfType<OkObjectResult>().Subject;
        okList.Value.Should().BeSameAs(summaries);

        // Exercise model records
        summaries[0].Code.Should().Be("F1");
        summaries[0].Name.Should().Be("Flow 1");
        summaries[0].ActiveVersion.Should().Be(2);
        summaries[0].TotalVersions.Should().Be(3);
        nodeResp.NodeId.Should().Be("n1");
        nodeResp.FlowCode.Should().Be("F1");
        nodeResp.AvailableInputKeys.Should().Equal("k1");
        schema.ContractName.Should().Be("Req");
        schema.Fields[0].Required.Should().BeTrue();
        schema.Fields[0].Description.Should().Be("desc");
    }

    [Fact]
    public async Task MDefaultRuleFlowContractProvider_MGetContractAsync_CoversFoundEmptyAndMissing()
    {
        MDefaultRuleFlowContractProvider provider = CreateProvider(BuildSampleManifest());

        MRuleFlowContractLookupResponse? found = await provider.MGetContractAsync("rule", "FCD_V4_BARGE_VALID");
        found.Should().NotBeNull();
        found!.SourceType.Should().Be("rule");
        found.SourceCode.Should().Be("FCD_V4_BARGE_VALID");
        found.RequestContract.Should().NotBeNull();
        found.RequestContract!.Fields.Should().ContainSingle();
        found.RequestContract.Fields[0].Children.Should().ContainSingle(c => c.Path == "vessel.name");
        found.ResponseContract.Should().NotBeNull();
        found.ResponseContract!.Fields.Should().HaveCount(3);
        found.ResponseContract.Fields[0].Children.Should().ContainSingle(c => c.Path == "ok");
        found.ResponseContract.Fields[1].Label.Should().Be("barge.note");
        found.ResponseContract.Fields[1].DataType.Should().Be("object");
        found.ResponseContract.Fields[1].Children.Should().BeNull();
        found.ResponseContract.Fields[2].Children.Should().BeNull();

        MRuleFlowContractLookupResponse? noSchema = await provider.MGetContractAsync("rule", "NO_SCHEMA_RULE");
        noSchema.Should().NotBeNull();
        noSchema!.RequestContract.Should().BeNull();
        noSchema.ResponseContract.Should().BeNull();

        MRuleFlowContractLookupResponse? emptySchema = await provider.MGetContractAsync("rule", "EMPTY_SCHEMA_RULE");
        emptySchema.Should().NotBeNull();
        emptySchema!.RequestContract.Should().BeNull();

        MRuleFlowContractLookupResponse? missing = await provider.MGetContractAsync("rule", "UNKNOWN");
        missing.Should().BeNull();

        // Also test without logger and without pre-registered registry
        MDefaultRuleFlowContractProvider fallbackProvider = CreateProvider(null, registerRegistryInDi: false, includeLogger: false);
        (await fallbackProvider.MGetContractAsync("rule", "DOES_NOT_EXIST_ANYWHERE")).Should().BeNull();
    }

    [Fact]
    public async Task MDefaultRuleFlowContractProvider_MGetFlowContractAsync_CoversPrefixFallbackAndEmpty()
    {
        MDefaultRuleFlowContractProvider provider = CreateProvider(BuildSampleManifest());

        // Strategy 1: prefix match skips self ("FCD_V4_RULES") and finds "FCD_V4_BARGE_VALID"
        MRuleFlowContractLookupResponse? matchedByPrefix = await provider.MGetFlowContractAsync("FCD_V4_RULES");
        matchedByPrefix.Should().NotBeNull();
        matchedByPrefix!.SourceType.Should().Be("flow");
        matchedByPrefix.RequestContract.Should().NotBeNull();
        matchedByPrefix.RequestContract!.ContractName.Should().Be("FCD_V4_RULES.Request");
        matchedByPrefix.ResponseContract.Should().NotBeNull();

        // Strategy 2: no underscore -> empty prefix -> falls back to firstWithSchema
        MRuleFlowContractLookupResponse? fallbackNoUnderscore = await provider.MGetFlowContractAsync("SINGLEWORD");
        fallbackNoUnderscore.Should().NotBeNull();
        fallbackNoUnderscore!.RequestContract.Should().NotBeNull();

        // Strategy 2: prefix has no match -> falls back to firstWithSchema
        MRuleFlowContractLookupResponse? fallbackUnmatchedPrefix = await provider.MGetFlowContractAsync("OTHER_FLOW");
        fallbackUnmatchedPrefix.Should().NotBeNull();
        fallbackUnmatchedPrefix!.RequestContract.Should().NotBeNull();

        // Empty registry -> null schemas
        MDefaultRuleFlowContractProvider emptyProvider = CreateProvider(null, registerRegistryInDi: true, includeLogger: true);
        MRuleFlowContractLookupResponse? emptyFlow = await emptyProvider.MGetFlowContractAsync("ANY_FLOW");
        emptyFlow.Should().NotBeNull();
        emptyFlow!.RequestContract.Should().BeNull();
        emptyFlow.ResponseContract.Should().BeNull();

        // Also empty registry without logger
        MDefaultRuleFlowContractProvider emptyNoLog = CreateProvider(null, registerRegistryInDi: true, includeLogger: false);
        (await emptyNoLog.MGetFlowContractAsync("ANY_FLOW"))!.RequestContract.Should().BeNull();
    }

    [Fact]
    public async Task MDefaultRuleFlowContractProvider_MGetNodeAuthoringContractAsync_AndListFlows()
    {
        MDefaultRuleFlowContractProvider provider = CreateProvider(BuildSampleManifest());

        // Direct match with ConsumedFacts
        MRuleFlowNodeContractResponse? direct = await provider.MGetNodeAuthoringContractAsync("FCD_V4_RULES", "FCD_V4_BARGE_VALID");
        direct.Should().NotBeNull();
        direct!.AvailableInputKeys.Should().Equal("port.code");
        direct.RequestScope.Should().NotBeNull();
        direct.ResponseDelta.Should().NotBeNull();

        // Direct match without ConsumedFacts
        MRuleFlowNodeContractResponse? noConsumed = await provider.MGetNodeAuthoringContractAsync("FCD_V4_RULES", "NO_SCHEMA_RULE");
        noConsumed.Should().NotBeNull();
        noConsumed!.AvailableInputKeys.Should().BeNull();

        // Prefix strip "node-rule-" matches "barge" -> "FCD_V4_BARGE_VALID"
        MRuleFlowNodeContractResponse? prefixMatch = await provider.MGetNodeAuthoringContractAsync("FCD_V4_RULES", "node-rule-barge");
        prefixMatch.Should().NotBeNull();
        prefixMatch!.RequestScope!.ContractName.Should().Be("FCD_V4_BARGE_VALID.Request");

        // Prefix strip "node-rule-" no match -> falls back to flow
        MRuleFlowNodeContractResponse? prefixNoMatch = await provider.MGetNodeAuthoringContractAsync("FCD_V4_RULES", "node-rule-nonexistent");
        prefixNoMatch.Should().NotBeNull();
        prefixNoMatch!.RequestScope.Should().NotBeNull();

        // Non-prefixed unknown node -> falls back to flow
        MRuleFlowNodeContractResponse? genericNode = await provider.MGetNodeAuthoringContractAsync("FCD_V4_RULES", "act-1");
        genericNode.Should().NotBeNull();
        genericNode!.RequestScope.Should().NotBeNull();

        // Empty registry -> null scopes
        MDefaultRuleFlowContractProvider emptyProvider = CreateProvider(null, registerRegistryInDi: true);
        MRuleFlowNodeContractResponse? missing = await emptyProvider.MGetNodeAuthoringContractAsync("F1", "node-rule-x");
        missing.Should().NotBeNull();
        missing!.RequestScope.Should().BeNull();
        missing.ResponseDelta.Should().BeNull();

        // MListFlowsAsync
        IReadOnlyList<MRuleFlowSummary> flows = await provider.MListFlowsAsync();
        flows.Should().BeEmpty();
    }

    [Fact]
    public async Task MRuleFlowExecuteController_ExecuteAsync_NotFound_AndSuccessWithRichFactsAndTraces()
    {
        Mock<IRuleSetStore> store = new();
        store.Setup(s => s.GetAsync("MissingFlow", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        store.Setup(s => s.GetAsync("OrderFlow", 2, It.IsAny<CancellationToken>()))
            .ReturnsAsync("""{"WorkflowName":"OrderFlow","Rules":[]}""");

        RulesEngineService rulesEngine = new(store.Object, null, null, null, null, null, null, null);
        Mock<IRuleDryRunService> dryRun = new();
        IReadOnlyDictionary<string, object?>? capturedFacts = null;
        string? capturedTenant = null;

        dryRun.Setup(d => d.RunAsync(
                It.IsAny<string>(),
                RuleSetFormat.Json,
                It.IsAny<IReadOnlyDictionary<string, object?>>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, RuleSetFormat, IReadOnlyDictionary<string, object?>, string?, CancellationToken>((_, _, facts, tenant, _) =>
            {
                capturedFacts = facts;
                capturedTenant = tenant;
            })
            .ReturnsAsync(new RuleDryRunResult
            {
                RulesMatched = true,
                Errors = [],
                OutputFacts = new Dictionary<string, object?> { ["discount"] = 10 },
                Traces =
                [
                    new RuleExecutionTrace
                    {
                        RuleName = "R1",
                        Matched = true,
                        InputFactsJson = """{"a":1}""",
                        OutputFactsJson = """{"a":1,"discount":10}""",
                        ChangedFactKeys = ["discount"],
                        ElapsedMs = 5
                    },
                    new RuleExecutionTrace
                    {
                        RuleName = "R2",
                        Matched = false,
                        FailReason = "Condition false",
                        InputFactsJson = null,
                        OutputFactsJson = null
                    }
                ]
            });

        SystemExecutionContextAccessor accessor = new();
        accessor.Set(SystemExecutionContext.Empty.With(tenantId: "tenant-xyz"));
        ExposedRuleFlowExecuteController controller = new(rulesEngine, dryRun.Object, accessor);

        // 1. Not found
        using JsonDocument emptyObj = JsonDocument.Parse("{}");
        (await controller.ExecuteAsync("MissingFlow", null, emptyObj.RootElement.Clone()))
            .Should().BeOfType<NotFoundObjectResult>();

        // 2. Rich object inputFacts
        using JsonDocument richDoc = JsonDocument.Parse(
            """{"n":null,"t":true,"f":false,"s":"hi","i":42,"d":3.14,"arr":[1,"x"],"obj":{"nested":true}}""");
        OkObjectResult ok = (await controller.ExecuteAsync("OrderFlow", 2, richDoc.RootElement.Clone()))
            .Should().BeOfType<OkObjectResult>().Subject;

        capturedTenant.Should().Be("tenant-xyz");
        capturedFacts.Should().NotBeNull();
        capturedFacts!["n"].Should().BeNull();
        capturedFacts["t"].Should().Be(true);
        capturedFacts["f"].Should().Be(false);
        capturedFacts["s"].Should().Be("hi");
        capturedFacts["i"].Should().Be(42L);
        capturedFacts["d"].Should().Be(3.14d);
        capturedFacts["arr"].Should().BeOfType<List<object?>>();
        capturedFacts["obj"].Should().BeOfType<Dictionary<string, object?>>();

        string serialized = JsonSerializer.Serialize(ok.Value);
        serialized.Should().Contain("\"isSuccess\":true");
        serialized.Should().Contain("\"evaluationResult\":\"passed\"");
        serialized.Should().Contain("\"evaluationResult\":\"failed\"");

        // 3. Non-object inputFacts (array) + failed dry-run (RulesMatched=true but Errors non-empty)
        dryRun.Setup(d => d.RunAsync(
                It.IsAny<string>(),
                RuleSetFormat.Json,
                It.IsAny<IReadOnlyDictionary<string, object?>>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RuleDryRunResult
            {
                RulesMatched = true,
                Errors = ["Something failed"],
                Traces = []
            });
        using JsonDocument arrDoc = JsonDocument.Parse("[1, 2]");
        OkObjectResult okErr = (await controller.ExecuteAsync("OrderFlow", 2, arrDoc.RootElement.Clone()))
            .Should().BeOfType<OkObjectResult>().Subject;
        JsonSerializer.Serialize(okErr.Value).Should().Contain("\"isSuccess\":false");

        // 4. Dry-run with RulesMatched=false
        dryRun.Setup(d => d.RunAsync(
                It.IsAny<string>(),
                RuleSetFormat.Json,
                It.IsAny<IReadOnlyDictionary<string, object?>>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RuleDryRunResult { RulesMatched = false, Errors = [], Traces = [] });
        OkObjectResult okFalse = (await controller.ExecuteAsync("OrderFlow", 2, emptyObj.RootElement.Clone()))
            .Should().BeOfType<OkObjectResult>().Subject;
        JsonSerializer.Serialize(okFalse.Value).Should().Contain("\"isSuccess\":false");
    }

    [Fact]
    public void MRuleFlowExecuteController_MapOrchestratorToMDryRunResponse_CoversDirectMappedUnmappedAndTraces()
    {
        FactBag facts = new();
        // Direct match node: act-count
        facts["__graph.node.act-count.executed"] = true;
        facts["__graph.node.act-count.passed"] = true;
        facts["__graph.node.act-count.errored"] = false;
        facts["__graph.node.act-count.result"] = new Dictionary<string, object?> { ["message"] = "Count ok" };
        facts["__node.act-count.total"] = 99;
        facts["__trace.node.act-count.input"] = new Dictionary<string, object?> { ["in"] = 1 };
        facts["__trace.node.act-count.output"] = new Dictionary<string, object?> { ["total"] = 99 };

        // Unmapped graph node paired with unmapped ruleCode "FCD_V4_LINER_VALID"
        facts["__graph.node.rule-liner.executed"] = true;
        facts["__graph.node.rule-liner.passed"] = false;
        facts["__graph.node.rule-liner.errored"] = true;
        facts["__graph.node.rule-liner.result"] = new Dictionary<string, object?> { ["other"] = "no-msg" };
        facts["__trace.node.rule-liner.input"] = new Dictionary<string, object?>(); // empty -> null snapshot
        facts["__trace.node.rule-liner.output"] = new Dictionary<string, object?>(); // empty -> null snapshot

        // Non-executed graph key (should not be added to graphNodeIds)
        facts["__graph.node.other.passed"] = true;

        // Clean business fact
        facts["orderId"] = "ORD-1";

        Dictionary<string, RuleResult> ruleResults = new()
        {
            ["act-count"] = RuleResult.Passed(),
            ["FCD_V4_LINER_VALID"] = RuleResult.Failure("Liner invalid"),
            ["UNMAPPED_NO_GRAPH"] = RuleResult.Passed()
        };

        OrchestratorResult orch = OrchestratorResult.Failure(
            ExecutionMode.AllOrNothing,
            facts,
            ruleResults,
            ["Liner invalid"],
            []);

        object mapped = ExposedRuleFlowExecuteController.MapOrchestrator(orch, 42);
        string json = JsonSerializer.Serialize(mapped);
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        root.GetProperty("isSuccess").GetBoolean().Should().BeFalse();
        root.GetProperty("executionTimeMs").GetInt64().Should().Be(42);
        root.GetProperty("factBag").TryGetProperty("__graph.node.act-count.executed", out _).Should().BeTrue();
        root.GetProperty("factBagClean").TryGetProperty("__graph.node.act-count.executed", out _).Should().BeFalse();
        root.GetProperty("factBagClean").TryGetProperty("__trace.node.act-count.input", out _).Should().BeFalse();
        root.GetProperty("factBagClean").GetProperty("orderId").GetString().Should().Be("ORD-1");

        JsonElement results = root.GetProperty("results");
        results.GetArrayLength().Should().Be(3);

        JsonElement r0 = results[0];
        r0.GetProperty("ruleName").GetString().Should().Be("act-count");
        r0.GetProperty("status").GetProperty("executed").GetBoolean().Should().BeTrue();
        r0.GetProperty("status").GetProperty("passed").GetBoolean().Should().BeTrue();
        r0.GetProperty("status").GetProperty("errored").GetBoolean().Should().BeFalse();
        r0.GetProperty("status").GetProperty("message").GetString().Should().Be("Count ok");
        r0.GetProperty("businessFacts").GetProperty("total").GetInt32().Should().Be(99);
        r0.GetProperty("inputSnapshot").GetProperty("in").GetInt32().Should().Be(1);
        r0.GetProperty("outputSnapshot").GetProperty("total").GetInt32().Should().Be(99);

        JsonElement r1 = results[1];
        r1.GetProperty("ruleName").GetString().Should().Be("FCD_V4_LINER_VALID");
        r1.GetProperty("status").GetProperty("errored").GetBoolean().Should().BeTrue();
        r1.GetProperty("status").GetProperty("message").ValueKind.Should().Be(JsonValueKind.Null);
        r1.GetProperty("inputSnapshot").ValueKind.Should().Be(JsonValueKind.Null);
        r1.GetProperty("outputSnapshot").ValueKind.Should().Be(JsonValueKind.Null);

        JsonElement r2 = results[2];
        r2.GetProperty("ruleName").GetString().Should().Be("UNMAPPED_NO_GRAPH");
        r2.GetProperty("outputs").ValueKind.Should().Be(JsonValueKind.Null);
        r2.GetProperty("businessFacts").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public void MRuleFlowExecuteController_MapOrchestrator_WithNoUnmappedNodesAndNonDictResult()
    {
        FactBag facts = new();
        facts["__graph.node.R1.executed"] = true;
        facts["__graph.node.R1.result"] = "plain-string-not-dict";

        OrchestratorResult orch = OrchestratorResult.Success(
            ExecutionMode.BestEffort,
            facts,
            new Dictionary<string, RuleResult> { ["R1"] = RuleResult.Passed() });

        object mapped = ExposedRuleFlowExecuteController.MapOrchestrator(orch, 5);
        string json = JsonSerializer.Serialize(mapped);
        json.Should().Contain("\"isSuccess\":true");
        json.Should().Contain("\"message\":null");
    }
}
