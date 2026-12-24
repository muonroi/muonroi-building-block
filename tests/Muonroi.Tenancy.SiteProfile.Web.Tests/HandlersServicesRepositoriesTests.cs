using Muonroi.Core.Abstractions.Interfaces;
using Muonroi.Core.Abstractions.Response;
using Muonroi.Core.Abstractions.SeedWorks;
using Muonroi.Data.Abstractions.Repositories;
using Muonroi.Data.Abstractions.UnitOfWork;
using Muonroi.Data.EntityFrameworkCore.Entity;
using Muonroi.Governance.License;
using Muonroi.Mediator.Mediator.Interfaces;
using Muonroi.Tenancy.SiteProfile.Web.Handlers;
using Muonroi.Tenancy.SiteProfile.Web.Repositories;
using Muonroi.Tenancy.SiteProfile.Web.Services;

namespace Muonroi.Tenancy.SiteProfile.Web.Tests;

public class HandlersServicesRepositoriesTests
{
    // -----------------------------------------------------------------------
    // Test helpers
    // -----------------------------------------------------------------------

    private sealed record TestCommand(string Name) : IRequest<string>;

    private sealed class DefaultValidationCommandHandler(
        ISiteProfileResolver resolver,
        ISiteConfiguration config)
        : MSiteCommandHandler<TestCommand, string>(resolver, config)
    {
        protected override Task<string> ExecuteAsync(TestCommand request, CancellationToken cancellationToken)
        {
            string siteId = SiteResolver.Current.SiteId;
            string suffix = SiteConfig.GetValue("Suffix", "default");
            return Task.FromResult($"{siteId}:{request.Name}:{suffix}");
        }
    }

    private sealed class FailingValidationCommandHandler(
        ISiteProfileResolver resolver,
        ISiteConfiguration config)
        : MSiteCommandHandler<TestCommand, string>(resolver, config)
    {
        public bool ExecuteCalled { get; private set; }

        protected override Task<ValidationResult> ValidateAsync(TestCommand request, CancellationToken cancellationToken)
            => Task.FromResult(ValidationResult.Failure("Invalid command"));

        protected override Task<string> ExecuteAsync(TestCommand request, CancellationToken cancellationToken)
        {
            ExecuteCalled = true;
            return Task.FromResult("never");
        }
    }

    public sealed class TestEntity : MEntity
    {
        public string Label { get; set; } = string.Empty;
    }

    public sealed class TestSiteMDbContext(DbContextOptions<TestSiteMDbContext> options) : MDbContext(options)
    {
    }

    private sealed class TestSiteRepository(
        TestSiteMDbContext siteContext,
        ISiteProfileResolver siteResolver,
        IAuthenticateInfoContext authContext,
        ILicenseGuard licenseGuard,
        IMDateTimeService dateTimeService,
        IMLog<MSiteRepository<TestSiteMDbContext, TestEntity>>? logger = null)
        : MSiteRepository<TestSiteMDbContext, TestEntity>(siteContext, siteResolver, authContext, licenseGuard, dateTimeService, logger)
    {
        public TestSiteMDbContext ExposedContext => SiteContext;
        public ISiteProfileResolver ExposedResolver => SiteResolver;
    }

    private sealed class DefaultSiteService(
        TestSiteMDbContext writeContext,
        IMSiteRepository<TestSiteMDbContext, TestEntity> repository,
        ISiteSqlExecutor readContext,
        ISiteProfileResolver siteResolver)
        : MSiteService<TestSiteMDbContext, TestEntity>(writeContext, repository, readContext, siteResolver)
    {
        public TestSiteMDbContext ExposedWriteContext => WriteContext;
        public ISiteSqlExecutor ExposedReadContext => ReadContext;
        public ISiteProfileResolver ExposedSiteResolver => SiteResolver;
        public IMSiteRepository<TestSiteMDbContext, TestEntity> ExposedRepository => Repository;
    }

    private sealed class CustomMappingSiteService(
        TestSiteMDbContext writeContext,
        IMSiteRepository<TestSiteMDbContext, TestEntity> repository,
        ISiteSqlExecutor readContext,
        ISiteProfileResolver siteResolver)
        : MSiteService<TestSiteMDbContext, TestEntity>(writeContext, repository, readContext, siteResolver)
    {
        protected override TestEntity MapCreate(TestEntity entity)
        {
            entity.Label = $"created:{entity.Label}";
            return entity;
        }

        protected override TestEntity MapUpdate(TestEntity entity)
        {
            entity.Label = $"updated:{entity.Label}";
            return entity;
        }
    }

    private static TestSiteMDbContext CreateContext()
    {
        var opts = new DbContextOptionsBuilder<TestSiteMDbContext>()
            .UseSqlServer("Server=.;Database=Dummy;")
            .Options;
        return new TestSiteMDbContext(opts);
    }

    private static ISiteProfileResolver MockResolver(string siteId)
    {
        var profile = new Mock<ISiteProfile>();
        profile.Setup(p => p.SiteId).Returns(siteId);
        var resolver = new Mock<ISiteProfileResolver>();
        resolver.Setup(r => r.Current).Returns(profile.Object);
        return resolver.Object;
    }

    // -----------------------------------------------------------------------
    // ValidationResult & MSiteCommandHandler
    // -----------------------------------------------------------------------

    [Fact]
    public void ValidationResult_SuccessAndFailure_ExposeExpectedValues()
    {
        ValidationResult.Success.IsValid.Should().BeTrue();
        ValidationResult.Success.Error.Should().BeNull();

        var fail = ValidationResult.Failure("broken");
        fail.IsValid.Should().BeFalse();
        fail.Error.Should().Be("broken");
    }

    [Fact]
    public void MSiteCommandHandler_NullConstructorArgs_ThrowMArgumentException()
    {
        var resolver = MockResolver("TCI");
        var siteConfig = Mock.Of<ISiteConfiguration>();

        var act1 = () => new DefaultValidationCommandHandler(null!, siteConfig);
        var act2 = () => new DefaultValidationCommandHandler(resolver, null!);

        act1.Should().Throw<MArgumentException>();
        act2.Should().Throw<MArgumentException>();
    }

    [Fact]
    public async Task MSiteCommandHandler_Handle_DefaultValidationPassesAndExecutes()
    {
        var resolver = MockResolver("TCI");
        var siteConfigMock = new Mock<ISiteConfiguration>();
        siteConfigMock.Setup(c => c.GetValue("Suffix", "default")).Returns("v2");

        var handler = new DefaultValidationCommandHandler(resolver, siteConfigMock.Object);

        string result = await handler.Handle(new TestCommand("order"), CancellationToken.None);

        result.Should().Be("TCI:order:v2");
    }

    [Fact]
    public async Task MSiteCommandHandler_Handle_FailedValidationThrowsAndSkipsExecute()
    {
        var handler = new FailingValidationCommandHandler(MockResolver("TCI"), Mock.Of<ISiteConfiguration>());

        Func<Task> act = () => handler.Handle(new TestCommand("bad"), CancellationToken.None);

        await act.Should().ThrowAsync<MException>()
            .WithMessage("*Validation failed: Invalid command*");
        handler.ExecuteCalled.Should().BeFalse();
    }

    // -----------------------------------------------------------------------
    // MSiteRepository
    // -----------------------------------------------------------------------

    [Fact]
    public void MSiteRepository_ExposesContextAndResolver_AndGuardsNulls()
    {
        using var ctx = CreateContext();
        var resolver = MockResolver("TCI");
        var auth = Mock.Of<IAuthenticateInfoContext>();
        var license = Mock.Of<ILicenseGuard>();
        var dt = Mock.Of<IMDateTimeService>();

        var repo = new TestSiteRepository(ctx, resolver, auth, license, dt);
        repo.ExposedContext.Should().BeSameAs(ctx);
        repo.ExposedResolver.Should().BeSameAs(resolver);

        var actNullResolver = () => new TestSiteRepository(ctx, null!, auth, license, dt);
        actNullResolver.Should().Throw<MArgumentException>();
    }

    // -----------------------------------------------------------------------
    // MSiteService
    // -----------------------------------------------------------------------

    [Fact]
    public void MSiteService_NullConstructorArgs_ThrowMArgumentException()
    {
        using var ctx = CreateContext();
        var repo = Mock.Of<IMSiteRepository<TestSiteMDbContext, TestEntity>>();
        var sqlExecutor = Mock.Of<ISiteSqlExecutor>();
        var resolver = MockResolver("TCI");

        ((Action)(() => new DefaultSiteService(null!, repo, sqlExecutor, resolver))).Should().Throw<MArgumentException>();
        ((Action)(() => new DefaultSiteService(ctx, null!, sqlExecutor, resolver))).Should().Throw<MArgumentException>();
        ((Action)(() => new DefaultSiteService(ctx, repo, null!, resolver))).Should().Throw<MArgumentException>();
        ((Action)(() => new DefaultSiteService(ctx, repo, sqlExecutor, null!))).Should().Throw<MArgumentException>();
    }

    [Fact]
    public async Task MSiteService_CrudAndTransaction_DelegateProperlyAndInvokeMappingHooks()
    {
        using var ctx = CreateContext();
        var uowMock = new Mock<IMUnitOfWork>();
        uowMock.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var repoMock = new Mock<IMSiteRepository<TestSiteMDbContext, TestEntity>>();
        repoMock.Setup(r => r.UnitOfWork).Returns(uowMock.Object);
        repoMock.Setup(r => r.Add(It.IsAny<TestEntity>())).Returns((TestEntity e) => e);
        repoMock.Setup(r => r.UpdateAsync(It.IsAny<TestEntity>())).ReturnsAsync(1);
        repoMock.Setup(r => r.DeleteAsync(It.IsAny<TestEntity>())).ReturnsAsync(true);
        repoMock.Setup(r => r.ExecuteTransactionAsync(It.IsAny<Func<Task<MVoidMethodResult>>>()))
            .Returns((Func<Task<MVoidMethodResult>> fn) => fn());

        var sqlExecutor = Mock.Of<ISiteSqlExecutor>();
        var resolver = MockResolver("TCI");

        // 1. Default service (default MapCreate / MapUpdate)
        var defaultSvc = new DefaultSiteService(ctx, repoMock.Object, sqlExecutor, resolver);
        defaultSvc.ExposedWriteContext.Should().BeSameAs(ctx);
        defaultSvc.ExposedReadContext.Should().BeSameAs(sqlExecutor);
        defaultSvc.ExposedSiteResolver.Should().BeSameAs(resolver);
        defaultSvc.ExposedRepository.Should().BeSameAs(repoMock.Object);

        var e1 = new TestEntity { Label = "raw" };
        var created1 = await defaultSvc.CreateAsync(e1);
        created1.Label.Should().Be("raw");
        uowMock.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);

        (await defaultSvc.UpdateAsync(e1)).Should().Be(1);
        (await defaultSvc.DeleteAsync(e1)).Should().BeTrue();

        bool txExecuted = false;
        await defaultSvc.ExecuteTransactionAsync(() =>
        {
            txExecuted = true;
            return Task.FromResult(new MVoidMethodResult());
        });
        txExecuted.Should().BeTrue();

        // 2. Custom mapping service
        var customSvc = new CustomMappingSiteService(ctx, repoMock.Object, sqlExecutor, resolver);
        var e2 = new TestEntity { Label = "item" };
        var created2 = await customSvc.CreateAsync(e2);
        created2.Label.Should().Be("created:item");

        await customSvc.UpdateAsync(e2);
        e2.Label.Should().Be("updated:created:item");

        // 3. Null argument guards
        await ((Func<Task>)(() => defaultSvc.CreateAsync(null!))).Should().ThrowAsync<MArgumentException>();
        await ((Func<Task>)(() => defaultSvc.UpdateAsync(null!))).Should().ThrowAsync<MArgumentException>();
        await ((Func<Task>)(() => defaultSvc.DeleteAsync(null!))).Should().ThrowAsync<MArgumentException>();
        await ((Func<Task>)(() => defaultSvc.ExecuteTransactionAsync(null!))).Should().ThrowAsync<MArgumentException>();
    }
}
