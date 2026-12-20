namespace Muonroi.AspNetCore.Tests.ActionFilters;

public sealed class Batch3FiltersAndQuotaCoverageTests
{
    private enum SamplePerm { View = 1 }

    // ─────────────────────────────────────────────────────────────────────────
    // RequestLoggingFilter
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task RequestLoggingFilter_CoversAllArgumentTypesSanitizerExceptionsAndSerializationFailure()
    {
        IMLog<RequestLoggingFilter> logger = Substitute.For<IMLog<RequestLoggingFilter>>();
        IMJsonSerializeService json = Substitute.For<IMJsonSerializeService>();
        json.Serialize(Arg.Is<object>(o => o is UnserializableArg))
            .Returns(_ => throw new InvalidOperationException("cannot serialize"));
        json.Serialize(Arg.Is<object>(o => !(o is UnserializableArg))).Returns("{}");

        ILogSanitizer sanitizer = Substitute.For<ILogSanitizer>();
        sanitizer.Sanitize(Arg.Any<IDictionary<string, object?>>()).Returns(ci => ci.Arg<IDictionary<string, object?>>());

        MAuthenticateInfoContext authContext = new(true) { Caller = "web", CurrentUsername = "alice" };
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["SiteCode"] = "S1" })
            .Build();
        IHostEnvironment env = Substitute.For<IHostEnvironment>();
        env.ApplicationName.Returns("MyApp");

        RequestLoggingFilter filter = new(logger, json, authContext, config, env, sanitizer);

        DefaultHttpContext httpContext = new();
        httpContext.Connection.RemoteIpAddress = IPAddress.Loopback;
        httpContext.Request.Method = "POST";
        httpContext.Request.Path = "/api/test";

        using MemoryStream stream = new();
        using ManualResetEvent waitHandle = new(false);

        Dictionary<string, object?> args = new()
        {
            ["nullVal"] = null,
            ["ct"] = CancellationToken.None,
            ["httpCtx"] = httpContext,
            ["httpReq"] = httpContext.Request,
            ["httpRes"] = httpContext.Response,
            ["user"] = new ClaimsPrincipal(),
            ["stream"] = stream,
            ["wait"] = waitHandle,
            ["num"] = 42,
            ["enumVal"] = SamplePerm.View,
            ["str"] = "hello",
            ["dec"] = 12.34m,
            ["dt"] = DateTime.UtcNow,
            ["dto"] = DateTimeOffset.UtcNow,
            ["ts"] = TimeSpan.FromSeconds(5),
            ["guid"] = Guid.NewGuid(),
            ["obj"] = new { Id = 1 },
            ["badObj"] = new UnserializableArg()
        };

        ActionContext actionContext = new(httpContext, new RouteData(), new ActionDescriptor { DisplayName = "TestAction" });
        ActionExecutingContext executingContext = new(actionContext, [], args, new object());

        // Case 1: MException thrown by action
        await filter.OnActionExecutionAsync(executingContext, () =>
            Task.FromResult(new ActionExecutedContext(actionContext, [], new object())
            {
                Exception = new MNotFoundException("Order", 99)
            }));

        // Case 2: Regular Exception thrown by action
        await filter.OnActionExecutionAsync(executingContext, () =>
            Task.FromResult(new ActionExecutedContext(actionContext, [], new object())
            {
                Exception = new InvalidOperationException("generic failure")
            }));

        logger.Received().Warn(Arg.Any<string>(), Arg.Any<object?[]>());
        logger.Received(4).Info("{@Entry}", Arg.Any<MLogEntry>());
    }

    private sealed class UnserializableArg { }

    // ─────────────────────────────────────────────────────────────────────────
    // TenantQuotaController
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task TenantQuotaController_CoversForbidFallbackAndAllUpgradeTiers()
    {
        ITenantQuotaTracker tracker = Substitute.For<ITenantQuotaTracker>();
        ITenantQuotaStore store = Substitute.For<ITenantQuotaStore>();
        TenantQuotaController controller = new(tracker, store);

        string? prevTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = "tenant-a";

            // Forbid branches for mismatched tenant
            (await controller.GetUsage("tenant-b")).Should().BeOfType<ForbidResult>();
            (await controller.GetLimits("tenant-b")).Should().BeOfType<ForbidResult>();
            (await controller.UpgradeTier("tenant-b", new UpgradeRequest(TenantTier.Starter))).Should().BeOfType<ForbidResult>();

            // GetLimits fallback to Free when store returns null
            store.GetQuotaAsync("tenant-a", Arg.Any<CancellationToken>()).Returns(Task.FromResult<TenantQuota?>(null));
            IActionResult limitsRes = await controller.GetLimits("tenant-a");
            limitsRes.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<TenantQuota>()
                .Which.TenantId.Should().Be("tenant-a");

            // UpgradeTier for all 4 enum values
            foreach (TenantTier tier in new[] { TenantTier.Free, TenantTier.Starter, TenantTier.Professional, TenantTier.Enterprise })
            {
                IActionResult upgradeRes = await controller.UpgradeTier("tenant-a", new UpgradeRequest(tier));
                upgradeRes.Should().BeOfType<OkObjectResult>();
            }
        }
        finally
        {
            TenantContext.CurrentTenantId = prevTenant;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // RequireAuthenticatedTokenFilter
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task RequireAuthenticatedTokenFilter_CoversMissingHeaderAndInvalidHeaderBranches()
    {
        DbContextOptions<TestDbContext> opts = new DbContextOptionsBuilder<TestDbContext>()
            .UseInMemoryDatabase($"req-auth-filter-{Guid.NewGuid()}")
            .Options;
        await using TestDbContext db = new(opts);
        IMultiLevelCacheService cache = Substitute.For<IMultiLevelCacheService>();
        IMLog<MDbContext> logger = Substitute.For<IMLog<MDbContext>>();

        RequireAuthenticatedTokenFilter<TestDbContext, SamplePerm> filter = new(db, cache, logger);

        // 1. Endpoint with [Authorize], empty Authorization header -> UnauthorizedResult
        DefaultHttpContext ctxEmpty = new();
        ctxEmpty.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(new AuthorizeAttribute()), "auth-ep"));
        ActionExecutingContext execEmpty = new(
            new ActionContext(ctxEmpty, new RouteData(), new ActionDescriptor()),
            [], new Dictionary<string, object?>(), new object());

        bool nextCalled1 = false;
        await filter.OnActionExecutionAsync(execEmpty, () =>
        {
            nextCalled1 = true;
            return Task.FromResult(new ActionExecutedContext(execEmpty, [], new object()));
        });
        nextCalled1.Should().BeFalse();
        execEmpty.Result.Should().BeOfType<UnauthorizedResult>();

        // 2. Endpoint with [Authorize], non-empty invalid Authorization header -> clears Items & User and returns UnauthorizedResult
        DefaultHttpContext ctxInvalid = new();
        ctxInvalid.Request.Headers.Authorization = "Bearer invalid-token";
        ctxInvalid.Items["k"] = "v";
        ctxInvalid.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(new AuthorizeAttribute()), "auth-ep"));
        ActionExecutingContext execInvalid = new(
            new ActionContext(ctxInvalid, new RouteData(), new ActionDescriptor()),
            [], new Dictionary<string, object?>(), new object());

        bool nextCalled2 = false;
        await filter.OnActionExecutionAsync(execInvalid, () =>
        {
            nextCalled2 = true;
            return Task.FromResult(new ActionExecutedContext(execInvalid, [], new object()));
        });
        nextCalled2.Should().BeFalse();
        execInvalid.Result.Should().BeOfType<UnauthorizedResult>();
        ctxInvalid.Items.Should().BeEmpty();
    }
}
