namespace Muonroi.Tenancy.SiteProfile.Web.Tests;

public class SiteProfileDapperExtensionsTests
{
    private sealed class CustomColumnMap : ISiteColumnMap
    {
        public string Column(string propertyName) => propertyName == "Code" ? "CUSTOM_CODE" : propertyName;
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
    // AddSiteDapperInfrastructure validation & ISiteConnectionStringProvider
    // -----------------------------------------------------------------------

    [Fact]
    public void AddSiteDapperInfrastructure_MissingWriteConnectionString_Throws()
    {
        var services = new ServiceCollection();
        var act = () => services.AddSiteDapperInfrastructure(_ => { });
        act.Should().Throw<MException>();
    }

    [Fact]
    public void AddSiteDapperInfrastructure_ConnectionStringProvider_HandlesWriteReadFallbackAndTransform()
    {
        var services = new ServiceCollection();
        services.AddSiteDapperInfrastructure(o =>
        {
            o.WriteConnectionString = _ => "WRITE_RAW";
            o.ReadConnectionString = _ => "READ_RAW";
            o.ConnectionStringTransform = cs => $"XFORM({cs})";
        });

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        var provider = scope.ServiceProvider.GetRequiredService<ISiteConnectionStringProvider>();

        provider.GetConnectionString("Primary", readOnly: false).Should().Be("XFORM(WRITE_RAW)");
        provider.GetConnectionString("Primary", readOnly: true).Should().Be("XFORM(READ_RAW)");
        provider.GetConnectionString("SiteReadReplica", readOnly: false).Should().Be("XFORM(READ_RAW)");
        provider.GetConnectionString("", readOnly: false).Should().Be("XFORM(WRITE_RAW)");

        var transform = sp.GetRequiredKeyedService<Func<string, string>>("SiteDapper:ConnectionStringTransform");
        transform("ABC").Should().Be("XFORM(ABC)");
    }

    [Fact]
    public void AddSiteDapperInfrastructure_ConnectionStringProvider_FallsBackToWriteWhenReadNullOrUnset()
    {
        var services = new ServiceCollection();
        services.AddSiteDapperInfrastructure(o =>
        {
            o.WriteConnectionString = _ => "WRITE_ONLY";
            o.ReadConnectionString = null;
            o.ConnectionStringTransform = null;
        });

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        var provider = scope.ServiceProvider.GetRequiredService<ISiteConnectionStringProvider>();

        provider.GetConnectionString("ReadConn", readOnly: true).Should().Be("WRITE_ONLY");
        sp.GetKeyedService<Func<string, string>>("SiteDapper:ConnectionStringTransform").Should().BeNull();
    }

    // -----------------------------------------------------------------------
    // ISiteSqlExecutor & ISiteSqlReadExecutor resolution paths
    // -----------------------------------------------------------------------

    [Fact]
    public void AddSiteDapperInfrastructure_ResolvesKeyedSqlExecutors_WithSiteAndDefaultFallbacks()
    {
        var siteWrite = Mock.Of<ISiteSqlExecutor>();
        var defaultWrite = Mock.Of<ISiteSqlExecutor>();
        var siteRead = Mock.Of<ISiteSqlReadExecutor>();
        var defaultRead = Mock.Of<ISiteSqlReadExecutor>();

        // 1. Exact site match
        var services1 = new ServiceCollection();
        services1.AddSingleton(MockResolver("TCI"));
        services1.AddSiteDapperInfrastructure(o => o.WriteConnectionString = _ => "cs");
        services1.AddKeyedScoped<ISiteSqlExecutor>("TCI", (_, _) => siteWrite);
        services1.AddKeyedScoped<ISiteSqlReadExecutor>("TCI", (_, _) => siteRead);

        using (var sp = services1.BuildServiceProvider())
        using (var scope = sp.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<ISiteSqlExecutor>().Should().BeSameAs(siteWrite);
            scope.ServiceProvider.GetRequiredService<ISiteSqlReadExecutor>().Should().BeSameAs(siteRead);
        }

        // 2. Fallback to "default" key
        var services2 = new ServiceCollection();
        services2.AddSingleton(MockResolver("OTHER"));
        services2.AddSiteDapperInfrastructure(o => o.WriteConnectionString = _ => "cs");
        services2.AddKeyedScoped<ISiteSqlExecutor>("default", (_, _) => defaultWrite);
        services2.AddKeyedScoped<ISiteSqlReadExecutor>("default", (_, _) => defaultRead);

        using (var sp = services2.BuildServiceProvider())
        using (var scope = sp.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<ISiteSqlExecutor>().Should().BeSameAs(defaultWrite);
            scope.ServiceProvider.GetRequiredService<ISiteSqlReadExecutor>().Should().BeSameAs(defaultRead);
        }

        // 3. ISiteSqlReadExecutor falls back to write ISiteSqlExecutor implementing ISiteSqlReadExecutor (exact site & default)
        var dualExecutor = Mock.Of<ISiteSqlReadExecutor>();
        var services3 = new ServiceCollection();
        services3.AddSingleton(MockResolver("DUAL"));
        services3.AddSiteDapperInfrastructure(o => o.WriteConnectionString = _ => "cs");
        services3.AddKeyedScoped<ISiteSqlExecutor>("DUAL", (_, _) => dualExecutor);

        using (var sp = services3.BuildServiceProvider())
        using (var scope = sp.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<ISiteSqlReadExecutor>().Should().BeSameAs(dualExecutor);
        }

        var services4 = new ServiceCollection();
        services4.AddSingleton(MockResolver("UNREG"));
        services4.AddSiteDapperInfrastructure(o => o.WriteConnectionString = _ => "cs");
        services4.AddKeyedScoped<ISiteSqlExecutor>("default", (_, _) => dualExecutor);

        using (var sp = services4.BuildServiceProvider())
        using (var scope = sp.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<ISiteSqlReadExecutor>().Should().BeSameAs(dualExecutor);
        }
    }

    [Fact]
    public void AddSiteDapperInfrastructure_ResolvesUsingSiteProfileScope_WhenActive()
    {
        var scopedProfile = new Mock<ISiteProfile>();
        scopedProfile.Setup(p => p.SiteId).Returns("SCOPED_SITE");

        var scopedWrite = Mock.Of<ISiteSqlExecutor>();
        var scopedRead = Mock.Of<ISiteSqlReadExecutor>();

        var services = new ServiceCollection();
        services.AddSiteDapperInfrastructure(o => o.WriteConnectionString = _ => "cs");
        services.AddKeyedScoped<ISiteSqlExecutor>("SCOPED_SITE", (_, _) => scopedWrite);
        services.AddKeyedScoped<ISiteSqlReadExecutor>("SCOPED_SITE", (_, _) => scopedRead);

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        using var profileScope = SiteProfileScope.ForSite(scopedProfile.Object);

        scope.ServiceProvider.GetRequiredService<ISiteSqlExecutor>().Should().BeSameAs(scopedWrite);
        scope.ServiceProvider.GetRequiredService<ISiteSqlReadExecutor>().Should().BeSameAs(scopedRead);
    }

    [Fact]
    public void AddSiteDapperInfrastructure_MissingRegistrations_ThrowsMException()
    {
        // Neither ISiteSqlExecutor nor ISiteSqlReadExecutor registered
        var services1 = new ServiceCollection();
        services1.AddSingleton(MockResolver("NONE"));
        services1.AddSiteDapperInfrastructure(o => o.WriteConnectionString = _ => "cs");

        using (var sp = services1.BuildServiceProvider())
        using (var scope = sp.CreateScope())
        {
            var actWrite = () => scope.ServiceProvider.GetRequiredService<ISiteSqlExecutor>();
            var actRead = () => scope.ServiceProvider.GetRequiredService<ISiteSqlReadExecutor>();
            actWrite.Should().Throw<MException>();
            actRead.Should().Throw<MException>();
        }

        // Write ISiteSqlExecutor exists but does NOT implement ISiteSqlReadExecutor
        var services2 = new ServiceCollection();
        services2.AddSingleton(MockResolver("WRITE_ONLY_SITE"));
        services2.AddSiteDapperInfrastructure(o => o.WriteConnectionString = _ => "cs");
        services2.AddKeyedScoped<ISiteSqlExecutor>("WRITE_ONLY_SITE", (_, _) => Mock.Of<ISiteSqlExecutor>());

        using (var sp = services2.BuildServiceProvider())
        using (var scope = sp.CreateScope())
        {
            var actRead = () => scope.ServiceProvider.GetRequiredService<ISiteSqlReadExecutor>();
            actRead.Should().Throw<MException>();
        }
    }

    // -----------------------------------------------------------------------
    // AddSiteSqlBuilder
    // -----------------------------------------------------------------------

    [Fact]
    public void AddSiteSqlBuilder_RegistersDefaultAndSiteResolvedColumnMapAndBuilder()
    {
        var services = new ServiceCollection();
        services.AddSingleton(MockResolver("CUSTOM"));
        services.AddKeyedSingleton<ISiteColumnMap, CustomColumnMap>("CUSTOM");
        services.AddSiteSqlBuilder();

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();

        var builder = scope.ServiceProvider.GetRequiredService<SiteSqlBuilder>();
        builder.Col("Code").Should().Be("CUSTOM_CODE");

        // Verify "default" keyed service is DefaultSiteColumnMap
        var defaultMap = sp.GetRequiredKeyedService<ISiteColumnMap>("default");
        defaultMap.Should().BeOfType<DefaultSiteColumnMap>();
        defaultMap.Column("BookingNo").Should().Be("BOOKING_NO");
    }
}
