using FluentAssertions;
using Muonroi.Core.Abstractions.Enums;
using Muonroi.Core.Abstractions.Models;
using Muonroi.RuleEngine.NRules.Contributors;
using NSubstitute;

namespace Muonroi.RuleEngine.NRules.Tests;

public class NRulesManifestContributorTests
{
    [Fact]
    public void MetadataProperties_ReturnExpectedValues()
    {
        NRulesManifestContributor contributor = new();

        contributor.Order.Should().Be(110);
        contributor.ModuleId.Should().Be("nrules");
        contributor.RequiredTier.Should().Be("Professional");
    }

    [Fact]
    public async Task ContributeAsync_PopulatesEmptyManifestWithExpectedEntries()
    {
        NRulesManifestContributor contributor = new();
        MUiEngineManifest manifest = new();
        UiEngineManifestContext context = new()
        {
            Manifest = manifest,
            Services = Substitute.For<IServiceProvider>()
        };

        await contributor.ContributeAsync(context);

        manifest.ComponentRegistry.Components.Should().ContainKey("nrules-editor");
        MUiEngineComponentDescriptor descriptor = manifest.ComponentRegistry.Components["nrules-editor"];
        descriptor.ComponentType.Should().Be("nrules-editor");
        descriptor.BundleUrl.Should().Be("/assets/muonroi-rule-components.iife.js");
        descriptor.CssUrl.Should().Be("/assets/muonroi-rule-components.css");
        descriptor.CustomElementTag.Should().Be("mu-nrules-editor");
        descriptor.IsLazyLoaded.Should().BeTrue();
        descriptor.RequiredTier.Should().Be("Professional");

        string expectedScreenKey = MUiEngineKeyBuilder.BuildScreenKey("rule.engine.nrules");
        string expectedDataSourceKey = MUiEngineKeyBuilder.BuildDataSourceKey("rule.engine.nrules");
        string expectedSaveActionKey = MUiEngineKeyBuilder.BuildActionKey("rule.engine.nrules.save");
        string expectedTestActionKey = MUiEngineKeyBuilder.BuildActionKey("rule.engine.nrules.test");

        manifest.Screens.Should().ContainSingle();
        MUiEngineScreen screen = manifest.Screens[0];
        screen.ScreenKey.Should().Be(expectedScreenKey);
        screen.UiKey.Should().Be("rule.engine.nrules");
        screen.Title.Should().Be("NRules Editor");
        screen.Route.Should().Be("/rule-engine/nrules");
        screen.RequiredCapability.Should().Be("nrules");
        screen.IsVisible.Should().BeTrue();
        screen.IsEnabled.Should().BeTrue();
        screen.DataSourceKey.Should().Be(expectedDataSourceKey);
        screen.ActionKeys.Should().BeEquivalentTo([expectedSaveActionKey, expectedTestActionKey]);
        screen.Components.Should().ContainSingle();
        screen.Components[0].ComponentType.Should().Be("nrules-editor");
        screen.Components[0].Slot.Should().Be("main");
        screen.Components[0].Props["apiBase"].Should().Be("/api/v1/rule-engine/nrules");
        screen.Components[0].Props["testEndpoint"].Should().Be("/api/v1/rule-engine/test");
        screen.Components[0].Props["maxRules"].Should().Be("500");

        manifest.Actions.Should().HaveCount(2);
        manifest.Actions.Should().ContainSingle(a =>
            a.ActionKey == expectedSaveActionKey &&
            a.PermissionName == "RuleEngine.NRules.Update" &&
            a.ActionType == "submit");
        manifest.Actions.Should().ContainSingle(a =>
            a.ActionKey == expectedTestActionKey &&
            a.PermissionName == "RuleEngine.NRules.Test" &&
            a.ActionType == "command");

        manifest.DataSources.Should().ContainSingle();
        manifest.DataSources[0].DataSourceKey.Should().Be(expectedDataSourceKey);
        manifest.DataSources[0].EndpointPath.Should().Be("/api/v1/rule-engine/nrules");
        manifest.DataSources[0].HttpMethod.Should().Be("GET");
        manifest.DataSources[0].ResponseModel.Should().Be("NRulesDefinitionListResponse");

        manifest.NavigationGroups.Should().ContainSingle();
        MUiEngineNavigationGroup group = manifest.NavigationGroups[0];
        group.GroupName.Should().Be("rule-engine");
        group.GroupDisplayName.Should().Be("Rule Engine");
        group.Items.Should().ContainSingle();
        group.Items[0].Title.Should().Be("NRules");
        group.Items[0].Route.Should().Be("/rule-engine/nrules");
        group.Items[0].Type.Should().Be(PermissionType.Menu);
        group.Items[0].Order.Should().Be(20);
        group.Items[0].ScreenKey.Should().Be(expectedScreenKey);
    }

    [Fact]
    public async Task ContributeAsync_CalledTwice_IsIdempotent()
    {
        NRulesManifestContributor contributor = new();
        MUiEngineManifest manifest = new();
        UiEngineManifestContext context = new()
        {
            Manifest = manifest,
            Services = Substitute.For<IServiceProvider>()
        };

        await contributor.ContributeAsync(context);
        await contributor.ContributeAsync(context);

        manifest.Screens.Should().ContainSingle();
        manifest.Actions.Should().HaveCount(2);
        manifest.DataSources.Should().ContainSingle();
        manifest.NavigationGroups.Should().ContainSingle();
        manifest.NavigationGroups[0].Items.Should().ContainSingle();
    }

    [Fact]
    public async Task ContributeAsync_ReusesExistingRuleEngineNavigationGroup()
    {
        NRulesManifestContributor contributor = new();
        MUiEngineManifest manifest = new();
        MUiEngineNavigationGroup existingGroup = new()
        {
            GroupName = "RULE-ENGINE",
            GroupDisplayName = "Custom Rule Engine"
        };
        manifest.NavigationGroups.Add(existingGroup);
        UiEngineManifestContext context = new()
        {
            Manifest = manifest,
            Services = Substitute.For<IServiceProvider>()
        };

        await contributor.ContributeAsync(context);

        manifest.NavigationGroups.Should().ContainSingle();
        manifest.NavigationGroups[0].Should().BeSameAs(existingGroup);
        existingGroup.Items.Should().ContainSingle(x => x.Title == "NRules");
    }
}
