using Microsoft.AspNetCore.Http.Features;
using Muonroi.AspNetCore.Attributes;
using Muonroi.Caching.Memory.MultiLevel;
using Muonroi.Mediator.Exceptions;

namespace Muonroi.AspNetCore.RuleEngine.Tests;

public class MGenericControllerCoverageTests : IDisposable
{
    public class ScopedEntity : MEntity, ITenantScoped
    {
        public string Name { get; set; } = string.Empty;
        public string? Description { get; set; }
        public string TenantId { get; set; } = string.Empty;
    }

    public class PlainEntity : MEntity
    {
        public string Title { get; set; } = string.Empty;
    }

    public class ExplicitTenantEntity : MEntity, ITenantScoped
    {
        public string Title { get; set; } = string.Empty;
        string? ITenantScoped.TenantId => null;
    }

    public class CoverageDbContext(DbContextOptions<CoverageDbContext> options) : MDbContext(options)
    {
        public DbSet<ScopedEntity> ScopedEntities => Set<ScopedEntity>();
        public DbSet<PlainEntity> PlainEntities => Set<PlainEntity>();
        public DbSet<ExplicitTenantEntity> ExplicitTenantEntities => Set<ExplicitTenantEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<ScopedEntity>().HasKey(x => x.Id);
            modelBuilder.Entity<ScopedEntity>().Property<string?>("ShadowNote");
            modelBuilder.Entity<PlainEntity>().HasKey(x => x.Id);
            modelBuilder.Entity<ExplicitTenantEntity>().HasKey(x => x.Id);
        }
    }

    public class PlainController(
        CoverageDbContext dbContext,
        ILicenseGuard licenseGuard,
        MTokenInfo tokenInfo,
        IConfiguration configuration,
        IMDateTimeService dateTimeService)
        : MGenericController<PlainEntity, CoverageDbContext>(dbContext, licenseGuard, tokenInfo, configuration, dateTimeService);

    public class ExplicitTenantController(
        CoverageDbContext dbContext,
        ILicenseGuard licenseGuard,
        MTokenInfo tokenInfo,
        IConfiguration configuration,
        IMDateTimeService dateTimeService)
        : MGenericController<ExplicitTenantEntity, CoverageDbContext>(dbContext, licenseGuard, tokenInfo, configuration, dateTimeService);

    [GenericCrudPermission(SkipPermissionCheck = true)]
    public class SkipPermissionController(
        CoverageDbContext dbContext,
        ILicenseGuard licenseGuard,
        MTokenInfo tokenInfo,
        IConfiguration configuration,
        IMDateTimeService dateTimeService)
        : MGenericController<ScopedEntity, CoverageDbContext>(dbContext, licenseGuard, tokenInfo, configuration, dateTimeService);

    [GenericCrudPermission]
    public class DefaultPermissionController(
        CoverageDbContext dbContext,
        ILicenseGuard licenseGuard,
        MTokenInfo tokenInfo,
        IConfiguration configuration,
        IMDateTimeService dateTimeService)
        : MGenericController<ScopedEntity, CoverageDbContext>(dbContext, licenseGuard, tokenInfo, configuration, dateTimeService)
    {
        public Task<bool> InvokeCheckPermissionAsync(string operation, CancellationToken ct) =>
            CheckPermissionAsync(operation, ct);
    }

    [GenericCrudPermission(
        ReadPermission = "Custom.Read",
        CreatePermission = "Custom.Create",
        UpdatePermission = "Custom.Update",
        DeletePermission = "Custom.Delete")]
    public class ExplicitPermissionController(
        CoverageDbContext dbContext,
        ILicenseGuard licenseGuard,
        MTokenInfo tokenInfo,
        IConfiguration configuration,
        IMDateTimeService dateTimeService)
        : MGenericController<ScopedEntity, CoverageDbContext>(dbContext, licenseGuard, tokenInfo, configuration, dateTimeService);

    [GenericCrudPermission(PermissionPrefix = "CustomPrefix")]
    public class PrefixPermissionController(
        CoverageDbContext dbContext,
        ILicenseGuard licenseGuard,
        MTokenInfo tokenInfo,
        IConfiguration configuration,
        IMDateTimeService dateTimeService)
        : MGenericController<ScopedEntity, CoverageDbContext>(dbContext, licenseGuard, tokenInfo, configuration, dateTimeService);

    public class NullErrorRuleController(
        CoverageDbContext dbContext,
        ILicenseGuard licenseGuard,
        MTokenInfo tokenInfo,
        IConfiguration configuration,
        IMDateTimeService dateTimeService)
        : MGenericController<ScopedEntity, CoverageDbContext>(dbContext, licenseGuard, tokenInfo, configuration, dateTimeService)
    {
        protected override Task<(bool Success, string? ErrorMessage)> ExecuteRulesAsync(
            CrudContext<ScopedEntity> context,
            HookPoint hookPoint,
            CancellationToken cancellationToken)
        {
            return Task.FromResult<(bool, string?)>((false, null));
        }
    }

    private readonly CoverageDbContext _dbContext;
    private readonly ILicenseGuard _licenseGuard = Substitute.For<ILicenseGuard>();
    private readonly IMDateTimeService _dateTimeService = Substitute.For<IMDateTimeService>();

    public MGenericControllerCoverageTests()
    {
        var options = new DbContextOptionsBuilder<CoverageDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _dbContext = new CoverageDbContext(options);
        _dateTimeService.UtcNow().Returns(new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));
        TenantContext.CurrentTenantId = null;
    }

    public void Dispose()
    {
        TenantContext.CurrentTenantId = null;
        _dbContext.Dispose();
    }

    private static IConfiguration BuildConfig(bool multiTenantEnabled = false, bool requireTenantClaim = true)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MultiTenantConfigs:Enabled"] = multiTenantEnabled.ToString().ToLowerInvariant(),
                ["MultiTenantConfigs:RequireTenantClaimForAuthenticatedUser"] = requireTenantClaim.ToString().ToLowerInvariant()
            })
            .Build();
    }

    private static void AttachHttpContext(
        ControllerBase controller,
        ClaimsPrincipal? user = null,
        IServiceProvider? services = null,
        bool clearServiceProvidersFeature = false)
    {
        var httpContext = new DefaultHttpContext();
        if (user != null)
        {
            httpContext.User = user;
        }

        if (services != null)
        {
            httpContext.RequestServices = services;
        }

        if (clearServiceProvidersFeature)
        {
            httpContext.Features.Set<IServiceProvidersFeature>(null);
        }

        controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
    }

    private async Task SeedUserWithPermissionsAsync(Guid userId, params string[] permissionNames)
    {
        var roleId = Guid.NewGuid();
        await _dbContext.Users.AddAsync(new MUser
        {
            EntityId = userId,
            UserName = $"user-{userId:N}",
            EmailAddress = $"user-{userId:N}@test.local",
            Name = "Test",
            Surname = "User",
            IsDeleted = false
        });
        await _dbContext.Roles.AddAsync(new MRole
        {
            EntityId = roleId,
            Name = "Admin",
            DisplayName = "Admin",
            NormalizedName = "ADMIN",
            IsDeleted = false
        });
        await _dbContext.UserRoles.AddAsync(new MUserRole
        {
            EntityId = Guid.NewGuid(),
            UserId = userId,
            RoleId = roleId,
            IsDeleted = false
        });

        foreach (var permissionName in permissionNames)
        {
            var permId = Guid.NewGuid();
            await _dbContext.Permissions.AddAsync(new MPermission
            {
                EntityId = permId,
                Name = permissionName,
                UiKey = permissionName,
                IsGranted = true,
                IsDeleted = false
            });
            await _dbContext.RolePermissions.AddAsync(new MRolePermission
            {
                EntityId = Guid.NewGuid(),
                RoleId = roleId,
                PermissionId = permId,
                IsDeleted = false
            });
        }

        await _dbContext.SaveChangesAsync();
    }

    [Fact]
    public async Task PlainEntity_And_ExplicitTenantEntity_ShouldBypassTenantFilterAndSetTenantId()
    {
        var tokenInfo = new MTokenInfo { MultiTenantEnabled = true };
        var config = BuildConfig(multiTenantEnabled: false);

        var plainController = new PlainController(_dbContext, _licenseGuard, tokenInfo, config, _dateTimeService);
        AttachHttpContext(plainController, services: Substitute.For<IServiceProvider>());

        var createPlain = await plainController.Create(new PlainEntity { Title = "Plain1" }, CancellationToken.None);
        createPlain.Should().BeOfType<OkObjectResult>();
        var listPlain = await plainController.Get();
        listPlain.Should().BeOfType<OkObjectResult>();

        var explicitController = new ExplicitTenantController(_dbContext, _licenseGuard, tokenInfo, config, _dateTimeService);
        AttachHttpContext(explicitController, services: Substitute.For<IServiceProvider>());

        var createExplicit = await explicitController.Create(new ExplicitTenantEntity { Title = "Exp1" }, CancellationToken.None);
        createExplicit.Should().BeOfType<OkObjectResult>();
        var listExplicit = await explicitController.Get();
        listExplicit.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task ScopedEntity_WithMultiTenantDisabled_ShouldSkipTenantChecks()
    {
        var tokenInfo = new MTokenInfo { MultiTenantEnabled = false };
        var config = BuildConfig(multiTenantEnabled: false);
        var controller = new SkipPermissionController(_dbContext, _licenseGuard, tokenInfo, config, _dateTimeService);
        AttachHttpContext(controller, services: Substitute.For<IServiceProvider>());

        var createResult = await controller.Create(new ScopedEntity { Name = "NoTenant" }, CancellationToken.None);
        createResult.Should().BeOfType<OkObjectResult>();

        var getResult = await controller.Get();
        getResult.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task ScopedEntity_WithMultiTenantEnabled_AndMissingTenantContext_ShouldThrowUnauthorized()
    {
        TenantContext.CurrentTenantId = null;
        var tokenInfo = new MTokenInfo { MultiTenantEnabled = true };
        var config = BuildConfig(multiTenantEnabled: true);
        var controller = new SkipPermissionController(_dbContext, _licenseGuard, tokenInfo, config, _dateTimeService);
        AttachHttpContext(controller, services: Substitute.For<IServiceProvider>());

        await FluentActions.Invoking(() => controller.Get())
            .Should().ThrowAsync<Muonroi.Mediator.Exceptions.MUnauthorizedException>();

        await FluentActions.Invoking(() => controller.Create(new ScopedEntity { Name = "A" }, CancellationToken.None))
            .Should().ThrowAsync<Muonroi.Mediator.Exceptions.MUnauthorizedException>();
    }

    [Fact]
    public async Task Create_And_Update_WithInvalidModelState_ShouldReturnBadRequest()
    {
        var controller = new SkipPermissionController(_dbContext, _licenseGuard, new MTokenInfo(), BuildConfig(), _dateTimeService);
        AttachHttpContext(controller, services: Substitute.For<IServiceProvider>());
        controller.ModelState.AddModelError("Name", "Required");

        var createResult = await controller.Create(new ScopedEntity(), CancellationToken.None);
        createResult.Should().BeOfType<BadRequestObjectResult>();

        var updateResult = await controller.Update(Guid.NewGuid(), new ScopedEntity(), CancellationToken.None);
        updateResult.Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task Update_And_Delete_NotFound_ShouldReturnNotFound()
    {
        var controller = new SkipPermissionController(_dbContext, _licenseGuard, new MTokenInfo(), BuildConfig(), _dateTimeService);
        AttachHttpContext(controller, services: Substitute.For<IServiceProvider>());

        var updateResult = await controller.Update(Guid.NewGuid(), new ScopedEntity { Name = "X" }, CancellationToken.None);
        updateResult.Should().BeOfType<NotFoundObjectResult>();

        var deleteResult = await controller.Delete(Guid.NewGuid(), CancellationToken.None);
        deleteResult.Should().BeOfType<NotFoundObjectResult>();
    }

    [Fact]
    public async Task Update_WithNullOptionalProperty_ShouldKeepExistingValue()
    {
        var id = Guid.NewGuid();
        await _dbContext.ScopedEntities.AddAsync(new ScopedEntity
        {
            EntityId = id,
            Name = "Initial",
            Description = "KeepMe"
        });
        await _dbContext.SaveChangesAsync();

        var controller = new SkipPermissionController(_dbContext, _licenseGuard, new MTokenInfo(), BuildConfig(), _dateTimeService);
        AttachHttpContext(controller, services: Substitute.For<IServiceProvider>());

        var result = await controller.Update(id, new ScopedEntity { Name = "Changed", Description = null }, CancellationToken.None);
        result.Should().BeOfType<OkObjectResult>();

        var saved = await _dbContext.ScopedEntities.FirstAsync(x => x.EntityId == id);
        saved.Name.Should().Be("Changed");
        saved.Description.Should().Be("KeepMe");
    }

    [Theory]
    [InlineData(ClaimTypes.NameIdentifier)]
    [InlineData(ClaimConstants.UserIdentifier)]
    [InlineData("sub")]
    [InlineData("user_id")]
    public async Task Create_ShouldResolveUserIdFromSupportedClaims(string claimType)
    {
        var userId = Guid.NewGuid();
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(claimType, userId.ToString())], "test"));
        var controller = new SkipPermissionController(_dbContext, _licenseGuard, new MTokenInfo(), BuildConfig(), _dateTimeService);
        AttachHttpContext(controller, user: user, services: Substitute.For<IServiceProvider>());

        var result = await controller.Create(new ScopedEntity { Name = "ByUser" }, CancellationToken.None);
        result.Should().BeOfType<OkObjectResult>();

        var response = (MResponse<ScopedEntity>)((OkObjectResult)result).Value!;
        response.Result!.CreatorUserId.Should().Be(userId);
        response.Result.LastModificationUserId.Should().Be(userId);
    }

    [Fact]
    public async Task Create_Update_Delete_WhenRulesFail_ShouldHandleCancelNullReasonValidationErrorsAndExceptions()
    {
        var serviceProvider = Substitute.For<IServiceProvider>();
        var controller = new SkipPermissionController(_dbContext, _licenseGuard, new MTokenInfo(), BuildConfig(), _dateTimeService);
        AttachHttpContext(controller, services: serviceProvider);

        // 1. CancelOperation = true with CancellationReason = null
        var cancelRule = Substitute.For<IRule<CrudContext<ScopedEntity>>>();
        cancelRule.HookPoint.Returns(HookPoint.BeforeRule);
        cancelRule.EvaluateAsync(Arg.Any<CrudContext<ScopedEntity>>(), Arg.Any<FactBag>(), Arg.Any<CancellationToken>())
            .Returns(RuleResult.Passed());
        cancelRule.When(x => x.ExecuteAsync(Arg.Any<CrudContext<ScopedEntity>>(), Arg.Any<CancellationToken>()))
            .Do(c => c.Arg<CrudContext<ScopedEntity>>().CancelOperation = true);

        var cancelOrchestrator = new RuleOrchestrator<CrudContext<ScopedEntity>>([cancelRule], []);
        serviceProvider.GetService(typeof(RuleOrchestrator<CrudContext<ScopedEntity>>))
            .Returns(cancelOrchestrator);

        var cancelResult = await controller.Create(new ScopedEntity { Name = "Cancel" }, CancellationToken.None);
        cancelResult.Should().BeOfType<BadRequestObjectResult>();

        // 2. ValidationErrors populated (fresh controller so _ruleOrchestrator cache is clean)
        var controller2 = new SkipPermissionController(_dbContext, _licenseGuard, new MTokenInfo(), BuildConfig(), _dateTimeService);
        var sp2 = Substitute.For<IServiceProvider>();
        AttachHttpContext(controller2, services: sp2);

        var validationRule = Substitute.For<IRule<CrudContext<ScopedEntity>>>();
        validationRule.HookPoint.Returns(HookPoint.BeforeRule);
        validationRule.EvaluateAsync(Arg.Any<CrudContext<ScopedEntity>>(), Arg.Any<FactBag>(), Arg.Any<CancellationToken>())
            .Returns(RuleResult.Passed());
        validationRule.When(x => x.ExecuteAsync(Arg.Any<CrudContext<ScopedEntity>>(), Arg.Any<CancellationToken>()))
            .Do(c => c.Arg<CrudContext<ScopedEntity>>().ValidationErrors.Add("Validation error 1"));

        var validationOrchestrator = new RuleOrchestrator<CrudContext<ScopedEntity>>([validationRule], []);
        sp2.GetService(typeof(RuleOrchestrator<CrudContext<ScopedEntity>>))
            .Returns(validationOrchestrator);

        var existingId = Guid.NewGuid();
        await _dbContext.ScopedEntities.AddAsync(new ScopedEntity { EntityId = existingId, Name = "Existing" });
        await _dbContext.SaveChangesAsync();

        var updateRuleFail = await controller2.Update(existingId, new ScopedEntity { Name = "Updated" }, CancellationToken.None);
        updateRuleFail.Should().BeOfType<BadRequestObjectResult>();

        var deleteRuleFail = await controller2.Delete(existingId, CancellationToken.None);
        deleteRuleFail.Should().BeOfType<BadRequestObjectResult>();

        // 3. Rule throws exception
        var controller3 = new SkipPermissionController(_dbContext, _licenseGuard, new MTokenInfo(), BuildConfig(), _dateTimeService);
        var sp3 = Substitute.For<IServiceProvider>();
        AttachHttpContext(controller3, services: sp3);

        var throwingRule = Substitute.For<IRule<CrudContext<ScopedEntity>>>();
        throwingRule.HookPoint.Returns(HookPoint.BeforeRule);
        throwingRule.EvaluateAsync(Arg.Any<CrudContext<ScopedEntity>>(), Arg.Any<FactBag>(), Arg.Any<CancellationToken>())
            .Returns<RuleResult>(_ => throw new InvalidOperationException("Boom"));

        var throwingOrchestrator = new RuleOrchestrator<CrudContext<ScopedEntity>>([throwingRule], []);
        sp3.GetService(typeof(RuleOrchestrator<CrudContext<ScopedEntity>>))
            .Returns(throwingOrchestrator);

        var throwResult = await controller3.Create(new ScopedEntity { Name = "Throw" }, CancellationToken.None);
        throwResult.Should().BeOfType<BadRequestObjectResult>();

        // 4. Override ExecuteRulesAsync returning (false, null) for Create, Update, Delete
        var nullErrorController = new NullErrorRuleController(_dbContext, _licenseGuard, new MTokenInfo(), BuildConfig(), _dateTimeService);
        AttachHttpContext(nullErrorController, services: Substitute.For<IServiceProvider>());

        (await nullErrorController.Create(new ScopedEntity { Name = "X" }, CancellationToken.None))
            .Should().BeOfType<BadRequestObjectResult>();
        (await nullErrorController.Update(existingId, new ScopedEntity { Name = "X" }, CancellationToken.None))
            .Should().BeOfType<BadRequestObjectResult>();
        (await nullErrorController.Delete(existingId, CancellationToken.None))
            .Should().BeOfType<BadRequestObjectResult>();
    }

    [Fact]
    public async Task Permissions_DbFallback_ShouldEnforceForAllCrudOperationsAndUnknownOperation()
    {
        var userId = Guid.NewGuid();
        await SeedUserWithPermissionsAsync(
            userId,
            "Scoped.View",
            "Scoped.Create",
            "Scoped.Update",
            "Scoped.Delete");

        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "test"));
        var controller = new DefaultPermissionController(_dbContext, _licenseGuard, new MTokenInfo(), BuildConfig(), _dateTimeService);
        AttachHttpContext(controller, user: user, services: Substitute.For<IServiceProvider>());

        var createResult = await controller.Create(new ScopedEntity { Name = "Allowed" }, CancellationToken.None);
        createResult.Should().BeOfType<OkObjectResult>();
        var createdId = ((MResponse<ScopedEntity>)((OkObjectResult)createResult).Value!).Result!.EntityId;

        (await controller.Get()).Should().BeOfType<OkObjectResult>();
        (await controller.GetById(createdId, CancellationToken.None)).Should().BeOfType<OkObjectResult>();
        (await controller.Update(createdId, new ScopedEntity { Name = "Updated" }, CancellationToken.None)).Should().BeOfType<OkObjectResult>();
        (await controller.Delete(createdId, CancellationToken.None)).Should().BeOfType<OkObjectResult>();

        // Unknown operation falls through switch `_ => null` -> prefix.Unknown -> false
        (await controller.InvokeCheckPermissionAsync("Unknown", CancellationToken.None)).Should().BeFalse();

        // Missing IServiceProvidersFeature -> services is null -> falls back to DB
        AttachHttpContext(controller, user: user, clearServiceProvidersFeature: true);
        (await controller.InvokeCheckPermissionAsync("View", CancellationToken.None)).Should().BeTrue();
    }

    [Fact]
    public async Task Permissions_DeniedForAllActions_WhenUserMissingOrLacksPermission()
    {
        var controller = new DefaultPermissionController(_dbContext, _licenseGuard, new MTokenInfo(), BuildConfig(), _dateTimeService);
        // No user ID claim -> CheckPermissionAsync returns false for every action
        AttachHttpContext(controller, user: new ClaimsPrincipal(new ClaimsIdentity()), services: Substitute.For<IServiceProvider>());

        (await controller.Get()).Should().BeOfType<ForbidResult>();
        (await controller.GetById(Guid.NewGuid(), CancellationToken.None)).Should().BeOfType<ForbidResult>();
        (await controller.Create(new ScopedEntity { Name = "A" }, CancellationToken.None)).Should().BeOfType<ForbidResult>();
        (await controller.Update(Guid.NewGuid(), new ScopedEntity { Name = "A" }, CancellationToken.None)).Should().BeOfType<ForbidResult>();
        (await controller.Delete(Guid.NewGuid(), CancellationToken.None)).Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public async Task Permissions_MultiTenantClaimValidation_ShouldForbidOnMismatchAndAllowOnMatch()
    {
        var userId = Guid.NewGuid();
        await SeedUserWithPermissionsAsync(userId, "Scoped.View");
        TenantContext.CurrentTenantId = "tenant-a";

        var tokenInfo = new MTokenInfo { MultiTenantEnabled = true };
        var config = BuildConfig(multiTenantEnabled: true, requireTenantClaim: true);
        var controller = new DefaultPermissionController(_dbContext, _licenseGuard, tokenInfo, config, _dateTimeService);

        // Mismatched tenant claim -> Forbid
        var wrongTenantUser = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimConstants.TenantId, "tenant-b")
        ], "test"));
        AttachHttpContext(controller, user: wrongTenantUser, services: Substitute.For<IServiceProvider>());
        (await controller.Get()).Should().BeOfType<ForbidResult>();

        // Matching tenant claim -> Ok
        var matchingTenantUser = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimConstants.TenantId, "tenant-a")
        ], "test"));
        AttachHttpContext(controller, user: matchingTenantUser, services: Substitute.For<IServiceProvider>());
        (await controller.Get()).Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task Permissions_ExplicitAndPrefixAttributes_WithCacheAndLegacyMigration_ShouldWork()
    {
        var userId = Guid.NewGuid();
        await SeedUserWithPermissionsAsync(userId, "Custom.Read", "Custom.Create", "Custom.Update", "Custom.Delete");

        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "test"));

        // 1. Cache executes factory lambda (covering GetOrSetAsync factory)
        var cache = Substitute.For<IMultiLevelCacheService>();
        cache.GetOrSetAsync(
                Arg.Any<string>(),
                Arg.Any<Func<Task<List<string>?>>>(),
                Arg.Any<int?>(),
                Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<Task<List<string>?>>>()());

        var sp = Substitute.For<IServiceProvider>();
        sp.GetService(typeof(IMultiLevelCacheService)).Returns(cache);

        var explicitController = new ExplicitPermissionController(_dbContext, _licenseGuard, new MTokenInfo(), BuildConfig(), _dateTimeService);
        AttachHttpContext(explicitController, user: user, services: sp);

        var createResult = await explicitController.Create(new ScopedEntity { Name = "Cached" }, CancellationToken.None);
        createResult.Should().BeOfType<OkObjectResult>();
        var id = ((MResponse<ScopedEntity>)((OkObjectResult)createResult).Value!).Result!.EntityId;
        (await explicitController.Get()).Should().BeOfType<OkObjectResult>();
        (await explicitController.Update(id, new ScopedEntity { Name = "Cached2" }, CancellationToken.None)).Should().BeOfType<OkObjectResult>();
        (await explicitController.Delete(id, CancellationToken.None)).Should().BeOfType<OkObjectResult>();

        // 2. Cache returns null -> falls back to legacy cache key and migrates
        var legacyCache = Substitute.For<IMultiLevelCacheService>();
        legacyCache.GetOrSetAsync(
                Arg.Any<string>(),
                Arg.Any<Func<Task<List<string>?>>>(),
                Arg.Any<int?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<List<string>?>(null));
        legacyCache.GetAsync<List<string>>(RbacCacheKeys.LegacyUserPermissions(userId), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<List<string>?>(["CustomPrefix.View"]));

        var spLegacy = Substitute.For<IServiceProvider>();
        spLegacy.GetService(typeof(IMultiLevelCacheService)).Returns(legacyCache);

        var prefixController = new PrefixPermissionController(_dbContext, _licenseGuard, new MTokenInfo(), BuildConfig(), _dateTimeService);
        AttachHttpContext(prefixController, user: user, services: spLegacy);

        (await prefixController.Get()).Should().BeOfType<OkObjectResult>();
        await legacyCache.Received().SetAsync(
            RbacCacheKeys.UserPermissionsByEntityId(userId),
            Arg.Any<List<string>>(),
            15,
            Arg.Any<CancellationToken>());

        // 3. Both primary and legacy cache return null -> Forbid
        var emptyCache = Substitute.For<IMultiLevelCacheService>();
        emptyCache.GetOrSetAsync(
                Arg.Any<string>(),
                Arg.Any<Func<Task<List<string>?>>>(),
                Arg.Any<int?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<List<string>?>(null));
        emptyCache.GetAsync<List<string>>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<List<string>?>(null));

        var spEmpty = Substitute.For<IServiceProvider>();
        spEmpty.GetService(typeof(IMultiLevelCacheService)).Returns(emptyCache);
        AttachHttpContext(prefixController, user: user, services: spEmpty);

        (await prefixController.Get()).Should().BeOfType<ForbidResult>();
    }
}
