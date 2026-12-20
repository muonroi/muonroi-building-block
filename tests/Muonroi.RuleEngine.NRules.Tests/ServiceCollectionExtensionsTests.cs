using FluentAssertions;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.Interfaces;
using Muonroi.RuleEngine.NRules.Contributors;
using Muonroi.RuleEngine.NRules.Controllers;

namespace Muonroi.RuleEngine.NRules.Tests;

public class ServiceCollectionExtensionsTests
{
    [Fact]
    public void AddNRulesEngine_WithConfigure_RegistersEngineAndContributor()
    {
        ServiceCollection services = new();

        IServiceCollection returned = services.AddNRulesEngine(
            opts => opts.Rules["DiscountRule"] = new RuleConfig { Version = "1.0" },
            typeof(NRulesEngineTests.DiscountRuleV1).Assembly);

        returned.Should().BeSameAs(services);

        using ServiceProvider provider = services.BuildServiceProvider();
        NRulesEngine engine = provider.GetRequiredService<NRulesEngine>();
        NRulesEngineTests.Order order = new() { Amount = 150 };
        engine.Fire(order);
        order.Discount.Should().Be(10);

        List<IUiEngineManifestContributor> contributors = [.. provider.GetServices<IUiEngineManifestContributor>()];
        contributors.Should().ContainSingle(c => c is NRulesManifestContributor);
    }

    [Fact]
    public void AddNRulesEngine_WithNullConfigure_RegistersEngineWithDefaultOptions()
    {
        ServiceCollection services = new();
        services.AddOptions();

        services.AddNRulesEngine(null);

        using ServiceProvider provider = services.BuildServiceProvider();
        NRulesEngine engine = provider.GetRequiredService<NRulesEngine>();
        engine.Should().NotBeNull();
    }

    [Fact]
    public void AddNRulesEngine_CalledTwice_DoesNotDuplicateManifestContributor()
    {
        ServiceCollection services = new();
        services.AddOptions();

        services.AddNRulesEngine(null);
        services.AddNRulesEngine(null);

        using ServiceProvider provider = services.BuildServiceProvider();
        List<IUiEngineManifestContributor> contributors = [.. provider.GetServices<IUiEngineManifestContributor>()];
        contributors.OfType<NRulesManifestContributor>().Should().ContainSingle();
    }

    [Fact]
    public void AddNRulesWeb_RegistersControllersAndApplicationPart()
    {
        ServiceCollection services = new();

        IServiceCollection returned = services.AddNRulesWeb();

        returned.Should().BeSameAs(services);

        using ServiceProvider provider = services.BuildServiceProvider();
        ApplicationPartManager partManager = provider.GetRequiredService<ApplicationPartManager>();
        partManager.ApplicationParts
            .OfType<AssemblyPart>()
            .Should()
            .Contain(p => p.Assembly == typeof(NRulesController).Assembly);
    }
}
