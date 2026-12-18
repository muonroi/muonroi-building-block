using Microsoft.Extensions.Hosting;
using Muonroi.Mediator.Mediator.Interfaces;
using Muonroi.Tenancy.Abstractions;

namespace Muonroi.Tenancy.SiteProfile.Web.Tests;

public class SiteProfileDbContextExtensionsTests
{
    private sealed class DummySiteDbContext(DbContextOptions<DummySiteDbContext> options) : DbContext(options)
    {
    }

    private sealed record PingCommand(string Value) : IRequest<string>;

    private sealed class SiteAPingHandler : IRequestHandler<PingCommand, string>
    {
        public Task<string> Handle(PingCommand request, CancellationToken cancellationToken)
            => Task.FromResult($"SiteA:{request.Value}");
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
    // AddSiteDbInfrastructure
    // -----------------------------------------------------------------------

    [Fact]
    public void AddSiteDbInfrastructure_MissingTenantId_Throws()
    {
        var services = new ServiceCollection();
        var act = () => services.AddSiteDbInfrastructure(o =>
        {
            o.ConnectionString = _ => "Server=.;Database=Test;";
        });

        act.Should().Throw<MException>();
    }

    [Fact]
    public void AddSiteDbInfrastructure_MissingConnectionString_Throws()
    {
        var services = new ServiceCollection();
        var act = () => services.AddSiteDbInfrastructure(o =>
        {
            o.TenantId = _ => "tenant-1";
        });

        act.Should().Throw<MException>();
    }

    [Fact]
    public void AddSiteDbInfrastructure_RegistersTenantContextFactoryAndTransform()
    {
        var services = new ServiceCollection();
        services.AddSiteDbInfrastructure(o =>
        {
            o.TenantId = _ => "tenant-42";
            o.ConnectionString = _ => "encrypted-cs";
            o.ConnectionStringTransform = raw => $"decrypted:{raw}";
            o.ConfigureDbContext = (b, cs) => b.UseSqlServer(cs);
        });

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();

        var tenantCtx = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        tenantCtx.TenantId.Should().Be("tenant-42");
        tenantCtx.TenantId = "tenant-99";
        tenantCtx.TenantId.Should().Be("tenant-99");

        var connFactory = scope.ServiceProvider.GetRequiredService<ITenantConnectionStringFactory>();
        connFactory.GetConnectionString("tenant-42").Should().Be("encrypted-cs");

        var transform = scope.ServiceProvider.GetRequiredKeyedService<Func<string, string>>("SiteDbContext:ConnectionStringTransform");
        transform("encrypted-cs").Should().Be("decrypted:encrypted-cs");
    }

    // -----------------------------------------------------------------------
    // AddSiteDbContext (both overloads, with and without ConfigureDbContext/Transform)
    // -----------------------------------------------------------------------

    [Fact]
    public void AddSiteDbContext_WithTransformAndConfigureCallback_ResolvesGenericOptionsOnly()
    {
        string? observedCs = null;
        var services = new ServiceCollection();
        services.AddSiteDbInfrastructure(o =>
        {
            o.TenantId = _ => "t1";
            o.ConnectionString = _ => "RAW_CS";
            o.ConnectionStringTransform = raw => $"Server=.;Database={raw};";
            o.ConfigureDbContext = (builder, cs) =>
            {
                observedCs = cs;
                builder.UseSqlServer(cs);
            };
        });

        services.AddSiteDbContext<DummySiteDbContext>();

        // Non-generic DbContextOptions MUST NOT be registered
        services.Should().NotContain(d => d.ServiceType == typeof(DbContextOptions));

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        using var ctx = scope.ServiceProvider.GetRequiredService<DummySiteDbContext>();

        ctx.Should().NotBeNull();
        observedCs.Should().Be("Server=.;Database=RAW_CS;");
    }

    [Fact]
    public void AddSiteDbContext_WithConfigOverload_DefaultsToSqlServerWithoutTransform()
    {
        var services = new ServiceCollection();
        services.AddSiteDbInfrastructure(o =>
        {
            o.TenantId = _ => "t2";
            o.ConnectionString = _ => "Server=.;Database=DefaultSql;";
        });

        var config = new ConfigurationBuilder().Build();
        services.AddSiteDbContext<DummySiteDbContext>(config);

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        using var ctx = scope.ServiceProvider.GetRequiredService<DummySiteDbContext>();

        ctx.Should().NotBeNull();
        ctx.Database.ProviderName.Should().Contain("SqlServer");
    }

    // -----------------------------------------------------------------------
    // AddSiteMigrationRunner
    // -----------------------------------------------------------------------

    [Fact]
    public void AddSiteMigrationRunner_DefaultAndConfigured_RegistersOptionsAndHostedService()
    {
        var servicesDefault = new ServiceCollection();
        servicesDefault.AddSiteMigrationRunner();

        var defaultOpts = servicesDefault.BuildServiceProvider().GetRequiredService<SiteMigrationRunnerOptions>();
        defaultOpts.Strategy.Should().Be(MigrationStrategy.AutoMigrate);
        defaultOpts.MaxParallelism.Should().Be(0);
        defaultOpts.DbContextTypeProvider.Should().BeNull();
        servicesDefault.Should().Contain(d => d.ServiceType == typeof(IHostedService));

        var servicesConfigured = new ServiceCollection();
        Func<IReadOnlyList<Type>> provider = () => [typeof(DummySiteDbContext)];
        servicesConfigured.AddSiteMigrationRunner(o =>
        {
            o.Strategy = MigrationStrategy.ValidateOnly;
            o.MaxParallelism = 4;
            o.DbContextTypeProvider = provider;
        });

        var configuredOpts = servicesConfigured.BuildServiceProvider().GetRequiredService<SiteMigrationRunnerOptions>();
        configuredOpts.Strategy.Should().Be(MigrationStrategy.ValidateOnly);
        configuredOpts.MaxParallelism.Should().Be(4);
        configuredOpts.DbContextTypeProvider.Should().BeSameAs(provider);
    }

    // -----------------------------------------------------------------------
    // AddSiteCommandHandler
    // -----------------------------------------------------------------------

    [Fact]
    public async Task AddSiteCommandHandler_ResolvesKeyedHandlerForCurrentSite()
    {
        var services = new ServiceCollection();
        services.AddSingleton(MockResolver("SiteA"));
        services.AddKeyedScoped<IRequestHandler<PingCommand, string>, SiteAPingHandler>("SiteA");
        services.AddSiteCommandHandler<PingCommand, string>();

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();

        var handler = scope.ServiceProvider.GetRequiredService<IRequestHandler<PingCommand, string>>();
        string resp = await handler.Handle(new PingCommand("hello"), CancellationToken.None);

        resp.Should().Be("SiteA:hello");
    }
}
