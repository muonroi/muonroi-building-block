using Muonroi.Core.Abstractions.Enums;
using Muonroi.Core.Abstractions.Models;
using Muonroi.RuleEngine.CEP.Contributors;

namespace Muonroi.RuleEngine.CEP.Tests;

public sealed class CepManifestContributorTests
{
    [Fact]
    public void MetadataProperties_ReturnExpectedValues()
    {
        CepManifestContributor contributor = new();

        Assert.Equal(120, contributor.Order);
        Assert.Equal("cep", contributor.ModuleId);
        Assert.Equal("Professional", contributor.RequiredTier);
    }

    [Fact]
    public async Task ContributeAsync_PopulatesManifestAndIsIdempotent()
    {
        CepManifestContributor contributor = new();
        MUiEngineManifest manifest = new();
        using ServiceProvider provider = new ServiceCollection().BuildServiceProvider();
        UiEngineManifestContext context = new()
        {
            Manifest = manifest,
            Services = provider,
            TenantTier = "Professional"
        };

        await contributor.ContributeAsync(context, CancellationToken.None);

        Assert.True(manifest.ComponentRegistry.Components.ContainsKey("cep-window-config"));
        MUiEngineComponentDescriptor descriptor = manifest.ComponentRegistry.Components["cep-window-config"];
        Assert.Equal("mu-cep-window-config", descriptor.CustomElementTag);
        Assert.True(descriptor.IsLazyLoaded);
        Assert.Equal("Professional", descriptor.RequiredTier);

        MUiEngineScreen screen = Assert.Single(manifest.Screens);
        Assert.Equal("CEP Config", screen.Title);
        Assert.Equal("/rule-engine/cep", screen.Route);
        Assert.Single(screen.Components);

        Assert.Equal(2, manifest.Actions.Count);
        Assert.Contains(manifest.Actions, a => a.PermissionName == "RuleEngine.Cep.Update");
        Assert.Contains(manifest.Actions, a => a.PermissionName == "RuleEngine.Cep.Simulate");

        MUiEngineDataSource dataSource = Assert.Single(manifest.DataSources);
        Assert.Equal("/api/v1/rule-engine/cep", dataSource.EndpointPath);
        Assert.Equal("GET", dataSource.HttpMethod);

        MUiEngineNavigationGroup navGroup = Assert.Single(manifest.NavigationGroups);
        Assert.Equal("rule-engine", navGroup.GroupName);
        MUiEngineNavigationNode navItem = Assert.Single(navGroup.Items);
        Assert.Equal("CEP", navItem.Title);
        Assert.Equal(PermissionType.Menu, navItem.Type);

        // Second invocation must be idempotent and exercise existing-entry branches
        await contributor.ContributeAsync(context, CancellationToken.None);

        Assert.Single(manifest.Screens);
        Assert.Equal(2, manifest.Actions.Count);
        Assert.Single(manifest.DataSources);
        Assert.Single(manifest.NavigationGroups);
        Assert.Single(manifest.NavigationGroups[0].Items);
    }
}
