using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Core.Abstractions.SeedWorks;
using Muonroi.RuleEngine.Runtime.Adapters;
using Muonroi.RuleEngine.Runtime.Rules;

namespace Muonroi.RuleEngine.Proliferation.Tests;

public sealed class ProliferationServiceCollectionExtensionsTests
{
    private sealed class PassThroughValidator : IRuleSetDefinitionValidator
    {
        public RuleSetValidationResult Validate(string workflowName, string json) => new() { WorkflowName = workflowName };
    }

    private static ServiceProvider BuildProvider(Dictionary<string, string?> configValues, bool registerLogFactory = false)
    {
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(configValues)
            .Build();

        ServiceCollection services = new();

        // Register external dependencies required to resolve ScenarioExecutor / ExternalScenarioExecutor / RoutingScenarioExecutor
        Mock<IRuleSetStore> ruleSetStore = new();
        SystemExecutionContextAccessor contextAccessor = new();
        MRuleContextJsonRegistry contextRegistry = new();
        contextRegistry.AddRuleContext<Dictionary<string, object?>>();
        RuleGraphParser graphParser = new(new MJsonSerializeService());
        RulesEngineService rulesEngineService = new(
            ruleSetStore.Object,
            validator: new PassThroughValidator(),
            executionContextAccessor: contextAccessor,
            graphParser: graphParser,
            contextRegistry: contextRegistry);

        services.AddSingleton(ruleSetStore.Object);
        services.AddSingleton<ISystemExecutionContextAccessor>(contextAccessor);
        services.AddSingleton(rulesEngineService);
        services.AddSingleton(new Mock<IServiceTaskConnector>().Object);
        services.AddSingleton(new Mock<IExternalProjectConfigProvider>().Object);

        if (registerLogFactory)
        {
            Mock<IMLogFactory> logFactory = new();
            logFactory.Setup(f => f.CreateLogger<InfraHealthMonitor>()).Returns(new Mock<IMLog<InfraHealthMonitor>>().Object);
            logFactory.Setup(f => f.CreateLogger<CompositeProliferationBrain>()).Returns(new Mock<IMLog<CompositeProliferationBrain>>().Object);
            logFactory.Setup(f => f.CreateLogger<OllamaEmbedder>()).Returns(new Mock<IMLog<OllamaEmbedder>>().Object);
            logFactory.Setup(f => f.CreateLogger<DefaultFailureAnalyzer>()).Returns(new Mock<IMLog<DefaultFailureAnalyzer>>().Object);
            logFactory.Setup(f => f.CreateLogger<VectorSemanticDeduplicator>()).Returns(new Mock<IMLog<VectorSemanticDeduplicator>>().Object);
            logFactory.Setup(f => f.CreateLogger<ExternalScenarioExecutor>()).Returns(new Mock<IMLog<ExternalScenarioExecutor>>().Object);
            logFactory.Setup(f => f.CreateLogger<RoutingScenarioExecutor>()).Returns(new Mock<IMLog<RoutingScenarioExecutor>>().Object);
            logFactory.Setup(f => f.CreateLogger<OpenAiProliferationBrain>()).Returns(new Mock<IMLog<OpenAiProliferationBrain>>().Object);
            logFactory.Setup(f => f.CreateLogger<ClaudeProliferationBrain>()).Returns(new Mock<IMLog<ClaudeProliferationBrain>>().Object);
            logFactory.Setup(f => f.CreateLogger<OllamaProliferationBrain>()).Returns(new Mock<IMLog<OllamaProliferationBrain>>().Object);
            services.AddSingleton(logFactory.Object);
        }

        services.AddMProliferationEngine(config);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void AddMProliferationEngine_DefaultConfig_ResolvesAllCoreServices()
    {
        using ServiceProvider sp = BuildProvider(new Dictionary<string, string?>
        {
            ["Proliferation:BrainProvider"] = "ollama",
            ["Proliferation:AiTimeoutSeconds"] = "45",
            ["Proliferation:EnableSemanticDedup"] = "false",
            ["Proliferation:EnableInfraAwareBudget"] = "false"
        });

        IHttpClientFactory httpFactory = sp.GetRequiredService<IHttpClientFactory>();
        httpFactory.CreateClient("OllamaProliferation").Timeout.Should().Be(TimeSpan.FromSeconds(75));
        httpFactory.CreateClient("OpenAiProliferation").Timeout.Should().Be(TimeSpan.FromSeconds(75));
        httpFactory.CreateClient("ClaudeProliferation").Timeout.Should().Be(TimeSpan.FromSeconds(75));

        sp.GetRequiredService<IPromptBuilder>().Should().BeOfType<DefaultPromptBuilder>();
        sp.GetRequiredService<ISyntheticScenarioGenerator>().Should().BeOfType<SyntheticScenarioGenerator>();
        sp.GetService<IInfraHealthMonitor>().Should().BeNull();
        sp.GetRequiredService<IRuleProliferationBrain>().Should().BeOfType<OllamaProliferationBrain>();
        sp.GetRequiredService<IVectorEmbedder>().Should().BeOfType<OllamaEmbedder>();
        sp.GetRequiredService<IFailureAnalyzer>().Should().BeOfType<DefaultFailureAnalyzer>();
        sp.GetRequiredService<IScenarioDeduplicator>().Should().BeOfType<InputHashDeduplicator>();
        sp.GetRequiredService<INaturalLanguageRuleConverter>().Should().BeOfType<NaturalLanguageRuleConverter>();
        sp.GetRequiredService<IChaosScenarioGenerator>().Should().BeOfType<DefaultChaosScenarioGenerator>();
        sp.GetRequiredService<IBudgetAllocator>().Should().BeOfType<CoverageWeightedBudgetAllocator>();
        sp.GetRequiredService<ICoverageTracker>().Should().BeOfType<DefaultCoverageTracker>();
        sp.GetRequiredService<IOAuth2TokenProvider>().Should().BeOfType<CachingOAuth2TokenProvider>();
        sp.GetRequiredService<IMtlsHttpClientFactory>().Should().BeOfType<MtlsHttpClientFactory>();
        sp.GetRequiredService<IApiKeyRotationService>().Should().BeOfType<ApiKeyRotationService>();
        sp.GetRequiredService<IProliferationStore>().Should().BeOfType<InMemoryProliferationStore>();
        sp.GetServices<IHostedService>().Should().Contain(s => s is ProliferationWorker);

        using IServiceScope scope = sp.CreateScope();
        scope.ServiceProvider.GetRequiredService<IRegressionRunner>().Should().BeOfType<DefaultRegressionRunner>();
        scope.ServiceProvider.GetRequiredService<IAuthStrategyResolver>().Should().BeOfType<AuthStrategyResolver>();
        scope.ServiceProvider.GetRequiredService<ExternalScenarioExecutor>().Should().NotBeNull();
        scope.ServiceProvider.GetRequiredService<IScenarioExecutor>().Should().BeOfType<RoutingScenarioExecutor>();
    }

    [Theory]
    [InlineData("parallel")]
    [InlineData("sequential")]
    public void AddMProliferationEngine_CompositeAndInfraAndSemanticDedup_ResolvesAllBranches(string compositeMode)
    {
        using ServiceProvider sp = BuildProvider(new Dictionary<string, string?>
        {
            ["Proliferation:CompositeBrains"] = "ollama,openai,claude",
            ["Proliferation:CompositeMode"] = compositeMode,
            ["Proliferation:EnableSemanticDedup"] = "true",
            ["Proliferation:EnableInfraAwareBudget"] = "true"
        }, registerLogFactory: true);

        sp.GetRequiredService<IInfraHealthMonitor>().Should().BeOfType<InfraHealthMonitor>();
        sp.GetRequiredService<IScenarioDeduplicator>().Should().BeOfType<VectorSemanticDeduplicator>();
        sp.GetRequiredService<IRuleProliferationBrain>().Should().BeOfType<CompositeProliferationBrain>();
        sp.GetRequiredService<IVectorEmbedder>().Should().BeOfType<OllamaEmbedder>();
        sp.GetRequiredService<IFailureAnalyzer>().Should().BeOfType<DefaultFailureAnalyzer>();

        using IServiceScope scope = sp.CreateScope();
        scope.ServiceProvider.GetRequiredService<ExternalScenarioExecutor>().Should().NotBeNull();
        scope.ServiceProvider.GetRequiredService<IScenarioExecutor>().Should().BeOfType<RoutingScenarioExecutor>();
    }

    [Theory]
    [InlineData("openai", typeof(OpenAiProliferationBrain))]
    [InlineData("claude", typeof(ClaudeProliferationBrain))]
    public void AddMProliferationEngine_SingleBrainProvidersAndSingleCompositeEntry_ResolveCorrectBrain(string provider, Type expectedType)
    {
        using ServiceProvider sp = BuildProvider(new Dictionary<string, string?>
        {
            ["Proliferation:BrainProvider"] = provider,
            ["Proliferation:CompositeBrains"] = "only-one"
        });

        sp.GetRequiredService<IRuleProliferationBrain>().Should().BeOfType(expectedType);
    }
}
