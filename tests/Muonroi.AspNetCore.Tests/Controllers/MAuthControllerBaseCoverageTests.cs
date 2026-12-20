namespace Muonroi.AspNetCore.Tests.Controllers;

public sealed class MAuthControllerBaseCoverageTests
{
    private static (TestAuthController Controller, IPermissionService<TestPerm> PermService, MAuthenticateInfoContext AuthCtx)
        CreateController(bool includeAuthContext = true)
    {
        IAuthService<TestPerm, TestDbContext> authService = Substitute.For<IAuthService<TestPerm, TestDbContext>>();
        IPermissionService<TestPerm> permService = Substitute.For<IPermissionService<TestPerm>>();
        ILicenseGuard licenseGuard = Substitute.For<ILicenseGuard>();
        MAuthenticateInfoContext authCtx = new(true) { Language = "vi-VN" };

        ServiceCollection services = new();
        services.AddSingleton(licenseGuard);
        if (includeAuthContext)
        {
            services.AddSingleton(authCtx);
        }
        ServiceProvider sp = services.BuildServiceProvider();

        TestAuthController controller = new(authService, permService)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestServices = sp }
            }
        };
        return (controller, permService, authCtx);
    }

    private static MUiEngineManifest CreateRichManifest(Guid userId) => new()
    {
        SchemaVersion = MUiEngineManifest.MSchemaVersionV2,
        UserId = userId,
        TenantId = "t1",
        LicenseTier = "Enterprise",
        NavigationGroups =
        [
            new MUiEngineNavigationGroup
            {
                GroupName = "Main",
                GroupDisplayName = "Main Group",
                Items =
                [
                    new MUiEngineNavigationNode
                    {
                        NodeKey = "node-1",
                        UiKey = "orders",
                        Title = "Orders",
                        Route = "/orders",
                        Type = PermissionType.Menu,
                        Icon = "list",
                        Order = 1,
                        IsVisible = true,
                        IsEnabled = true,
                        ScreenKey = "screen-orders",
                        ActionKeys = ["act-create"],
                        Children =
                        [
                            new MUiEngineNavigationNode
                            {
                                NodeKey = "node-1-1",
                                UiKey = "orders.detail",
                                Title = "Order Detail",
                                Route = "/orders/detail",
                                Type = PermissionType.Tab,
                                IsVisible = true,
                                IsEnabled = true
                            }
                        ]
                    }
                ]
            }
        ],
        Screens =
        [
            new MUiEngineScreen
            {
                ScreenKey = "screen-orders",
                UiKey = "orders",
                Title = "Orders",
                Route = "/orders",
                IsVisible = true,
                IsEnabled = true
            }
        ]
    };

    [Fact]
    public async Task GetUiEngineManifest_RoutingProjectionAndEtag304_AndAcceptLanguageOverride()
    {
        (TestAuthController controller, IPermissionService<TestPerm> permService, MAuthenticateInfoContext authCtx) = CreateController();
        Guid userId = Guid.NewGuid();
        permService.GetUiEngineManifestAsync(userId, Arg.Any<CancellationToken>())
            .Returns(_ => new MResponse<MUiEngineManifest> { Result = CreateRichManifest(userId) });

        controller.Request.Headers.AcceptLanguage = "en-US, vi-VN;q=0.9";

        IActionResult first = await controller.GetUiEngineManifest(userId, "routing", CancellationToken.None);

        authCtx.Language.Should().Be("en-US");
        string etag = controller.Response.Headers.ETag.ToString();
        etag.Should().NotBeNullOrWhiteSpace();
        first.Should().BeOfType<ObjectResult>();

        // Matching ETag returns 304 NotModified
        controller.Request.Headers.IfNoneMatch = etag;
        IActionResult second = await controller.GetUiEngineManifest(userId, "routing", CancellationToken.None);
        second.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status304NotModified);
    }

    [Fact]
    public async Task GetUiEngineManifest_NullResult_AndNoAuthContextInDI_ReturnsActionResult()
    {
        (TestAuthController controller, IPermissionService<TestPerm> permService, _) = CreateController(includeAuthContext: false);
        Guid userId = Guid.NewGuid();
        MResponse<MUiEngineManifest> errorResponse = new();
        errorResponse.AddError("NOT_FOUND");
        permService.GetUiEngineManifestAsync(userId, Arg.Any<CancellationToken>()).Returns(errorResponse);

        controller.Request.Headers.AcceptLanguage = "fr-FR";
        IActionResult res = await controller.GetUiEngineManifest(userId, null, CancellationToken.None);

        res.Should().NotBeNull();
    }

    [Fact]
    public async Task GetCurrentUserUiEngineManifest_UnauthorizedAndClaimFallbacks()
    {
        (TestAuthController controller, IPermissionService<TestPerm> permService, _) = CreateController();

        // Missing user claim -> 401
        IActionResult unauth = await controller.GetCurrentUserUiEngineManifest(null, CancellationToken.None);
        unauth.Should().BeOfType<UnauthorizedObjectResult>();

        // Fallback via "sub" claim
        Guid userId = Guid.NewGuid();
        controller.ControllerContext.HttpContext.User = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim("sub", userId.ToString())]));
        permService.GetUiEngineManifestAsync(userId, Arg.Any<CancellationToken>())
            .Returns(new MResponse<MUiEngineManifest> { Result = CreateRichManifest(userId) });

        IActionResult okSub = await controller.GetCurrentUserUiEngineManifest("routing", CancellationToken.None);
        okSub.Should().BeOfType<ObjectResult>();

        // Fallback via ClaimTypes.NameIdentifier on GetCurrentUserUiManifest
        controller.ControllerContext.HttpContext.User = new ClaimsPrincipal(
            new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())]));
        permService.GetUiManifestAsync(userId, Arg.Any<CancellationToken>())
            .Returns(new MResponse<MUiManifest> { Result = new MUiManifest() });

        IActionResult okUiManifest = await controller.GetCurrentUserUiManifest(CancellationToken.None);
        okUiManifest.Should().BeOfType<ObjectResult>();
    }
}
