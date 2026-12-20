namespace Muonroi.RuleEngine.Proliferation.Tests.Worker;

public sealed class ProliferationWorkerExtendedTests
{
    private const string SchemaFlowGraph = """
        {
          "nodes": [
            {
              "id": "start",
              "type": "trigger",
              "data": {
                "triggerData": {
                  "inputSchema": {
                    "amount": "number",
                    "currency": "string"
                  }
                }
              }
            }
          ],
          "edges": []
        }
        """;

    private static JsonElement Parse(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static NeuronScenario MakeScenario(string id, string inputJson, string? graph = null, int depth = 0) => new()
    {
        Id = id,
        SeedRuleCode = "ORDER_WF",
        ScenarioName = $"Scenario {id}",
        ProliferationReason = "Test",
        GenerationDepth = depth,
        InputFacts = Parse(inputJson),
        GeneratedRuleFlowGraph = graph,
        Status = ScenarioStatus.Pending,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private static IServiceScopeFactory CreateScopeFactory(
        IProliferationStore store,
        IScenarioExecutor executor,
        IRuleProliferationBrain brain,
        IProliferationChangeNotifier? notifier = null,
        IFailureAnalyzer? failureAnalyzer = null,
        ICoverageTracker? coverageTracker = null,
        IBudgetAllocator? budgetAllocator = null,
        IScenarioDeduplicator? deduplicator = null)
    {
        ServiceCollection services = new();
        services.AddSingleton(store);
        services.AddSingleton(executor);
        services.AddSingleton(brain);
        if (notifier is not null) services.AddSingleton(notifier);
        if (failureAnalyzer is not null) services.AddSingleton(failureAnalyzer);
        if (coverageTracker is not null) services.AddSingleton(coverageTracker);
        if (budgetAllocator is not null) services.AddSingleton(budgetAllocator);
        if (deduplicator is not null) services.AddSingleton(deduplicator);

        ServiceProvider provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IServiceScopeFactory>();
    }

    [Fact]
    public async Task RunCycleAsync_SkipsInvalidSchemaInput_AndProcessesSuccessWithSmartBudgetCoverageDedupAndNotifierErrors()
    {
        InMemoryProliferationStore store = new();
        NeuronScenario invalidScenario = MakeScenario("sc-invalid", """{"hallucinatedField":123}""", SchemaFlowGraph);
        NeuronScenario validScenario = MakeScenario("sc-valid", """{"amount":100}""", SchemaFlowGraph);
        await store.SaveScenariosAsync([invalidScenario, validScenario]);

        Mock<IScenarioExecutor> executor = new();
        executor.Setup(e => e.ExecuteAsync(It.Is<NeuronScenario>(s => s.Id == "sc-valid"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScenarioResult
            {
                ScenarioId = "sc-valid",
                IsSuccess = true,
                MatchesExpectation = true,
                OutputFacts = Parse("""{"approved":true}""")
            });

        Mock<IRuleProliferationBrain> brain = new();
        ProliferationContext? capturedContext = null;
        brain.Setup(b => b.AnalyzeAsync("ORDER_WF", It.IsAny<string>(), It.IsAny<JsonElement?>(), It.IsAny<JsonElement?>(), It.IsAny<ProliferationContext>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, JsonElement?, JsonElement?, ProliferationContext, CancellationToken>((_, _, _, _, ctx, _) => capturedContext = ctx)
            .ReturnsAsync(new ProliferationPlan
            {
                SeedRuleCode = "ORDER_WF",
                AiModelUsed = "test-model",
                Scenarios = [MakeScenario("child-1", """{"amount":200,"currency":"USD"}""", SchemaFlowGraph)]
            });

        Mock<IProliferationChangeNotifier> notifier = new();
        notifier.Setup(n => n.NotifyScenarioCompletedAsync("sc-valid", true, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("notifier down"));
        notifier.Setup(n => n.NotifyProliferationTriggeredAsync("ORDER_WF", 1, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("trigger notify down"));

        Mock<IMLog<ProliferationWorker>> logger = new();
        ProliferationOptions options = new()
        {
            MaxTotalScenarios = 50,
            MaxGenerationDepth = 3,
            MaxScenariosPerRule = 5,
            EnableSmartBudget = true
        };

        IServiceScopeFactory scopeFactory = CreateScopeFactory(
            store,
            executor.Object,
            brain.Object,
            notifier.Object,
            coverageTracker: new DefaultCoverageTracker(),
            budgetAllocator: new CoverageWeightedBudgetAllocator(),
            deduplicator: new InputHashDeduplicator());

        ProliferationWorker worker = new(scopeFactory, options, logger.Object);
        await worker.RunCycleAsync(CancellationToken.None);

        // Invalid scenario skipped
        IReadOnlyList<NeuronScenario> all = await store.GetScenariosBySeedAsync("ORDER_WF");
        all.Single(s => s.Id == "sc-invalid").Status.Should().Be(ScenarioStatus.Skipped);
        all.Single(s => s.Id == "sc-valid").Status.Should().Be(ScenarioStatus.Passed);

        // Child scenario saved with parent lineage and coverage-focused context
        NeuronScenario child = all.Single(s => s.Id == "child-1");
        child.ParentScenarioId.Should().Be("sc-valid");
        child.GenerationDepth.Should().Be(1);
        capturedContext.Should().NotBeNull();
        capturedContext!.FocusAreas.Should().Contain("currency");
    }

    [Fact]
    public async Task RunCycleAsync_FailedScenario_InvokesFailureAnalyzerWithDedupAndHandlesEmptyOrException()
    {
        InMemoryProliferationStore store = new();
        NeuronScenario fail1 = MakeScenario("f1", """{"amount":-1}""");
        NeuronScenario fail2 = MakeScenario("f2", """{"amount":-2}""");
        NeuronScenario fail3 = MakeScenario("f3", """{"amount":-3}""");
        await store.SaveScenariosAsync([fail1, fail2, fail3]);

        Mock<IScenarioExecutor> executor = new();
        executor.Setup(e => e.ExecuteAsync(It.IsAny<NeuronScenario>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((NeuronScenario s, CancellationToken _) => new ScenarioResult
            {
                ScenarioId = s.Id,
                IsSuccess = false,
                MatchesExpectation = false,
                Errors = ["rejected"]
            });

        Mock<IFailureAnalyzer> analyzer = new();
        analyzer.Setup(a => a.AnalyzeFailureAsync(It.Is<NeuronScenario>(s => s.Id == "f1"), It.IsAny<ScenarioResult>(), It.IsAny<string>(), It.IsAny<ProliferationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeScenario("fb-1", """{"amount":-10}""")]);
        analyzer.Setup(a => a.AnalyzeFailureAsync(It.Is<NeuronScenario>(s => s.Id == "f2"), It.IsAny<ScenarioResult>(), It.IsAny<string>(), It.IsAny<ProliferationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        analyzer.Setup(a => a.AnalyzeFailureAsync(It.Is<NeuronScenario>(s => s.Id == "f3"), It.IsAny<ScenarioResult>(), It.IsAny<string>(), It.IsAny<ProliferationContext>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("analyzer error"));

        Mock<IRuleProliferationBrain> brain = new();
        Mock<IMLog<ProliferationWorker>> logger = new();

        IServiceScopeFactory scopeFactory = CreateScopeFactory(
            store,
            executor.Object,
            brain.Object,
            failureAnalyzer: analyzer.Object,
            deduplicator: new InputHashDeduplicator());

        ProliferationWorker worker = new(scopeFactory, new ProliferationOptions
        {
            MaxTotalScenarios = 50,
            MaxGenerationDepth = 3
        }, logger.Object);

        await worker.RunCycleAsync(CancellationToken.None);

        IReadOnlyList<NeuronScenario> all = await store.GetScenariosBySeedAsync("ORDER_WF");
        all.Should().Contain(s => s.Id == "fb-1");
        all.Single(s => s.Id == "f1").Status.Should().Be(ScenarioStatus.Failed);
        all.Single(s => s.Id == "f2").Status.Should().Be(ScenarioStatus.Failed);
        all.Single(s => s.Id == "f3").Status.Should().Be(ScenarioStatus.Failed);
    }

    [Fact]
    public async Task RunCycleAsync_ConsecutiveExecutorErrors_BreaksAfterThreeAndHandlesBrainError()
    {
        InMemoryProliferationStore store = new();
        await store.SaveScenariosAsync([
            MakeScenario("e1", """{"a":1}"""),
            MakeScenario("e2", """{"a":2}"""),
            MakeScenario("e3", """{"a":3}"""),
            MakeScenario("e4", """{"a":4}""")
        ]);

        Mock<IScenarioExecutor> executor = new();
        executor.Setup(e => e.ExecuteAsync(It.IsAny<NeuronScenario>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("engine crash"));

        Mock<IRuleProliferationBrain> brain = new();
        Mock<IMLog<ProliferationWorker>> logger = new();

        IServiceScopeFactory scopeFactory = CreateScopeFactory(store, executor.Object, brain.Object);
        ProliferationWorker worker = new(scopeFactory, new ProliferationOptions { MaxTotalScenarios = 50 }, logger.Object);

        await worker.RunCycleAsync(CancellationToken.None);

        IReadOnlyList<NeuronScenario> all = await store.GetScenariosBySeedAsync("ORDER_WF");
        all.Count(s => s.Status == ScenarioStatus.Error).Should().Be(3);
        all.Count(s => s.Status == ScenarioStatus.Pending).Should().Be(1);
    }

    [Fact]
    public async Task RunCycleAsync_BrainThrowsAndBudgetCoverageThrows_AreHandledGracefully()
    {
        InMemoryProliferationStore store = new();
        await store.SaveScenariosAsync([MakeScenario("s1", """{"amount":10}""", SchemaFlowGraph)]);

        Mock<IScenarioExecutor> executor = new();
        executor.Setup(e => e.ExecuteAsync(It.IsAny<NeuronScenario>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScenarioResult { ScenarioId = "s1", IsSuccess = true, MatchesExpectation = true });

        Mock<ICoverageTracker> brokenCoverage = new();
        brokenCoverage.Setup(c => c.GetCoverage(It.IsAny<string>(), It.IsAny<IReadOnlyList<NeuronScenario>>(), It.IsAny<RuleSetSchema>()))
            .Throws(new InvalidOperationException("coverage crash"));

        Mock<IRuleProliferationBrain> brain = new();
        brain.Setup(b => b.AnalyzeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<JsonElement?>(), It.IsAny<JsonElement?>(), It.IsAny<ProliferationContext>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("brain crash"));

        Mock<IMLog<ProliferationWorker>> logger = new();
        IServiceScopeFactory scopeFactory = CreateScopeFactory(
            store,
            executor.Object,
            brain.Object,
            coverageTracker: brokenCoverage.Object,
            budgetAllocator: new CoverageWeightedBudgetAllocator());

        ProliferationWorker worker = new(scopeFactory, new ProliferationOptions
        {
            MaxTotalScenarios = 50,
            MaxGenerationDepth = 3,
            EnableSmartBudget = true
        }, logger.Object);

        await worker.RunCycleAsync(CancellationToken.None);

        (await store.GetScenariosBySeedAsync("ORDER_WF")).Single().Status.Should().Be(ScenarioStatus.Passed);
    }

    [Fact]
    public async Task RunCycleAsync_MaxTotalReachedOrEmptyOrCancelled_ReturnsEarly()
    {
        InMemoryProliferationStore store = new();
        Mock<IScenarioExecutor> executor = new();
        Mock<IRuleProliferationBrain> brain = new();
        Mock<IMLog<ProliferationWorker>> logger = new();
        IServiceScopeFactory scopeFactory = CreateScopeFactory(store, executor.Object, brain.Object);

        // Empty store -> returns early
        ProliferationWorker worker = new(scopeFactory, new ProliferationOptions { MaxTotalScenarios = 10 }, logger.Object);
        await worker.RunCycleAsync(CancellationToken.None);

        // Cancelled token during loop
        await store.SaveScenariosAsync([MakeScenario("c1", """{"a":1}""")]);
        using CancellationTokenSource cts = new();
        cts.Cancel();
        await worker.RunCycleAsync(cts.Token);
        executor.Verify(e => e.ExecuteAsync(It.IsAny<NeuronScenario>(), It.IsAny<CancellationToken>()), Times.Never);

        // MaxTotalScenarios reached
        ProliferationWorker cappedWorker = new(scopeFactory, new ProliferationOptions { MaxTotalScenarios = 1 }, logger.Object);
        await cappedWorker.RunCycleAsync(CancellationToken.None);
        executor.Verify(e => e.ExecuteAsync(It.IsAny<NeuronScenario>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task StartAsync_CancelledImmediately_StopsCleanly()
    {
        InMemoryProliferationStore store = new();
        IServiceScopeFactory scopeFactory = CreateScopeFactory(
            store,
            new Mock<IScenarioExecutor>().Object,
            new Mock<IRuleProliferationBrain>().Object);
        Mock<IMLog<ProliferationWorker>> logger = new();
        ProliferationWorker worker = new(scopeFactory, new ProliferationOptions(), logger.Object);

        using CancellationTokenSource cts = new();
        cts.Cancel();
        await worker.StartAsync(cts.Token);
        await worker.StopAsync(CancellationToken.None);
    }
}
