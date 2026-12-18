using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.Enums;
using Muonroi.Core.Abstractions.Models;
using Muonroi.RuleEngine.DecisionTable.Web.Contributors;

namespace Muonroi.RuleEngine.DecisionTable.Web.Tests;

public sealed class DecisionTableManifestContributorTests
{
    [Fact]
    public void MetadataProperties_ShouldReturnExpectedValues()
    {
        DecisionTableManifestContributor contributor = new();

        contributor.Order.Should().Be(100);
        contributor.ModuleId.Should().Be("decision-table");
        contributor.RequiredTier.Should().Be("Professional");
    }

    [Fact]
    public async Task ContributeAsync_OnEmptyManifest_ShouldPopulateAllComponentsScreensActionsDataSourcesAndNavigation()
    {
        DecisionTableManifestContributor contributor = new();
        MUiEngineManifest manifest = new();
        UiEngineManifestContext context = new()
        {
            Manifest = manifest,
            Services = new ServiceCollection().BuildServiceProvider()
        };

        await contributor.ContributeAsync(context, CancellationToken.None);

        manifest.ComponentRegistry.Components.Should().ContainKeys("decision-table-editor", "decision-table-list");
        manifest.ComponentRegistry.Components["decision-table-editor"].CustomElementTag.Should().Be("mu-decision-table");
        manifest.ComponentRegistry.Components["decision-table-list"].CustomElementTag.Should().Be("mu-decision-table-list");

        manifest.Screens.Should().HaveCount(2);
        manifest.Screens.Select(x => x.Route).Should().Contain(["/decision-tables", "/decision-tables/editor"]);

        manifest.Actions.Should().HaveCount(5);
        manifest.Actions.Select(x => x.PermissionName).Should().Contain([
            "DecisionTables.Create",
            "DecisionTables.Update",
            "DecisionTables.Validate",
            "DecisionTables.Export",
            "DecisionTables.Import"
        ]);

        manifest.DataSources.Should().HaveCount(2);
        manifest.DataSources.Select(x => x.ResponseModel).Should().Contain(["DecisionTableListResponse", "DecisionTableResponse"]);

        manifest.NavigationGroups.Should().ContainSingle(x => x.GroupName == "rule-engine");
        manifest.NavigationGroups[0].Items.Should().ContainSingle(x => x.UiKey == "decision.table.list");
        manifest.NavigationGroups[0].Items[0].Type.Should().Be(PermissionType.Menu);
    }

    [Fact]
    public async Task ContributeAsync_CalledTwice_ShouldBeIdempotentAndSortExistingNavigationItems()
    {
        DecisionTableManifestContributor contributor = new();
        MUiEngineManifest manifest = new();
        manifest.NavigationGroups.Add(new MUiEngineNavigationGroup
        {
            GroupName = "RULE-ENGINE",
            GroupDisplayName = "Rule Engine",
            Items =
            [
                new MUiEngineNavigationNode
                {
                    NodeKey = "node-z",
                    UiKey = "z.last",
                    Title = "Z Last",
                    Route = "/z",
                    Type = PermissionType.Menu,
                    Order = 10,
                    ScreenKey = "screen-z"
                },
                new MUiEngineNavigationNode
                {
                    NodeKey = "node-a",
                    UiKey = "a.first",
                    Title = "A First",
                    Route = "/a",
                    Type = PermissionType.Menu,
                    Order = 1,
                    ScreenKey = "screen-a"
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
        manifest.Actions.Should().HaveCount(5);
        manifest.DataSources.Should().HaveCount(2);
        manifest.NavigationGroups.Should().ContainSingle();
        manifest.NavigationGroups[0].Items.Select(x => x.UiKey).Should().Equal("a.first", "decision.table.list", "z.last");
    }
}
