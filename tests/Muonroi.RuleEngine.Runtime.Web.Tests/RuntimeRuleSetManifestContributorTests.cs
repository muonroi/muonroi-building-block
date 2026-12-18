using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.Enums;
using Muonroi.Core.Abstractions.Models;
using Muonroi.RuleEngine.Runtime.Web.Contributors;

namespace Muonroi.RuleEngine.Runtime.Web.Tests;

public sealed class RuntimeRuleSetManifestContributorTests
{
    [Fact]
    public void Properties_ShouldHaveExpectedDefaults()
    {
        RuntimeRuleSetManifestContributor contributor = new();

        contributor.Order.Should().Be(140);
        contributor.ModuleId.Should().Be("runtime-ruleset");
        contributor.RequiredTier.Should().Be("Starter");
    }

    [Fact]
    public async Task ContributeAsync_OnEmptyManifest_ShouldPopulateAllComponentsScreensActionsDataSourcesAndNav()
    {
        RuntimeRuleSetManifestContributor contributor = new();
        MUiEngineManifest manifest = new();
        UiEngineManifestContext context = new()
        {
            Manifest = manifest,
            Services = new ServiceCollection().BuildServiceProvider()
        };

        await contributor.ContributeAsync(context);

        manifest.ComponentRegistry.Components.Should().ContainKeys("runtime-ruleset-list", "runtime-ruleset-editor");
        manifest.ComponentRegistry.Components["runtime-ruleset-list"].CustomElementTag.Should().Be("mu-runtime-ruleset-list");
        manifest.ComponentRegistry.Components["runtime-ruleset-editor"].CustomElementTag.Should().Be("mu-runtime-ruleset-editor");

        manifest.Screens.Should().HaveCount(2);
        manifest.Screens.Select(s => s.UiKey).Should().Contain(["runtime.ruleset.list", "runtime.ruleset.editor"]);

        manifest.Actions.Should().HaveCount(6);
        manifest.Actions.Select(a => a.UiKey).Should().Contain(
        [
            "runtime.ruleset.view",
            "runtime.ruleset.save",
            "runtime.ruleset.activate",
            "runtime.ruleset.validate",
            "runtime.ruleset.export",
            "runtime.ruleset.dryrun"
        ]);

        manifest.DataSources.Should().HaveCount(2);
        manifest.DataSources.Select(d => d.UiKey).Should().Contain(["runtime.ruleset.list", "runtime.ruleset.editor"]);

        manifest.NavigationGroups.Should().ContainSingle(g => g.GroupName == "rule-engine");
        manifest.NavigationGroups[0].Items.Should().ContainSingle(i => i.UiKey == "runtime.ruleset.list");
    }

    [Fact]
    public async Task ContributeAsync_CalledTwice_ShouldBeIdempotentAndSortExistingGroupItems()
    {
        RuntimeRuleSetManifestContributor contributor = new();
        MUiEngineManifest manifest = new();
        manifest.NavigationGroups.Add(new MUiEngineNavigationGroup
        {
            GroupName = "rule-engine",
            GroupDisplayName = "Rule Engine",
            Items =
            [
                new MUiEngineNavigationNode
                {
                    NodeKey = "node.z",
                    UiKey = "z.item",
                    Title = "Z Item",
                    Route = "/z",
                    Type = PermissionType.Menu,
                    Order = 20,
                    ScreenKey = "screen.z"
                },
                new MUiEngineNavigationNode
                {
                    NodeKey = "node.a",
                    UiKey = "a.item",
                    Title = "A Item",
                    Route = "/a",
                    Type = PermissionType.Menu,
                    Order = 15,
                    ScreenKey = "screen.a"
                }
            ]
        });

        UiEngineManifestContext context = new()
        {
            Manifest = manifest,
            Services = new ServiceCollection().BuildServiceProvider()
        };

        await contributor.ContributeAsync(context);
        await contributor.ContributeAsync(context);

        manifest.Screens.Should().HaveCount(2);
        manifest.Actions.Should().HaveCount(6);
        manifest.DataSources.Should().HaveCount(2);
        manifest.NavigationGroups.Should().ContainSingle();
        manifest.NavigationGroups[0].Items.Select(x => x.UiKey)
            .Should().ContainInOrder("a.item", "runtime.ruleset.list", "z.item");
    }
}
