using Microsoft.EntityFrameworkCore.Storage;

namespace Muonroi.RuleEngine.Runtime.Tests;

public class ContextRegistryEventAndEngineCoverageTests
{
    public sealed class SampleCtx
    {
        public string? Name { get; set; }
        public string? TenantId { get; set; }
    }

    private sealed class NonStringTenantCtx
    {
        public int TenantId { get; set; } = 123;
    }

    private sealed class TransactionalCtx : ITransactionalRuleContext
    {
        public bool HasActiveTransaction { get; set; }
        public IDbContextTransaction? NextTransaction { get; set; }
        public bool Committed { get; private set; }
        public bool RolledBack { get; private set; }

        public Task<IDbContextTransaction?> BeginTransactionAsync() => Task.FromResult(NextTransaction);

        public Task CommitTransactionAsync(IDbContextTransaction transaction)
        {
            Committed = true;
            return Task.CompletedTask;
        }

        public void RollbackTransaction()
        {
            RolledBack = true;
        }
    }

    private sealed class BlankCodeRule<T> : IRule<T>
    {
        public string Code => "   ";
        public Task ExecuteAsync(T context, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class SimpleRule<T>(string code, Action? onExec = null) : IRule<T>
    {
        public string Code => code;
        public Task ExecuteAsync(T context, CancellationToken cancellationToken = default)
        {
            onExec?.Invoke();
            return Task.CompletedTask;
        }
    }

    private sealed class TypedEventPayloadCamel
    {
        public string workflowName { get; set; } = string.Empty;
        public Dictionary<string, object?>? inputFacts { get; set; }
    }

    private sealed class TypedEventPayloadPascal
    {
        public string WorkflowName { get; set; } = string.Empty;
        public Dictionary<string, object?>? InputFacts { get; set; }
    }

    // --- MRuleContextJsonRegistry ---

    [Fact]
    public void MRuleContextJsonRegistry_FullLifecycle_WithoutCapabilities()
    {
        MRuleContextJsonRegistry registry = new();
        registry.AddRuleContext<SampleCtx>();
        registry.AddRuleContext<SampleCtx>("custom-alias");

        registry.IsRegistered(typeof(SampleCtx).FullName!).Should().BeTrue();
        registry.IsRegistered(nameof(SampleCtx)).Should().BeTrue();
        registry.IsRegistered("custom-alias").Should().BeTrue();
        registry.IsRegistered("missing").Should().BeFalse();
        registry.IsRegistered("   ").Should().BeFalse();

        // SetTenantWhitelist is no-op when MultiTenant is not active
        registry.SetTenantWhitelist("t1", ["SampleCtx"]);

        object obj = registry.DeserializeContext("SampleCtx", """{"name":"Alice"}""", "t1");
        obj.Should().BeOfType<SampleCtx>().Which.Name.Should().Be("Alice");

        // Whitespace type name
        Action blankType = () => registry.DeserializeContext(" ", "{}");
        blankType.Should().Throw<Exception>();

        // Unregistered type name
        Action unregistered = () => registry.DeserializeContext("UnknownType", "{}");
        unregistered.Should().Throw<Exception>();

        // Invalid JSON -> JsonException catch
        Action badJson = () => registry.DeserializeContext("SampleCtx", "{not-json");
        badJson.Should().Throw<Exception>();

        // Null JSON -> deserializer null guard
        Action nullJson = () => registry.DeserializeContext("SampleCtx", "null");
        nullJson.Should().Throw<Exception>();
    }

    [Fact]
    public void MRuleContextJsonRegistry_WithMultiTenantAndLoggingCapabilities()
    {
        IMEcosystemRegistry eco = Substitute.For<IMEcosystemRegistry>();
        eco.Has(MCapability.MultiTenant).Returns(true);
        eco.Has(MCapability.Logging).Returns(true);

        MRuleContextJsonRegistry registry = new(eco);
        registry.AddRuleContext<SampleCtx>();
        registry.SetTenantWhitelist("tenant-1", ["SampleCtx"]);

        // Allowed for tenant-1 (with audit logging)
        object ok = registry.DeserializeContext("SampleCtx", """{"name":"Bob"}""", "tenant-1");
        ok.Should().BeOfType<SampleCtx>().Which.Name.Should().Be("Bob");

        // Allowed when tenant has no configured whitelist or tenantId is null
        registry.DeserializeContext("SampleCtx", """{"name":"Bob"}""", "tenant-2").Should().BeOfType<SampleCtx>();
        registry.DeserializeContext("SampleCtx", """{"name":"Bob"}""", null).Should().BeOfType<SampleCtx>();

        // Denied by tenant whitelist (with audit logging)
        registry.AddRuleContext<SampleCtx>("BlockedAlias");
        Action denied = () => registry.DeserializeContext("BlockedAlias", """{"name":"Bob"}""", "tenant-1");
        denied.Should().Throw<Exception>().WithMessage("*not allowed for tenant*");

        // Denied unregistered (with audit logging)
        Action missing = () => registry.DeserializeContext("NoSuchType", "{}", "tenant-1");
        missing.Should().Throw<Exception>().WithMessage("*not registered*");
    }

    // --- EventDrivenRuleEvaluator ---

    [Fact]
    public async Task EventDrivenRuleEvaluator_CoversTypedObjects_JsonVariants_Failure_And_Exception()
    {
        IRuleSetStore store = Substitute.For<IRuleSetStore>();
        store.GetAsync(Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<CancellationToken>()).Returns((string?)null);

        ISystemExecutionContextAccessor execCtx = new SystemExecutionContextAccessor();
        execCtx.Set(new SystemExecutionContext("t1", null, null, "corr", null, null, false, [], "test"));
        RulesEngineService engine = new(store: store, executionContextAccessor: execCtx);

        InMemoryEventSink sink = new();
        RuleExecutionEventPublisher publisher = new(sink);
        IMLog<EventDrivenRuleEvaluator> log = Substitute.For<IMLog<EventDrivenRuleEvaluator>>();
        EventDrivenRuleEvaluator sut = new(engine, publisher, log);

        // 1. Typed object camelCase
        EventEvaluationResult r1 = await sut.HandleEventAsync(new CloudEvent
        {
            Type = "evt",
            Source = "/src",
            Data = new TypedEventPayloadCamel
            {
                workflowName = "wf-camel",
                inputFacts = new Dictionary<string, object?> { ["k"] = "v" }
            }
        });
        r1.Status.Should().Be(EventEvaluationStatus.Success);

        // 2. Typed object PascalCase
        EventEvaluationResult r2 = await sut.HandleEventAsync(new CloudEvent
        {
            Type = "evt",
            Source = "/src",
            Data = new TypedEventPayloadPascal
            {
                WorkflowName = "wf-pascal",
                InputFacts = new Dictionary<string, object?> { ["k"] = 2 }
            }
        });
        r2.Status.Should().Be(EventEvaluationStatus.Success);

        // 3. Typed object with blank workflowName -> Skipped
        EventEvaluationResult r3 = await sut.HandleEventAsync(new CloudEvent
        {
            Type = "evt",
            Source = "/src",
            Data = new TypedEventPayloadPascal { WorkflowName = "   " }
        });
        r3.Status.Should().Be(EventEvaluationStatus.Skipped);

        // 4. JsonElement non-object (array) -> Skipped
        EventEvaluationResult r4 = await sut.HandleEventAsync(new CloudEvent
        {
            Type = "evt",
            Source = "/src",
            Data = JsonDocument.Parse("[1, 2]").RootElement.Clone()
        });
        r4.Status.Should().Be(EventEvaluationStatus.Skipped);

        // 5. JsonElement with whitespace WorkflowName -> Skipped
        EventEvaluationResult r5 = await sut.HandleEventAsync(new CloudEvent
        {
            Type = "evt",
            Source = "/src",
            Data = JsonDocument.Parse("""{"WorkflowName":"   "}""").RootElement.Clone()
        });
        r5.Status.Should().Be(EventEvaluationStatus.Skipped);

        // 6. JsonElement PascalCase with all JSON value kinds in InputFacts
        JsonElement richJson = JsonDocument.Parse(
            """
            {
              "WorkflowName": "wf-rich",
              "InputFacts": {
                "s": "text",
                "i": 42,
                "d": 3.14,
                "t": true,
                "f": false,
                "n": null,
                "arr": [1, 2]
              }
            }
            """).RootElement.Clone();
        EventEvaluationResult r6 = await sut.HandleEventAsync(new CloudEvent
        {
            Type = "evt",
            Source = "/src",
            Data = richJson
        });
        r6.Status.Should().Be(EventEvaluationStatus.Success);

        // 7. Store throws exception -> caught, logged, published as failure
        store.GetAsync("wf-boom", Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns<Task<string?>>(_ => throw new InvalidOperationException("store boom"));
        EventEvaluationResult r7 = await sut.HandleEventAsync(new CloudEvent
        {
            Type = "evt",
            Source = "/src",
            Data = new TypedEventPayloadCamel { workflowName = "wf-boom" }
        });
        r7.Status.Should().Be(EventEvaluationStatus.Failed);
        r7.ErrorMessage.Should().Contain("store boom");

        // 8. OrchestratorResult failure (graph workflow with failing FEEL rule)
        ServiceCollection services = new();
        services.AddSingleton(Substitute.For<IMLog<FeelRuleAdapter<Dictionary<string, object?>>>>());
        using ServiceProvider sp = services.BuildServiceProvider();

        IRuleSetStore failStore = Substitute.For<IRuleSetStore>();
        string failingGraphJson =
            """
            {
              "workflowName": "wf-fail",
              "schemaVersion": "1.0",
              "nodes": [
                {
                  "id": "n1",
                  "type": "condition",
                  "data": {
                    "expression": {
                      "language": "feel",
                      "body": "1 = 2"
                    }
                  }
                }
              ],
              "edges": []
            }
            """;
        failStore.GetAsync("wf-fail", Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(failingGraphJson);
        RulesEngineService graphEngine = new(
            store: failStore,
            serviceProvider: sp,
            executionContextAccessor: execCtx,
            graphParser: new RuleGraphParser(new MJsonSerializeService()));
        EventDrivenRuleEvaluator failSut = new(graphEngine, publisher, log);
        EventEvaluationResult r8 = await failSut.HandleEventAsync(new CloudEvent
        {
            Type = "evt",
            Source = "/src",
            Data = new TypedEventPayloadCamel { workflowName = "wf-fail" }
        });
        r8.Status.Should().Be(EventEvaluationStatus.Failed);
    }

    // --- RuleEngine<T> uncovered branches ---

    [Fact]
    public async Task RuleEngine_CoversTransactions_Dependencies_Caching_Toggles_Activation_Logger()
    {
        // Transactional commit + null tx + rollback + active tx
        IDbContextTransaction tx = Substitute.For<IDbContextTransaction>();
        RuleEngine<TransactionalCtx> txEngine = new();
        txEngine.AddRule(new SimpleRule<TransactionalCtx>("r1"));

        TransactionalCtx ctxCommit = new() { HasActiveTransaction = false, NextTransaction = tx };
        await txEngine.ExecuteAsync(ctxCommit);
        ctxCommit.Committed.Should().BeTrue();
        ctxCommit.RolledBack.Should().BeFalse();

        TransactionalCtx ctxNullTx = new() { HasActiveTransaction = false, NextTransaction = null };
        await txEngine.ExecuteAsync(ctxNullTx);
        ctxNullTx.Committed.Should().BeFalse();

        TransactionalCtx ctxAlreadyActive = new() { HasActiveTransaction = true, NextTransaction = tx };
        await txEngine.ExecuteAsync(ctxAlreadyActive);
        ctxAlreadyActive.Committed.Should().BeFalse();

        RuleEngine<TransactionalCtx> failingTxEngine = new();
        failingTxEngine.AddRule(new SimpleRule<TransactionalCtx>("boom", () => throw new InvalidOperationException("tx fail")));
        TransactionalCtx ctxRollback = new() { HasActiveTransaction = false, NextTransaction = tx };
        Func<Task> actRollback = () => failingTxEngine.ExecuteAsync(ctxRollback);
        await actRollback.Should().ThrowAsync<InvalidOperationException>();
        ctxRollback.RolledBack.Should().BeTrue();

        // Blank code fallback in GenerateRuleCode
        RuleEngine<SampleCtx> blankEngine = new();
        blankEngine.AddRule(new BlankCodeRule<SampleCtx>());
        blankEngine.GetCatalog().Should().ContainSingle(d => d.Code.StartsWith("BlankCodeRule"));

        // Circular dependency awaited
        RuleEngine<SampleCtx> circular = new();
        circular.AddRule(new SimpleRule<SampleCtx>("A"), new RuleDescriptor("A", "A", "", RuleType.Validation, DependsOn: ["B"]));
        circular.AddRule(new SimpleRule<SampleCtx>("B"), new RuleDescriptor("B", "B", "", RuleType.Validation, DependsOn: ["A"]));
        await FluentActions.Awaiting(() => circular.ExecuteAsync(new SampleCtx())).Should().ThrowAsync<Exception>();

        // Missing dependency
        RuleEngine<SampleCtx> missingDep = new();
        missingDep.AddRule(new SimpleRule<SampleCtx>("A"), new RuleDescriptor("A", "A", "", RuleType.Validation, DependsOn: ["MISSING"]));
        missingDep.AddRule(new SimpleRule<SampleCtx>("B"), new RuleDescriptor("B", "B", "", RuleType.Validation));
        await FluentActions.Awaiting(() => missingDep.ExecuteAsync(new SampleCtx())).Should().ThrowAsync<Exception>();

        // Tenant toggles + activation strategy + logger + plan cache hit + unused rule warning
        SystemExecutionContextAccessor accessor = new();
        accessor.Set(new SystemExecutionContext("tenant-x", null, null, "corr", null, null, false, [], "test"));

        RuleOptions opts = new();
        opts.TenantRuleToggles["tenant-x"] = new Dictionary<string, bool> { ["R2"] = false, ["R1"] = true };
        IOptionsMonitor<RuleOptions> monitor = Substitute.For<IOptionsMonitor<RuleOptions>>();
        monitor.CurrentValue.Returns(opts);

        IMLog<RuleEngine<SampleCtx>> logger = Substitute.For<IMLog<RuleEngine<SampleCtx>>>();
        IRuleActivationStrategy<SampleCtx> activation = Substitute.For<IRuleActivationStrategy<SampleCtx>>();
        activation.IsActive(Arg.Any<IRule<SampleCtx>>(), Arg.Any<SampleCtx>()).Returns(call => call.Arg<IRule<SampleCtx>>().Code != "R4");

        RuleEngine<SampleCtx> fullEngine = new(monitor, logger, activation, executionContextAccessor: accessor);
        int runCount = 0;
        fullEngine.AddRule(new SimpleRule<SampleCtx>("R1", () => runCount++));
        fullEngine.AddRule(new SimpleRule<SampleCtx>("R2", () => runCount++));
        fullEngine.AddRule(new SimpleRule<SampleCtx>("R3", () => runCount++));
        fullEngine.AddRule(new SimpleRule<SampleCtx>("R4", () => runCount++));

        // Run twice to hit cached execution plan (2 active rules: R1 and R3)
        await fullEngine.ExecuteAsync(new SampleCtx { TenantId = "tenant-x" });
        await fullEngine.ExecuteAsync(new SampleCtx { TenantId = "   " });
        await fullEngine.ExecuteAsync(null!);
        runCount.Should().Be(6);

        // Non-string TenantId property
        RuleEngine<NonStringTenantCtx> nonStrEngine = new(executionContextAccessor: accessor);
        nonStrEngine.AddRule(new SimpleRule<NonStringTenantCtx>("R1"));
        await nonStrEngine.ExecuteAsync(new NonStringTenantCtx());
    }
}
