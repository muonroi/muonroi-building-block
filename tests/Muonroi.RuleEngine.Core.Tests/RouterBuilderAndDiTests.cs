using System.Reflection;

namespace Muonroi.RuleEngine.Core.Tests;

public sealed class RouterBuilderAndDiTests
{
    public interface INonGenericMarker;

    [RuleGroup("di-group")]
    [TenantRuleGroup("wf-orders", "tenant-a")]
    public sealed class KeyedTestRule : IRule<string>, INonGenericMarker
    {
        public string Code => "KEYED_RULE";
        public int Order => 0;
        public IReadOnlyList<string> DependsOn => [];
        public HookPoint HookPoint => HookPoint.BeforeRule;
        public RuleType Type => RuleType.Validation;
        public string Name => "KeyedTestRule";
        public IEnumerable<Type> Dependencies => [];

        public Task<RuleResult> EvaluateAsync(string context, FactBag facts, CancellationToken cancellationToken = default)
        {
            facts["keyed"] = true;
            return Task.FromResult(RuleResult.Passed());
        }

        public Task ExecuteAsync(string context, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    [RuleGroup("di-group")]
    public sealed class KeyedTestHook : IHookHandler<string>, INonGenericMarker
    {
        public Task HandleAsync(HookPoint point, IRule<string> rule, RuleResult result, FactBag facts, string context, TimeSpan? duration = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class FactProducingRule(bool produceFact) : IRule<string>
    {
        public string Code => "FACT_RULE";
        public int Order => 0;
        public IReadOnlyList<string> DependsOn => [];
        public HookPoint HookPoint => HookPoint.BeforeRule;
        public RuleType Type => RuleType.Business;
        public string Name => "FactProducingRule";
        public IEnumerable<Type> Dependencies => [];

        public Task<RuleResult> EvaluateAsync(string context, FactBag facts, CancellationToken cancellationToken = default)
        {
            if (produceFact)
            {
                facts["extra"] = "from-rules";
            }

            return Task.FromResult(RuleResult.Passed());
        }

        public Task ExecuteAsync(string context, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class TestHook : IHookHandler<string>
    {
        public int Calls { get; private set; }

        public Task HandleAsync(HookPoint point, IRule<string> rule, RuleResult result, FactBag facts, string context, TimeSpan? duration = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    private sealed class TestListener : IRuleEventListener<string>
    {
        public int Matched { get; private set; }
        public int Fired { get; private set; }

        public Task OnRuleMatchedAsync(IRule<string> rule, string context, FactBag facts, CancellationToken cancellationToken = default)
        {
            Matched++;
            return Task.CompletedTask;
        }

        public Task OnRuleFiredAsync(IRule<string> rule, RuleResult result, FactBag facts, IReadOnlyDictionary<string, (object? OldValue, object? NewValue)> changes, string context, TimeSpan duration, CancellationToken cancellationToken = default)
        {
            Fired++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Router_TraditionalMode_NullDelegateThrows()
    {
        RuleOrchestrator<string> orchestrator = new([new FactProducingRule(true)], []);
        MRuleExecutionRouter<string> router = new(orchestrator, null, null);

        await Assert.ThrowsAsync<MInternalException>(() =>
            router.ExecuteAsync("ctx", traditionalPath: null, modeOverride: RuleExecutionMode.Traditional));
    }

    [Fact]
    public async Task Router_UnknownMode_FallsBackToOrchestrator()
    {
        RuleOrchestrator<string> orchestrator = new([new FactProducingRule(true)], []);
        MRuleExecutionRouter<string> router = new(orchestrator, Options.Create(new MRuleEngineOptions()), null);

        FactBag facts = await router.ExecuteAsync("ctx", modeOverride: (RuleExecutionMode)999);

        Assert.Equal("from-rules", facts.Get<string>("extra"));
    }

    [Fact]
    public async Task Router_HybridMode_SelectsTraditionalAndRulesPathsAccordingToWeights()
    {
        RuleOrchestrator<string> orchestrator = new([new FactProducingRule(true)], []);
        IMLog<MRuleExecutionRouter<string>> logger = Substitute.For<IMLog<MRuleExecutionRouter<string>>>();

        // Weight 1.0 Traditional / 0.0 Rules -> always Traditional
        MRuleEngineOptions tradOnlyOpts = new()
        {
            ExecutionMode = RuleExecutionMode.Hybrid,
            TraditionalWeight = 1.0d,
            RulesWeight = 0.0d
        };
        MRuleExecutionRouter<string> tradRouter = new(orchestrator, Options.Create(tradOnlyOpts), logger);
        bool tradCalled = false;
        FactBag tradFacts = await tradRouter.ExecuteAsync("ctx", _ => { tradCalled = true; return Task.CompletedTask; });
        Assert.True(tradCalled);
        Assert.Empty(tradFacts.AsReadOnly());
        logger.Received(1).Info(Arg.Is<string>(s => s.Contains("Traditional")));

        // Without logger -> still runs traditional
        MRuleExecutionRouter<string> tradNoLogRouter = new(orchestrator, Options.Create(tradOnlyOpts), null);
        bool tradCalled2 = false;
        await tradNoLogRouter.ExecuteAsync("ctx", _ => { tradCalled2 = true; return Task.CompletedTask; });
        Assert.True(tradCalled2);

        // Hybrid with null traditionalPath -> always Rules
        FactBag nullTradFacts = await tradRouter.ExecuteAsync("ctx", traditionalPath: null);
        Assert.Equal("from-rules", nullTradFacts.Get<string>("extra"));

        // Weight 0.0 Traditional / 1.0 Rules -> always Rules (roll is >= 0, wait: NextDouble() can return 0.0, so use negative TraditionalWeight with positive RulesWeight so NormalizedTraditionalWeight < 0)
        MRuleEngineOptions rulesOnlyOpts = new()
        {
            ExecutionMode = RuleExecutionMode.Hybrid,
            TraditionalWeight = -1.0d,
            RulesWeight = 2.0d
        };
        MRuleExecutionRouter<string> rulesRouter = new(orchestrator, Options.Create(rulesOnlyOpts), logger);
        FactBag rulesFacts = await rulesRouter.ExecuteAsync("ctx", _ => Task.CompletedTask);
        Assert.Equal("from-rules", rulesFacts.Get<string>("extra"));
        logger.Received().Info(Arg.Is<string>(s => s.Contains("Rules")));

        // Without logger on Rules path
        MRuleExecutionRouter<string> rulesNoLogRouter = new(orchestrator, Options.Create(rulesOnlyOpts), null);
        FactBag rulesNoLogFacts = await rulesNoLogRouter.ExecuteAsync("ctx", _ => Task.CompletedTask);
        Assert.Equal("from-rules", rulesNoLogFacts.Get<string>("extra"));

        // Weights total <= 0 triggers NormalizedTraditionalWeight fallback (0.5d)
        MRuleEngineOptions zeroOpts = new()
        {
            ExecutionMode = RuleExecutionMode.Hybrid,
            TraditionalWeight = 0d,
            RulesWeight = 0d
        };
        MRuleExecutionRouter<string> zeroRouter = new(orchestrator, Options.Create(zeroOpts), logger);
        FactBag zeroResult = await zeroRouter.ExecuteAsync("ctx", _ => Task.CompletedTask);
        Assert.NotNull(zeroResult);
    }

    [Fact]
    public async Task Router_ShadowMode_CoversTraditionalWithDiffNoDiffLogOffAndNullTraditional()
    {
        IMLog<MRuleExecutionRouter<string>> logger = Substitute.For<IMLog<MRuleExecutionRouter<string>>>();

        // 1. Traditional present, LogDifferences = true, shadow produces extra fact -> Warn
        RuleOrchestrator<string> diffOrchestrator = new([new FactProducingRule(true)], []);
        MRuleEngineOptions optsLogOn = new() { ExecutionMode = RuleExecutionMode.Shadow, LogDifferences = true };
        MRuleExecutionRouter<string> diffRouter = new(diffOrchestrator, Options.Create(optsLogOn), logger);

        bool tradRan = false;
        FactBag res1 = await diffRouter.ExecuteAsync("ctx", _ => { tradRan = true; return Task.CompletedTask; });
        Assert.True(tradRan);
        Assert.Empty(res1.AsReadOnly());
        logger.Received(1).Warn(Arg.Any<string>(), Arg.Any<object?[]>());

        // Same with null logger
        MRuleExecutionRouter<string> diffNoLogRouter = new(diffOrchestrator, Options.Create(optsLogOn), null);
        await diffNoLogRouter.ExecuteAsync("ctx", _ => Task.CompletedTask);

        // 2. Traditional present, LogDifferences = true, shadow produces NO facts -> Info (no differences)
        RuleOrchestrator<string> sameOrchestrator = new([new FactProducingRule(false)], []);
        MRuleExecutionRouter<string> sameRouter = new(sameOrchestrator, Options.Create(optsLogOn), logger);
        await sameRouter.ExecuteAsync("ctx", _ => Task.CompletedTask);
        logger.Received(1).Info(Arg.Is<string>(s => s.Contains("no key-level fact differences")));

        // Same with null logger
        MRuleExecutionRouter<string> sameNoLogRouter = new(sameOrchestrator, Options.Create(optsLogOn), null);
        await sameNoLogRouter.ExecuteAsync("ctx", _ => Task.CompletedTask);

        // 3. Traditional present, LogDifferences = false -> skips LogShadowDifference
        MRuleEngineOptions optsLogOff = new() { ExecutionMode = RuleExecutionMode.Shadow, LogDifferences = false };
        IMLog<MRuleExecutionRouter<string>> silentLogger = Substitute.For<IMLog<MRuleExecutionRouter<string>>>();
        MRuleExecutionRouter<string> quietRouter = new(diffOrchestrator, Options.Create(optsLogOff), silentLogger);
        await quietRouter.ExecuteAsync("ctx", _ => Task.CompletedTask);
        silentLogger.DidNotReceive().Info(Arg.Any<string>(), Arg.Any<object?[]>());
        silentLogger.DidNotReceive().Warn(Arg.Any<string>(), Arg.Any<object?[]>());

        // 4. Traditional null -> executes orchestrator directly and returns facts
        FactBag directFacts = await diffRouter.ExecuteAsync("ctx", traditionalPath: null);
        Assert.Equal("from-rules", directFacts.Get<string>("extra"));
    }

    [Fact]
    public void MRuleEngineOptions_DefaultsAndProperties_Work()
    {
        MRuleEngineOptions opts = new();
        Assert.Equal(RuleExecutionMode.Rules, opts.ExecutionMode);
        Assert.Equal(0.5d, opts.TraditionalWeight);
        Assert.Equal(0.5d, opts.RulesWeight);
        Assert.True(opts.LogDifferences);

        opts.ExecutionMode = RuleExecutionMode.Shadow;
        opts.TraditionalWeight = 0.8d;
        opts.RulesWeight = 0.2d;
        opts.LogDifferences = false;

        Assert.Equal(RuleExecutionMode.Shadow, opts.ExecutionMode);
        Assert.Equal(0.8d, opts.TraditionalWeight);
        Assert.Equal(0.2d, opts.RulesWeight);
        Assert.False(opts.LogDifferences);
    }

    [Fact]
    public async Task BuilderAndServiceCollectionExtensions_RegisterRulesHooksListenersLegacyAndKeyedAssemblies()
    {
        // 1. AddRuleEngine without configure
        ServiceCollection bareServices = new();
        bareServices.AddRuleEngine();
        using (ServiceProvider bareProvider = bareServices.BuildServiceProvider())
        {
            Assert.NotNull(bareProvider.GetService<IRuleFactory<string>>());
            Assert.NotNull(bareProvider.GetService<RuleOrchestrator<string>>());
        }

        // 2. AddMRuleEngine + AddRule + AddHook + AddListener
        ServiceCollection services = new();
        MRuleEngineBuilder<string> builder = services.AddMRuleEngine<string>(o => o.ExecutionMode = RuleExecutionMode.Rules);
        Assert.Same(services, builder.Services);

        builder
            .AddRule<KeyedTestRule>()
            .AddHook<TestHook>()
            .AddListener<TestListener>();

        using (ServiceProvider provider = services.BuildServiceProvider())
        {
            using IServiceScope scope = provider.CreateScope();
            RuleOrchestrator<string> orchestrator = scope.ServiceProvider.GetRequiredService<RuleOrchestrator<string>>();
            FactBag facts = await orchestrator.ExecuteAsync("ctx");
            Assert.True(facts.Get<bool>("keyed"));
        }

        // 3. Legacy AddRuleOrchestrator<TContext>
        ServiceCollection legacyServices = new();
#pragma warning disable CS0618
        MRuleEngineBuilder<string> legacyBuilder = legacyServices.AddRuleOrchestrator<string>(o => o.LogDifferences = false);
#pragma warning restore CS0618
        Assert.NotNull(legacyBuilder);
        using (ServiceProvider legacyProvider = legacyServices.BuildServiceProvider())
        {
            Assert.NotNull(legacyProvider.GetService<IMRuleExecutionRouter<string>>());
        }

        // 4. AddRulesFromAssemblies with RuleGroupAttribute and TenantRuleGroupAttribute
        ServiceCollection scanServices = new();
        scanServices.AddRulesFromAssemblies(Assembly.GetExecutingAssembly());
        using (ServiceProvider scanProvider = scanServices.BuildServiceProvider())
        {
            using IServiceScope scope = scanProvider.CreateScope();
            IEnumerable<IRule<string>> keyedRules = scope.ServiceProvider.GetKeyedServices<IRule<string>>("di-group");
            Assert.Contains(keyedRules, r => r is KeyedTestRule);

            IEnumerable<IRule<string>> tenantKeyedRules = scope.ServiceProvider.GetKeyedServices<IRule<string>>("wf-orders:tenant-a");
            Assert.Contains(tenantKeyedRules, r => r is KeyedTestRule);

            IEnumerable<IHookHandler<string>> keyedHooks = scope.ServiceProvider.GetKeyedServices<IHookHandler<string>>("di-group");
            Assert.Contains(keyedHooks, h => h is KeyedTestHook);
        }
    }

    [Fact]
    public void EventBridgeServiceCollectionExtensions_RegistersSinkAndWebhook()
    {
        // Overload 1: AddRuleEventBridge()
        ServiceCollection s1 = new();
        s1.AddRuleEventBridge();
        using (ServiceProvider p1 = s1.BuildServiceProvider())
        {
            IEventSink sink = p1.GetRequiredService<IEventSink>();
            Assert.IsType<InMemoryEventSink>(sink);
        }

        // Overload 2: AddRuleEventBridge(configure)
        ServiceCollection s2 = new();
        s2.AddRuleEventBridge(o =>
        {
            o.Url = "https://example.com/hook";
            o.MaxRetries = 5;
        });
        using (ServiceProvider p2 = s2.BuildServiceProvider())
        {
            Assert.IsType<InMemoryEventSink>(p2.GetRequiredService<IEventSink>());
            WebhookOptions opts = p2.GetRequiredService<IOptions<WebhookOptions>>().Value;
            Assert.Equal("https://example.com/hook", opts.Url);
            Assert.Equal(5, opts.MaxRetries);
        }

        // Overload 3: AddRuleWebhook(configure)
        ServiceCollection s3 = new();
        s3.AddRuleWebhook(o =>
        {
            o.Url = "https://example.com/webhook";
            o.MaxRetries = 2;
        });
        using (ServiceProvider p3 = s3.BuildServiceProvider())
        {
            IRuleWebhookNotifier notifier = p3.GetRequiredService<IRuleWebhookNotifier>();
            Assert.IsType<HttpRuleWebhookNotifier>(notifier);
            WebhookOptions opts = p3.GetRequiredService<IOptions<WebhookOptions>>().Value;
            Assert.Equal("https://example.com/webhook", opts.Url);
            Assert.Equal(2, opts.MaxRetries);
        }
    }
}
