namespace Muonroi.AspNetCore.Tests.Controllers;

public sealed class UiEngineRuntimeManifestControllerCoverageTests
{
    private sealed class RichRuntimeManifestController(
        IEnumerable<IUiEngineManifestContributor> contributors,
        IConfiguration configuration,
        IServiceProvider serviceProvider,
        IMDateTimeService dateTimeService,
        IMJsonSerializeService jsonSerializeService,
        IMControllerExecutionContextResolver? resolver = null)
        : UiEngineRuntimeManifestControllerBase(contributors, configuration, serviceProvider, dateTimeService, jsonSerializeService, resolver)
    {
        public Task<MUiEngineManifest> CallBuildManifestTwoArgsAsync(Guid userId, CancellationToken ct) =>
            BuildManifestAsync(userId, ct);

        public MControllerExecutionContext CallResolveExecutionContext() => ResolveExecutionContext();
    }

    private sealed class PopulatingContributor(int order) : IUiEngineManifestContributor
    {
        public int Order => order;
        public string ModuleId => "test-module";
        public string RequiredTier => "Free";

        public Task ContributeAsync(UiEngineManifestContext context, CancellationToken cancellationToken = default)
        {
            context.Manifest.NavigationGroups.Add(new MUiEngineNavigationGroup
            {
                GroupName = "G1",
                GroupDisplayName = "Group 1",
                Items =
                [
                    new MUiEngineNavigationNode
                    {
                        NodeKey = "n1",
                        UiKey = "dash",
                        Title = "Dashboard",
                        Route = "/dash",
                        Type = PermissionType.Menu,
                        ActionKeys = ["a1"],
                        Children =
                        [
                            new MUiEngineNavigationNode { NodeKey = "n1-1", UiKey = "dash.sub", Title = "Sub", Route = "/dash/sub" }
                        ]
                    }
                ]
            });
            context.Manifest.Screens.Add(new MUiEngineScreen
            {
                ScreenKey = "s1",
                UiKey = "dash",
                Title = "Dashboard",
                Route = "/dash",
                IsVisible = true,
                IsEnabled = true
            });
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task GetCurrent_WithContributorRoutingProjectionHeadersAndRoutePrefix_CoversAllBranches()
    {
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UiEngineLab:TenantTier"] = "Pro",
                ["UiEngineLab:TenantId"] = "cfg-tenant"
            })
            .Build();
        IMDateTimeService dt = Substitute.For<IMDateTimeService>();
        IMJsonSerializeService json = Substitute.For<IMJsonSerializeService>();
        json.Serialize(Arg.Any<object>()).Returns("{}");

        ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        RichRuntimeManifestController controller = new(
            [new PopulatingContributor(2), new PopulatingContributor(1)],
            config,
            sp,
            dt,
            json);

        DefaultHttpContext httpContext = new() { RequestServices = sp };
        httpContext.Request.Path = "/api/v1/auth/ui-engine/current";
        Guid userId = Guid.NewGuid();
        httpContext.Request.Headers["X-Tenant-Id"] = "hdr-tenant";
        httpContext.Request.Headers["X-Username"] = "hdr-user";
        httpContext.Request.Headers["X-User-Id"] = userId.ToString();
        httpContext.Request.Headers["X-Permissions"] = "p1, p2; p1 | p3";
        httpContext.Request.Headers["X-Tenant-Tier"] = "Enterprise";
        httpContext.Request.Headers["X-Actor"] = "actor-1";
        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

        // Matching prefix in GetRoot
        IActionResult root = controller.GetRoot();
        root.Should().BeOfType<OkObjectResult>();

        // Routing projection with populated nav groups + children + screens
        IActionResult current = await controller.GetCurrent("routing", CancellationToken.None);
        MUiEngineManifest projected = current.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<MUiEngineManifest>().Subject;
        projected.UserId.Should().Be(userId);
        projected.TenantId.Should().Be("hdr-tenant");
        projected.LicenseTier.Should().Be("Enterprise");
        projected.NavigationGroups.Should().HaveCount(2);
        projected.NavigationGroups[0].Items[0].Children.Should().HaveCount(1);
        projected.Screens.Should().HaveCount(2);

        // Two-arg BuildManifestAsync
        MUiEngineManifest built = await controller.CallBuildManifestTwoArgsAsync(Guid.NewGuid(), CancellationToken.None);
        built.Should().NotBeNull();
    }

    [Fact]
    public void ResolveExecutionContext_NullHttpContextAndCustomResolverAndAuthContext_CoversBranches()
    {
        IConfiguration config = new ConfigurationBuilder().Build();
        ServiceProvider emptySp = new ServiceCollection().BuildServiceProvider();

        // 1. Null HttpContext -> empty MControllerExecutionContext
        RichRuntimeManifestController nullHttpController = new(
            [], config, emptySp, Substitute.For<IMDateTimeService>(), Substitute.For<IMJsonSerializeService>());
        nullHttpController.CallResolveExecutionContext().UserId.Should().BeNull();

        // 2. Explicit resolver passed to constructor
        IMControllerExecutionContextResolver resolver = Substitute.For<IMControllerExecutionContextResolver>();
        MControllerExecutionContext expectedCtx = new() { TenantId = "resolved-t", TenantTier = "Starter", Permissions = ["perm.a"] };
        resolver.Resolve(Arg.Any<HttpContext>()).Returns(expectedCtx);

        RichRuntimeManifestController resolvedController = new(
            [], config, emptySp, Substitute.For<IMDateTimeService>(), Substitute.For<IMJsonSerializeService>(), resolver)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = emptySp } }
        };
        resolvedController.CallResolveExecutionContext().Should().BeSameAs(expectedCtx);

        // 3. Fallback with IAuthenticateInfoContext + whitespace headers
        ServiceCollection svcWithAuth = new();
        IAuthenticateInfoContext auth = Substitute.For<IAuthenticateInfoContext>();
        auth.IsAuthenticated.Returns(true);
        auth.TenantId.Returns((string?)null);
        auth.CurrentUsername.Returns((string?)null);
        auth.CurrentUserGuid.Returns("not-a-guid");
        auth.Permission.Returns((string?)null);
        svcWithAuth.AddSingleton(auth);
        using ServiceProvider authSp = svcWithAuth.BuildServiceProvider();

        DefaultHttpContext ctx3 = new() { RequestServices = authSp };
        ctx3.Request.Headers["X-Tenant-Id"] = "   ";
        ctx3.Request.Headers["TenantId"] = "fallback-tenant";
        ctx3.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Name, "claim-name"),
            new Claim(ClaimConstants.Permission, "read")
        ], "Bearer"));

        RichRuntimeManifestController fallbackController = new(
            [], config, authSp, Substitute.For<IMDateTimeService>(), Substitute.For<IMJsonSerializeService>())
        {
            ControllerContext = new ControllerContext { HttpContext = ctx3 }
        };

        MControllerExecutionContext resolved3 = fallbackController.CallResolveExecutionContext();
        resolved3.IsAuthenticated.Should().BeTrue();
        resolved3.TenantId.Should().Be("fallback-tenant");
        resolved3.Username.Should().Be("claim-name");
        resolved3.Permissions.Should().Contain("read");
    }
}
