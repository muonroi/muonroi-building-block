using Dapper.Extensions;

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
    // AddSiteDapperInfrastructure validation & IConnectionStringProvider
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
        var provider = scope.ServiceProvider.GetRequiredService<IConnectionStringProvider>();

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
        var provider = scope.ServiceProvider.GetRequiredService<IConnectionStringProvider>();

        provider.GetConnectionString("ReadConn", readOnly: true).Should().Be("WRITE_ONLY");
        sp.GetKeyedService<Func<string, string>>("SiteDapper:ConnectionStringTransform").Should().BeNull();
    }

    // -----------------------------------------------------------------------
    // IDapper & IDapperRead resolution paths
    // -----------------------------------------------------------------------

    [Fact]
    public void AddSiteDapperInfrastructure_ResolvesKeyedDapperAndDapperRead_WithSiteAndDefaultFallbacks()
    {
        var siteWrite = Mock.Of<IDapper>();
        var defaultWrite = Mock.Of<IDapper>();
        var siteRead = Mock.Of<IDapperRead>();
        var defaultRead = Mock.Of<IDapperRead>();

        // 1. Exact site match
        var services1 = new ServiceCollection();
        services1.AddSingleton(MockResolver("TCI"));
        services1.AddSiteDapperInfrastructure(o => o.WriteConnectionString = _ => "cs");
        services1.AddKeyedScoped<IDapper>("TCI", (_, _) => siteWrite);
        services1.AddKeyedScoped<IDapperRead>("TCI", (_, _) => siteRead);

        using (var sp = services1.BuildServiceProvider())
        using (var scope = sp.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<IDapper>().Should().BeSameAs(siteWrite);
            scope.ServiceProvider.GetRequiredService<IDapperRead>().Should().BeSameAs(siteRead);
        }

        // 2. Fallback to "default" key
        var services2 = new ServiceCollection();
        services2.AddSingleton(MockResolver("OTHER"));
        services2.AddSiteDapperInfrastructure(o => o.WriteConnectionString = _ => "cs");
        services2.AddKeyedScoped<IDapper>("default", (_, _) => defaultWrite);
        services2.AddKeyedScoped<IDapperRead>("default", (_, _) => defaultRead);

        using (var sp = services2.BuildServiceProvider())
        using (var scope = sp.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<IDapper>().Should().BeSameAs(defaultWrite);
            scope.ServiceProvider.GetRequiredService<IDapperRead>().Should().BeSameAs(defaultRead);
        }

        // 3. IDapperRead falls back to write IDapper implementing IDapperRead (exact site & default)
        var dualDapper = Mock.Of<IDapperRead>();
        var services3 = new ServiceCollection();
        services3.AddSingleton(MockResolver("DUAL"));
        services3.AddSiteDapperInfrastructure(o => o.WriteConnectionString = _ => "cs");
        services3.AddKeyedScoped<IDapper>("DUAL", (_, _) => dualDapper);

        using (var sp = services3.BuildServiceProvider())
        using (var scope = sp.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<IDapperRead>().Should().BeSameAs(dualDapper);
        }

        var services4 = new ServiceCollection();
        services4.AddSingleton(MockResolver("UNREG"));
        services4.AddSiteDapperInfrastructure(o => o.WriteConnectionString = _ => "cs");
        services4.AddKeyedScoped<IDapper>("default", (_, _) => dualDapper);

        using (var sp = services4.BuildServiceProvider())
        using (var scope = sp.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<IDapperRead>().Should().BeSameAs(dualDapper);
        }
    }

    [Fact]
    public void AddSiteDapperInfrastructure_ResolvesUsingSiteProfileScope_WhenActive()
    {
        var scopedProfile = new Mock<ISiteProfile>();
        scopedProfile.Setup(p => p.SiteId).Returns("SCOPED_SITE");

        var scopedWrite = Mock.Of<IDapper>();
        var scopedRead = Mock.Of<IDapperRead>();

        var services = new ServiceCollection();
        services.AddSiteDapperInfrastructure(o => o.WriteConnectionString = _ => "cs");
        services.AddKeyedScoped<IDapper>("SCOPED_SITE", (_, _) => scopedWrite);
        services.AddKeyedScoped<IDapperRead>("SCOPED_SITE", (_, _) => scopedRead);

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        using var profileScope = SiteProfileScope.ForSite(scopedProfile.Object);

        scope.ServiceProvider.GetRequiredService<IDapper>().Should().BeSameAs(scopedWrite);
        scope.ServiceProvider.GetRequiredService<IDapperRead>().Should().BeSameAs(scopedRead);
    }

    [Fact]
    public void AddSiteDapperInfrastructure_MissingRegistrations_ThrowsMException()
    {
        // Neither IDapper nor IDapperRead registered
        var services1 = new ServiceCollection();
        services1.AddSingleton(MockResolver("NONE"));
        services1.AddSiteDapperInfrastructure(o => o.WriteConnectionString = _ => "cs");

        using (var sp = services1.BuildServiceProvider())
        using (var scope = sp.CreateScope())
        {
            var actWrite = () => scope.ServiceProvider.GetRequiredService<IDapper>();
            var actRead = () => scope.ServiceProvider.GetRequiredService<IDapperRead>();
            actWrite.Should().Throw<MException>();
            actRead.Should().Throw<MException>();
        }

        // Write IDapper exists but does NOT implement IDapperRead
        var services2 = new ServiceCollection();
        services2.AddSingleton(MockResolver("WRITE_ONLY_SITE"));
        services2.AddSiteDapperInfrastructure(o => o.WriteConnectionString = _ => "cs");
        services2.AddKeyedScoped<IDapper>("WRITE_ONLY_SITE", (_, _) => Mock.Of<IDapper>());

        using (var sp = services2.BuildServiceProvider())
        using (var scope = sp.CreateScope())
        {
            var actRead = () => scope.ServiceProvider.GetRequiredService<IDapperRead>();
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
