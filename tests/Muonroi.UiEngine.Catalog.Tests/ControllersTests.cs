using FluentAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Integration.Abstractions;
using Muonroi.UiEngine.Catalog.Controllers;
using Muonroi.UiEngine.Catalog.Models;
using Muonroi.UiEngine.Catalog.Services;
using NSubstitute;

namespace Muonroi.UiEngine.Catalog.Tests;

public sealed class ControllersTests
{
    [Fact]
    public void MConnectorCatalogController_WhenRegistryNotRegistered_ReturnsEmptyArray()
    {
        IServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        MConnectorCatalogController controller = new(sp);

        IActionResult result = controller.ListConnectorCatalog();

        OkObjectResult ok = result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeAssignableTo<object[]>().Which.Should().BeEmpty();
    }

    [Fact]
    public void MConnectorCatalogController_WhenRegistryRegistered_ReturnsAvailableConnectors()
    {
        IConnectorRegistry registry = Substitute.For<IConnectorRegistry>();
        List<ConnectorMetadata> expected =
        [
            new ConnectorMetadata
            {
                Type = "http",
                DisplayName = "HTTP Connector",
                Category = "Network",
                IconSvg = "<svg />",
                Description = "Calls HTTP endpoints"
            }
        ];
        registry.ListAvailable().Returns(expected);

        ServiceCollection services = new();
        services.AddSingleton(registry);
        IServiceProvider sp = services.BuildServiceProvider();

        MConnectorCatalogController controller = new(sp);

        IActionResult result = controller.ListConnectorCatalog();

        OkObjectResult ok = result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeSameAs(expected);
        registry.Received(1).ListAvailable();
    }

    [Fact]
    public async Task MRuleCatalogCompatController_MListCatalog_FiltersGroupsAndSorts()
    {
        ICatalogScanService scanService = Substitute.For<ICatalogScanService>();
        scanService.ScanRulesAsync(Arg.Any<CancellationToken>()).Returns(
        [
            new MUiEngineCatalogRuleDescriptor
            {
                Code = "DISABLED_RULE",
                Name = "Disabled Rule",
                ContextType = "Orders",
                IsEnabled = false,
                Order = 1,
                HookPoint = "BeforeRule",
                RuleType = "Validation",
                Source = "code-first"
            },
            new MUiEngineCatalogRuleDescriptor
            {
                Code = "Z_CODE",
                Name = "Zeta Rule",
                ContextType = "Billing",
                IsEnabled = true,
                Order = 20,
                HookPoint = "AfterRule",
                RuleType = "Business",
                Source = "runtime-json"
            },
            new MUiEngineCatalogRuleDescriptor
            {
                Code = "A_CODE",
                Name = "Alpha Rule",
                ContextType = "Billing",
                IsEnabled = true,
                Order = 10,
                HookPoint = "BeforeRule",
                RuleType = "Validation",
                Source = "code-first"
            },
            new MUiEngineCatalogRuleDescriptor
            {
                Code = "FALLBACK_CODE",
                Name = "   ",
                ContextType = "   ",
                IsEnabled = true,
                Order = 5,
                HookPoint = "",
                RuleType = "Validation",
                Source = "   "
            }
        ]);

        MRuleCatalogCompatController controller = new(scanService);

        ActionResult<IReadOnlyList<MRuleCatalogGroupResponse>> allResult = await controller.MListCatalog();
        OkObjectResult allOk = allResult.Result.Should().BeOfType<OkObjectResult>().Subject;
        IReadOnlyList<MRuleCatalogGroupResponse> groups = allOk.Value.Should().BeAssignableTo<IReadOnlyList<MRuleCatalogGroupResponse>>().Subject;

        groups.Should().HaveCount(2);
        groups[0].Category.Should().Be("Billing");
        groups[0].Items.Select(x => x.DisplayName).Should().Equal("Alpha Rule", "Zeta Rule");
        groups[0].Items[0].Tags.Should().Equal("Validation", "code-first", "BeforeRule");

        groups[1].Category.Should().Be("Rules");
        groups[1].Items.Should().ContainSingle();
        groups[1].Items[0].DisplayName.Should().Be("FALLBACK_CODE");
        groups[1].Items[0].Tags.Should().Equal("Validation");

        // Filter by category (case-insensitive)
        ActionResult<IReadOnlyList<MRuleCatalogGroupResponse>> catResult = await controller.MListCatalog(category: "billing");
        IReadOnlyList<MRuleCatalogGroupResponse> catGroups = catResult.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeAssignableTo<IReadOnlyList<MRuleCatalogGroupResponse>>().Subject;
        catGroups.Should().ContainSingle().Which.Category.Should().Be("Billing");

        // Filter by search matching Code
        ActionResult<IReadOnlyList<MRuleCatalogGroupResponse>> codeSearch = await controller.MListCatalog(search: "  z_code ");
        IReadOnlyList<MRuleCatalogGroupResponse> codeGroups = codeSearch.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeAssignableTo<IReadOnlyList<MRuleCatalogGroupResponse>>().Subject;
        codeGroups.Should().ContainSingle().Which.Items.Should().ContainSingle().Which.Code.Should().Be("Z_CODE");

        // Filter by search matching DisplayName (not Code)
        ActionResult<IReadOnlyList<MRuleCatalogGroupResponse>> nameSearch = await controller.MListCatalog(search: "alpha");
        IReadOnlyList<MRuleCatalogGroupResponse> nameGroups = nameSearch.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeAssignableTo<IReadOnlyList<MRuleCatalogGroupResponse>>().Subject;
        nameGroups.Should().ContainSingle().Which.Items.Should().ContainSingle().Which.Code.Should().Be("A_CODE");

        // Filter by search matching Description (not Code or DisplayName)
        ActionResult<IReadOnlyList<MRuleCatalogGroupResponse>> descSearch = await controller.MListCatalog(search: "Order: 20");
        IReadOnlyList<MRuleCatalogGroupResponse> descGroups = descSearch.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeAssignableTo<IReadOnlyList<MRuleCatalogGroupResponse>>().Subject;
        descGroups.Should().ContainSingle().Which.Items.Should().ContainSingle().Which.Code.Should().Be("Z_CODE");

        // Filter by search matching nothing
        ActionResult<IReadOnlyList<MRuleCatalogGroupResponse>> noMatch = await controller.MListCatalog(search: "does-not-exist-xyz");
        IReadOnlyList<MRuleCatalogGroupResponse> emptyGroups = noMatch.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeAssignableTo<IReadOnlyList<MRuleCatalogGroupResponse>>().Subject;
        emptyGroups.Should().BeEmpty();
    }

    [Fact]
    public async Task MRuleCatalogCompatController_MGetItem_HandlesFoundFallbackAndNotFound()
    {
        ICatalogScanService scanService = Substitute.For<ICatalogScanService>();
        scanService.ScanRulesAsync(Arg.Any<CancellationToken>()).Returns(
        [
            new MUiEngineCatalogRuleDescriptor
            {
                Code = "NAMED_RULE",
                Name = "Named Display",
                ContextType = "Orders",
                Order = 3,
                HookPoint = "BeforeRule",
                RuleType = "Validation",
                Source = "code-first"
            },
            new MUiEngineCatalogRuleDescriptor
            {
                Code = "FALLBACK_ITEM",
                Name = "",
                ContextType = "",
                Order = 7,
                HookPoint = "",
                RuleType = "",
                Source = "runtime-json"
            }
        ]);

        MRuleCatalogCompatController controller = new(scanService);

        ActionResult<MRuleCatalogItemResponse> missing = await controller.MGetItem("NO_SUCH_RULE");
        missing.Result.Should().BeOfType<NotFoundResult>();

        ActionResult<MRuleCatalogItemResponse> named = await controller.MGetItem("named_rule");
        MRuleCatalogItemResponse namedItem = named.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<MRuleCatalogItemResponse>().Subject;
        namedItem.Code.Should().Be("NAMED_RULE");
        namedItem.DisplayName.Should().Be("Named Display");
        namedItem.Category.Should().Be("Orders");
        namedItem.Description.Should().Be("Order: 3, HookPoint: BeforeRule, Type: Validation");
        namedItem.Tags.Should().Equal("Validation", "code-first", "BeforeRule");

        ActionResult<MRuleCatalogItemResponse> fallback = await controller.MGetItem("FALLBACK_ITEM");
        MRuleCatalogItemResponse fallbackItem = fallback.Result.Should().BeOfType<OkObjectResult>().Subject
            .Value.Should().BeOfType<MRuleCatalogItemResponse>().Subject;
        fallbackItem.DisplayName.Should().Be("FALLBACK_ITEM");
        fallbackItem.Category.Should().Be("Rules");
        fallbackItem.Tags.Should().Equal("runtime-json");
    }

    [Fact]
    public async Task UiEngineCatalogController_CachesEndpointsAndHandlesTenantAndSnapshots()
    {
        ICatalogScanService scanService = Substitute.For<ICatalogScanService>();
        ICatalogSnapshotStore snapshotStore = Substitute.For<ICatalogSnapshotStore>();
        ISystemExecutionContextAccessor contextAccessor = Substitute.For<ISystemExecutionContextAccessor>();
        ISystemExecutionContext tenantContext = Substitute.For<ISystemExecutionContext>();
        tenantContext.TenantId.Returns("  tenant-42  ");
        contextAccessor.Get().Returns(tenantContext);

        using MemoryCache cache = new(new MemoryCacheOptions());
        UiEngineCatalogController controller = new(scanService, snapshotStore, contextAccessor, cache);

        IReadOnlyList<MUiEngineCatalogApiDescriptor> apis = [new MUiEngineCatalogApiDescriptor { Route = "/api/v1/test", HttpMethod = "GET" }];
        IReadOnlyList<MUiEngineCatalogRuleDescriptor> rules = [new MUiEngineCatalogRuleDescriptor { Code = "R1" }];
        IReadOnlyList<MUiEngineCatalogBinding> bindings = [new MUiEngineCatalogBinding { EndpointRoute = "/api/v1/test" }];
        MUiEngineCatalogGraph graph = new();

        scanService.ScanApisAsync(Arg.Any<CancellationToken>()).Returns(apis);
        scanService.ScanRulesAsync(Arg.Any<CancellationToken>()).Returns(rules);
        scanService.BuildBindingsAsync(Arg.Any<CancellationToken>()).Returns(bindings);
        scanService.BuildGraphAsync(Arg.Any<CancellationToken>()).Returns(graph);

        // Pre-seed a null value in cache to exercise the `existing is not null` false branch
        cache.Set<IReadOnlyList<MUiEngineCatalogApiDescriptor>?>("ui-engine:catalog:tenant-42:apis", null);

        // First calls populate cache; second calls return cached results
        (await controller.GetApis(CancellationToken.None)).Should().BeSameAs(apis);
        (await controller.GetApis(CancellationToken.None)).Should().BeSameAs(apis);
        await scanService.Received(1).ScanApisAsync(Arg.Any<CancellationToken>());

        (await controller.GetRules(CancellationToken.None)).Should().BeSameAs(rules);
        (await controller.GetRules(CancellationToken.None)).Should().BeSameAs(rules);
        await scanService.Received(1).ScanRulesAsync(Arg.Any<CancellationToken>());

        (await controller.GetBindings(CancellationToken.None)).Should().BeSameAs(bindings);
        (await controller.GetBindings(CancellationToken.None)).Should().BeSameAs(bindings);
        await scanService.Received(1).BuildBindingsAsync(Arg.Any<CancellationToken>());

        (await controller.GetGraph(CancellationToken.None)).Should().BeSameAs(graph);
        (await controller.GetGraph(CancellationToken.None)).Should().BeSameAs(graph);
        await scanService.Received(1).BuildGraphAsync(Arg.Any<CancellationToken>());

        // Snapshots list
        IReadOnlyList<CatalogSnapshotSummary> summaries = [new CatalogSnapshotSummary { SnapshotId = Guid.NewGuid(), TenantId = "tenant-42" }];
        snapshotStore.ListSnapshotsAsync("tenant-42", 15, Arg.Any<CancellationToken>()).Returns(summaries);
        (await controller.GetSnapshots(15, CancellationToken.None)).Should().BeSameAs(summaries);

        // Latest snapshot: NotFound then Ok
        snapshotStore.GetLatestSnapshotAsync("tenant-42", Arg.Any<CancellationToken>()).Returns((MUiEngineCatalogSnapshot?)null);
        (await controller.GetLatestSnapshot(CancellationToken.None)).Result.Should().BeOfType<NotFoundResult>();

        MUiEngineCatalogSnapshot savedSnapshot = new() { SnapshotId = Guid.NewGuid(), TenantId = "tenant-42", Graph = graph };
        snapshotStore.GetLatestSnapshotAsync("tenant-42", Arg.Any<CancellationToken>()).Returns(savedSnapshot);
        ActionResult<MUiEngineCatalogSnapshot> latestOk = await controller.GetLatestSnapshot(CancellationToken.None);
        latestOk.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeSameAs(savedSnapshot);

        // CaptureSnapshot refreshes graph cache and returns Ok
        MUiEngineCatalogGraph newGraph = new() { Nodes = [new MUiEngineCatalogGraphNode { Id = "endpoint:GET:/x" }] };
        scanService.BuildGraphAsync(Arg.Any<CancellationToken>()).Returns(newGraph);
        MUiEngineCatalogSnapshot captured = new() { SnapshotId = Guid.NewGuid(), TenantId = "tenant-42", Graph = newGraph };
        snapshotStore.SaveSnapshotAsync("tenant-42", newGraph, Arg.Any<CancellationToken>()).Returns(captured);

        ActionResult<MUiEngineCatalogSnapshot> captureResult = await controller.CaptureSnapshot(CancellationToken.None);
        captureResult.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeSameAs(captured);

        // Subsequent GetGraph returns the newly cached graph without calling BuildGraphAsync again
        (await controller.GetGraph(CancellationToken.None)).Should().BeSameAs(newGraph);
        await scanService.Received(2).BuildGraphAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UiEngineCatalogController_WhenTenantIdIsWhitespace_FallsBackToGlobalTenant()
    {
        ICatalogScanService scanService = Substitute.For<ICatalogScanService>();
        ICatalogSnapshotStore snapshotStore = Substitute.For<ICatalogSnapshotStore>();
        ISystemExecutionContextAccessor contextAccessor = Substitute.For<ISystemExecutionContextAccessor>();
        ISystemExecutionContext emptyTenantContext = Substitute.For<ISystemExecutionContext>();
        emptyTenantContext.TenantId.Returns("   ");
        contextAccessor.Get().Returns(emptyTenantContext);

        using MemoryCache cache = new(new MemoryCacheOptions());
        UiEngineCatalogController controller = new(scanService, snapshotStore, contextAccessor, cache);

        snapshotStore.ListSnapshotsAsync("_global", 20, Arg.Any<CancellationToken>()).Returns([]);

        IReadOnlyList<CatalogSnapshotSummary> result = await controller.GetSnapshots();

        result.Should().BeEmpty();
        await snapshotStore.Received(1).ListSnapshotsAsync("_global", 20, Arg.Any<CancellationToken>());
    }
}
