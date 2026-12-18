using DecisionTableModel = Muonroi.RuleEngine.DecisionTable.Models.DecisionTable;
using Microsoft.Extensions.Logging;
using Muonroi.Templating.Abstractions;

namespace Muonroi.RuleEngine.Runtime.Tests;

public class RulesEngineServiceFlowAndSubFlowCoverageTests
{
    public sealed class FlowTestCtx
    {
        public int Amount { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class FactBagContextProjector : IContextProjector<FactBagRuleContext>
    {
        public IReadOnlyDictionary<string, object?> Project(FactBagRuleContext context)
        {
            Dictionary<string, object?> map = new(StringComparer.OrdinalIgnoreCase);
            foreach (string key in context.Facts.Keys)
            {
                map[key] = context.Facts[key];
            }

            return map;
        }
    }

    private static string BuildMultiNodeGraphJson(string workflowName, bool includeFailingCondition = false)
    {
        string feelExpr = includeFailingCondition ? "amount > 9999" : "amount > 10";
        return $$$"""
        {
          "workflowName": "{{{workflowName}}}",
          "schemaVersion": "1.0",
          "flowGraph": {
            "nodes": [
              { "id": "start", "type": "trigger", "data": {} },
              {
                "id": "n-js",
                "type": "condition",
                "data": {
                  "expression": { "language": "javascript", "body": "(typeof Amount !== 'undefined' ? Amount : amount) > 10" }
                }
              },
              {
                "id": "n-feel",
                "type": "condition",
                "data": {
                  "expression": { "language": "feel", "body": "{{{feelExpr}}}" },
                  "outputFields": [
                    { "path": "feelOut", "valueExpression": "amount * 2", "dataType": "number" }
                  ]
                }
              },
              {
                "id": "n-liquid",
                "type": "liquid",
                "data": {
                  "expression": { "language": "scriban", "body": "Hi {{ name }}" },
                  "liquidConfig": { "outputFormat": "text", "outputFactKey": "greeting" }
                }
              },
              {
                "id": "n-dt",
                "type": "decision-table",
                "data": {
                  "decisionTableId": "dt-1",
                  "failOnNoMatch": false
                }
              },
              {
                "id": "n-sub",
                "type": "sub-flow",
                "data": {
                  "subFlowConfig": {
                    "targetFlowCode": "child-leaf",
                    "inputMappings": [
                      { "sourcePath": "amount", "targetPath": "amount" }
                    ],
                    "outputMappings": [
                      { "childPath": "leafTag", "parentPath": "fromLeaf", "exposeToParent": true }
                    ]
                  }
                }
              },
              {
                "id": "n-conn",
                "type": "connector",
                "data": {
                  "connectorType": "http",
                  "connectorConfig": { "path": "/ok" },
                  "credentialId": "cred-1"
                }
              },
              {
                "id": "n-action-only",
                "type": "action",
                "data": {
                  "outputFields": [
                    { "path": "computedTag", "valueExpression": "\"done\"", "dataType": "string" }
                  ]
                }
              },
              { "id": "n-empty-action", "type": "action", "data": {} }
            ],
            "edges": [
              { "id": "e1", "source": "start", "target": "n-js" },
              { "id": "e2", "source": "start", "target": "n-feel" },
              { "id": "e3", "source": "start", "target": "n-liquid" },
              { "id": "e4", "source": "start", "target": "n-dt" },
              { "id": "e5", "source": "start", "target": "n-sub" },
              { "id": "e6", "source": "start", "target": "n-conn" },
              { "id": "e7", "source": "start", "target": "n-action-only" },
              { "id": "e8", "source": "start", "target": "n-empty-action" }
            ]
          }
        }
        """;
    }

    private static string BuildLeafSubFlowJson(bool pass = true)
    {
        string expr = pass ? "amount > 0" : "amount < 0";
        return $$"""
        {
          "workflowName": "child-leaf",
          "schemaVersion": "1.0",
          "flowGraph": {
            "nodes": [
              {
                "id": "leaf-feel",
                "type": "condition",
                "data": {
                  "expression": { "language": "feel", "body": "{{expr}}" },
                  "outputFields": [
                    { "path": "leafTag", "valueExpression": "\"leaf-ok\"", "dataType": "string" }
                  ]
                }
              }
            ],
            "edges": []
          }
        }
        """;
    }

    private static ServiceProvider BuildFullGraphServiceProvider()
    {
        ServiceCollection services = new();
        services.AddSingleton<IMJsonSerializeService, MJsonSerializeService>();
        services.AddSingleton<ITemplateEngine, ScribanTemplateEngine>();
        services.AddSingleton<IContextProjector<FactBagRuleContext>, FactBagContextProjector>();

        services.AddSingleton(Substitute.For<IMLog<JavaScriptRuleAdapter<FlowTestCtx>>>());
        services.AddSingleton(Substitute.For<IMLog<FeelRuleAdapter<FlowTestCtx>>>());
        services.AddSingleton(Substitute.For<IMLog<LiquidRuleAdapter<FlowTestCtx>>>());
        services.AddSingleton(Substitute.For<IMLog<DecisionTableRuleAdapter<FlowTestCtx>>>());
        services.AddSingleton(Substitute.For<IMLog<SubFlowRuleAdapter<FlowTestCtx>>>());
        services.AddSingleton(Substitute.For<IMLog<ConnectorRuleAdapter<FlowTestCtx>>>());

        services.AddSingleton(Substitute.For<IMLog<JavaScriptRuleAdapter<FactBagRuleContext>>>());
        services.AddSingleton(Substitute.For<IMLog<FeelRuleAdapter<FactBagRuleContext>>>());
        services.AddSingleton(Substitute.For<IMLog<LiquidRuleAdapter<FactBagRuleContext>>>());
        services.AddSingleton(Substitute.For<IMLog<DecisionTableRuleAdapter<FactBagRuleContext>>>());
        services.AddSingleton(Substitute.For<IMLog<SubFlowRuleAdapter<FactBagRuleContext>>>());
        services.AddSingleton(Substitute.For<IMLog<ConnectorRuleAdapter<FactBagRuleContext>>>());

        // Decision table store & executor
        IDecisionTableStore dtStore = Substitute.For<IDecisionTableStore>();
        DecisionTableModel dtDef = new()
        {
            Id = "dt-1",
            Name = "DT1",
            HitPolicy = HitPolicy.First
        };
        dtStore.GetByIdAsync("dt-1", Arg.Any<CancellationToken>()).Returns(dtDef);
        IDecisionTableExecutor dtExec = Substitute.For<IDecisionTableExecutor>();
        dtExec.ExecuteAsync(Arg.Any<DecisionTableModel>(), Arg.Any<IReadOnlyDictionary<string, object?>>(), Arg.Any<CancellationToken>())
            .Returns(new DecisionTableExecutionResult { Matched = false, HitPolicy = HitPolicy.First });
        services.AddSingleton(dtStore);
        services.AddSingleton(dtExec);

        // Connector registry & credential store
        IServiceTaskConnector connector = Substitute.For<IServiceTaskConnector>();
        connector.ExecuteAsync(Arg.Any<ConnectorContext>(), Arg.Any<CancellationToken>())
            .Returns(ConnectorResult.Ok(new Dictionary<string, object?> { ["connStatus"] = "ok" }));
        IConnectorRegistry connRegistry = Substitute.For<IConnectorRegistry>();
        connRegistry.Resolve("http").Returns(connector);
        IConnectorCredentialStore credStore = Substitute.For<IConnectorCredentialStore>();
        credStore.GetAsync("cred-1", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, string> { ["apiKey"] = "secret" });
        services.AddSingleton(connRegistry);
        services.AddSingleton(credStore);

        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task ExecuteWithResultAsync_FlowGraph_AllAdapterTypes_And_SubFlow_AllAdapterTypes()
    {
        using ServiceProvider sp = BuildFullGraphServiceProvider();
        IRuleSetStore store = Substitute.For<IRuleSetStore>();
        string parentGraph = BuildMultiNodeGraphJson("parent-wf");
        string subGraph = BuildMultiNodeGraphJson("sub-all");
        string leafGraph = BuildLeafSubFlowJson(pass: true);

        store.GetAsync("parent-wf", Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns(parentGraph);
        store.GetAsync("sub-all", Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns(subGraph);
        store.GetAsync("child-leaf", Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns(leafGraph);

        ISystemExecutionContextAccessor execCtx = new SystemExecutionContextAccessor();
        execCtx.Set(new SystemExecutionContext("tenant-1", null, null, "corr", null, null, false, [], "test"));
        IMLog<RulesEngineService> log = Substitute.For<IMLog<RulesEngineService>>();
        RuleGraphParser parser = new(new MJsonSerializeService());

        RulesEngineService service = new(
            store: store,
            serviceProvider: sp,
            executionContextAccessor: execCtx,
            graphParser: parser,
            log: log);

        // Execute typed FlowTestCtx graph (covers ResolveRuleEntry for JS, FEEL, Liquid, DT, SubFlow, Connector, Action-only, empty)
        OrchestratorResult res = await service.ExecuteWithResultAsync("parent-wf", new FlowTestCtx { Amount = 50, Name = "World" });
        res.IsSuccess.Should().BeTrue();
        res.Facts.Get<string>("greeting").Should().Be("Hi World");
        res.Facts.Get<string>("fromLeaf").Should().Be("leaf-ok");
        res.Facts.Get<string>("computedTag").Should().Be("done");

        // Execute FactBag sub-flow containing ALL node types (covers ResolveRuleEntryAsFactBag for JS, FEEL, Liquid, DT, SubFlow, Connector, unknown)
        FactBag inputFacts = new();
        inputFacts.Set("amount", 50);
        inputFacts.Set("name", "SubWorld");
        SubFlowExecutionResult subRes = await service.ExecuteSubFlowAsync("sub-all", inputFacts);
        subRes.IsSuccess.Should().BeTrue();
        subRes.OutputFacts.Get<string>("greeting").Should().Be("Hi SubWorld");
        subRes.OutputFacts.Get<string>("fromLeaf").Should().Be("leaf-ok");

        // Failing child sub-flow (covers lines 1274-1281)
        store.GetAsync("child-fail", Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns(BuildLeafSubFlowJson(pass: false));
        SubFlowExecutionResult failSub = await service.ExecuteSubFlowAsync("child-fail", inputFacts);
        failSub.IsSuccess.Should().BeFalse();
        failSub.Errors.Should().NotBeEmpty();
    }

    [Fact]
    public async Task ExecuteWithResultAsync_FlowGraph_MissingOptionalDependencies_SkipsGracefully_And_UsesNoOpMLog()
    {
        // Minimal ServiceProvider with NO loggers/DT/Connector registered — tests null guards AND NoOpMLog fallback
        using ServiceProvider emptySp = new ServiceCollection().BuildServiceProvider();
        IRuleSetStore store = Substitute.For<IRuleSetStore>();
        string graph = BuildMultiNodeGraphJson("wf-minimal");
        store.GetAsync("wf-minimal", Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns(graph);
        store.GetAsync("child-leaf", Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns(BuildLeafSubFlowJson());

        RuleGraphParser parser = new(new MJsonSerializeService());
        RulesEngineService service = new(store: store, serviceProvider: emptySp, graphParser: parser);

        // Liquid node without ITemplateEngine fails (logs via NoOpMLog.Warn!), JS/DT/SubFlow/Connector return null gracefully
        OrchestratorResult res = await service.ExecuteWithResultAsync("wf-minimal", new FlowTestCtx { Amount = 50, Name = "X" });
        res.IsSuccess.Should().BeFalse();

        // Also test ExecuteSubFlowAsync with emptySp (hits every `if (log is null) return null;` in ResolveRuleEntryAsFactBag)
        SubFlowExecutionResult subRes = await service.ExecuteSubFlowAsync("wf-minimal", new FactBag());
        subRes.IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task DryRunAsync_FlowGraph_And_LegacyWorkflow_CoverDynamicBridgesAndHelpers()
    {
        using ServiceProvider sp = BuildFullGraphServiceProvider();
        MRuleContextJsonRegistry ctxRegistry = new();
        ctxRegistry.AddRuleContext<FlowTestCtx>();

        IRuleSetStore store = Substitute.For<IRuleSetStore>();
        store.GetAsync("child-leaf", Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns(BuildLeafSubFlowJson(pass: true));

        RuleGraphParser parser = new(new MJsonSerializeService());
        RulesEngineService service = new(
            store: store,
            serviceProvider: sp,
            graphParser: parser,
            contextRegistry: ctxRegistry);

        JsonElement ctxEl = JsonDocument.Parse("""{"amount":50,"name":"Dry"}""").RootElement.Clone();

        // 1. Graph dry-run missing contextType -> throws
        string okGraph = BuildMultiNodeGraphJson("dry-ok");
        await FluentActions.Awaiting(() => service.DryRunAsync("dry-ok", okGraph, ctxEl, contextType: null))
            .Should().ThrowAsync<Exception>();

        // 2. Graph dry-run success -> covers ExecuteFlowGraphDynamicAsync -> ExecuteFlowGraphBridgeAsync -> ExecuteFlowGraphAsync
        FactBag dryFacts = await service.DryRunAsync("dry-ok", okGraph, ctxEl, contextType: nameof(FlowTestCtx));
        dryFacts.Get<string>("greeting").Should().Be("Hi Dry");

        // 3. Graph dry-run failure -> covers ExecuteFlowGraphAsync failure formatting
        string failGraph = BuildMultiNodeGraphJson("dry-fail", includeFailingCondition: true);
        await FluentActions.Awaiting(() => service.DryRunAsync("dry-fail", failGraph, ctxEl, contextType: nameof(FlowTestCtx)))
            .Should().ThrowAsync<Exception>();

        // 4. ExecuteWithResultAsync with legacy JSON workflow (lines 207-212) + single object JSON workflow (line 703)
        string legacyJson =
            """
            {
              "WorkflowName": "legacy-wf",
              "Rules": [
                {
                  "RuleName": "CheckAmount",
                  "Expression": "value.Amount > 10",
                  "Actions": {
                    "OnSuccess": {
                      "Name": "OutputExpression",
                      "Context": {
                        "Expression": "value.Amount * 2"
                      }
                    }
                  }
                }
              ]
            }
            """;
        store.GetAsync("legacy-wf", Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns(legacyJson);
        OrchestratorResult legacyResult = await service.ExecuteWithResultAsync("legacy-wf", new FlowTestCtx { Amount = 25 });
        legacyResult.IsSuccess.Should().BeTrue();
        legacyResult.Facts.Get<int>("CheckAmount").Should().Be(50);

        // 5. Exercise internal/private static helpers via reflection for NormalizeJsonOutput, ConvertJsonElement, ParseExecutionMode, NoOpMLog
        MethodInfo? normMethod = typeof(RulesEngineService).GetMethod("NormalizeJsonOutput", BindingFlags.NonPublic | BindingFlags.Static);
        normMethod.Should().NotBeNull();
        normMethod!.Invoke(null, [42]).Should().Be(42);
        normMethod.Invoke(null, [JsonDocument.Parse("123").RootElement]).Should().Be(123);
        normMethod.Invoke(null, [JsonDocument.Parse("9223372036854775800").RootElement]).Should().Be(9223372036854775800L);
        normMethod.Invoke(null, [JsonDocument.Parse("12.5").RootElement]).Should().Be(12.5d);
        normMethod.Invoke(null, [JsonDocument.Parse("\"abc\"").RootElement]).Should().Be("abc");
        normMethod.Invoke(null, [JsonDocument.Parse("true").RootElement]).Should().Be(true);
        normMethod.Invoke(null, [JsonDocument.Parse("false").RootElement]).Should().Be(false);
        normMethod.Invoke(null, [JsonDocument.Parse("[1,2]").RootElement]).Should().BeAssignableTo<List<object?>>();
        normMethod.Invoke(null, [JsonDocument.Parse("{\"a\":1}").RootElement]).Should().BeAssignableTo<Dictionary<string, object?>>();
        normMethod.Invoke(null, [JsonDocument.Parse("null").RootElement]).Should().BeOfType<JsonElement>();

        MethodInfo? convMethod = typeof(RulesEngineService).GetMethod("ConvertJsonElement", BindingFlags.NonPublic | BindingFlags.Static);
        convMethod!.Invoke(null, [default(JsonElement)]).Should().BeNull();
        convMethod.Invoke(null, [JsonDocument.Parse("1e300").RootElement]).Should().BeOfType<double>();

        MethodInfo? modeMethod = typeof(RulesEngineService).GetMethod("ParseExecutionMode", BindingFlags.NonPublic | BindingFlags.Static);
        modeMethod!.Invoke(null, [JsonDocument.Parse("""[{"ExecutionMode":"BestEffort"}]""").RootElement]).Should().Be(ExecutionMode.BestEffort);
        modeMethod.Invoke(null, [JsonDocument.Parse("123").RootElement]).Should().BeNull();

        // Exercise NoOpMLog<T> methods directly
        Type? noOpType = typeof(RulesEngineService).GetNestedType("NoOpMLog`1", BindingFlags.NonPublic)?.MakeGenericType(typeof(FlowTestCtx));
        noOpType.Should().NotBeNull();
        IMLog<FlowTestCtx> noOp = (IMLog<FlowTestCtx>)noOpType!.GetField("Instance", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        using (noOp.BeginProperty("k", "v")) { }
        using (noOp.BeginScope("s")) { }
        noOp.IsEnabled(LogLevel.Information).Should().BeFalse();
        noOp.Info("msg");
        noOp.Warn("msg");
        noOp.Error(null, "msg");
        noOp.Debug("msg");
        noOp.InfoTrace("msg");
        noOp.Log(LogLevel.Information, default, "state", null, (s, _) => s);
        noOp.InfoContext("msg");
        noOp.ErrorContext(new InvalidOperationException(), "msg");
        noOp.Audit("evt", "act", "actor", true);
    }
}
