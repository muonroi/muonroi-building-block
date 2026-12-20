using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Muonroi.AspNetCore.Telemetry;

namespace Muonroi.AspNetCore.RuleEngine.Tests;

public class RuleEngineInfrastructureExtensionsTests
{
    public class TestEntity : MEntity { }

    private sealed class SampleCrudRule : IRule<CrudContext<TestEntity>>
    {
        public string Code => "SAMPLE";
        public string Name => "Sample";
        public int Order => 1;
        public IReadOnlyList<string> DependsOn => [];
        public IEnumerable<Type> Dependencies => [];
        public HookPoint HookPoint => HookPoint.BeforeRule;
        public RuleType Type => RuleType.Validation;
        public Task<RuleResult> EvaluateAsync(CrudContext<TestEntity> context, FactBag facts, CancellationToken cancellationToken)
            => Task.FromResult(RuleResult.Passed());
        public Task ExecuteAsync(CrudContext<TestEntity> context, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class SampleCrudHook : IHookHandler<CrudContext<TestEntity>>
    {
        public Task HandleAsync(
            HookPoint point,
            IRule<CrudContext<TestEntity>> rule,
            RuleResult result,
            FactBag facts,
            CrudContext<TestEntity> context,
            TimeSpan? duration = null,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class SampleCrudListener : IRuleEventListener<CrudContext<TestEntity>>
    {
        public Task OnRuleMatchedAsync(
            IRule<CrudContext<TestEntity>> rule,
            CrudContext<TestEntity> context,
            FactBag facts,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task OnRuleFiredAsync(
            IRule<CrudContext<TestEntity>> rule,
            RuleResult result,
            FactBag facts,
            IReadOnlyDictionary<string, (object? OldValue, object? NewValue)> changes,
            CrudContext<TestEntity> context,
            TimeSpan duration,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    [Fact]
    public void AddRuleEngineInfrastructure_ShouldRegisterServices_AndConfigureMvcWithoutAssemblies()
    {
        // Arrange
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();

        // Act
        services.AddRuleEngineInfrastructure(configuration);
        using var provider = services.BuildServiceProvider();

        // Assert
        services.Any(d => d.ServiceType == typeof(IRuleChangeStore)).Should().BeTrue();
        services.Any(d => d.ServiceType == typeof(IRuleChangeProposalStore)).Should().BeTrue();

        var mvcOptions = provider.GetRequiredService<IOptions<MvcOptions>>().Value;
        mvcOptions.Conventions.Should().NotBeEmpty();

        var partManager = provider.GetRequiredService<ApplicationPartManager>();
        partManager.FeatureProviders.OfType<GenericControllerFeatureProvider>().Should().ContainSingle();
    }

    [Fact]
    public void AddRuleEngineInfrastructure_ShouldConfigureFeatureProvider_WhenAssembliesProvided()
    {
        // Arrange
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();

        // Act
        services.AddRuleEngineInfrastructure(configuration, typeof(RuleEngineInfrastructureExtensionsTests).Assembly);
        using var provider = services.BuildServiceProvider();

        // Assert
        var partManager = provider.GetRequiredService<ApplicationPartManager>();
        partManager.FeatureProviders.OfType<GenericControllerFeatureProvider>().Should().ContainSingle();
    }

    [Fact]
    public void AddCrudRules_ShouldRegisterOrchestrator_Rules_Hooks_AndListeners()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        services.AddCrudRules<TestEntity>(s =>
        {
            s.AddCrudRule<TestEntity, SampleCrudRule>();
            s.AddCrudHook<TestEntity, SampleCrudHook>();
            s.AddCrudRuleListener<TestEntity, SampleCrudListener>();
        });

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // Assert
        var orchestrator = scope.ServiceProvider.GetRequiredService<RuleOrchestrator<CrudContext<TestEntity>>>();
        orchestrator.Should().NotBeNull();
        scope.ServiceProvider.GetServices<IRule<CrudContext<TestEntity>>>().Should().ContainSingle(r => r is SampleCrudRule);
        scope.ServiceProvider.GetServices<IHookHandler<CrudContext<TestEntity>>>().Should().ContainSingle(h => h is SampleCrudHook);
        scope.ServiceProvider.GetServices<IRuleEventListener<CrudContext<TestEntity>>>().Should().ContainSingle(l => l is SampleCrudListener);
    }

    [Fact]
    public void AddCrudRules_WithoutConfigureAction_ShouldResolveOrchestrator()
    {
        // Arrange
        var services = new ServiceCollection();

        // Act
        services.AddCrudRules<TestEntity>();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // Assert
        var orchestrator = scope.ServiceProvider.GetRequiredService<RuleOrchestrator<CrudContext<TestEntity>>>();
        orchestrator.Should().NotBeNull();
    }

    [Fact]
    public void UiEngineTelemetryDescriptor_ShouldExposeExpectedNames()
    {
        // Arrange
        var descriptor = new UiEngineTelemetryDescriptor();

        // Assert
        descriptor.ActivitySourceNames.Should().Equal("Muonroi.UiEngine.Changes");
        descriptor.MeterNames.Should().Equal("Muonroi.UiEngine.Changes");
    }
}
