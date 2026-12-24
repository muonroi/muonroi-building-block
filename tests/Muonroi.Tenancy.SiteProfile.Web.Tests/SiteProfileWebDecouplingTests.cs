using System.Reflection;

namespace Muonroi.Tenancy.SiteProfile.Web.Tests;

public sealed class SiteProfileWebDecouplingTests
{
    [Fact]
    public void SiteProfileWebAssembly_HasNoForbiddenPackageOrProjectReferences()
    {
        Assembly webAssembly = typeof(SiteProfileDapperExtensions).Assembly;
        string[] referencedNames = webAssembly
            .GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty)
            .ToArray();

        // No Dapper / Dapper.* assembly references
        referencedNames.Should().NotContain(
            name => name.Equals("Dapper", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Dapper.", StringComparison.OrdinalIgnoreCase),
            because: "Muonroi.Tenancy.SiteProfile.Web must not reference Dapper or Dapper.* packages");

        // No EF Core SQL Server provider reference
        referencedNames.Should().NotContain(
            name => name.Equals("Microsoft.EntityFrameworkCore.SqlServer", StringComparison.OrdinalIgnoreCase),
            because: "Muonroi.Tenancy.SiteProfile.Web must bind SQL Server via reflection without hard provider coupling");

        // No unused Muonroi.Caching.Abstractions reference
        referencedNames.Should().NotContain(
            name => name.Equals("Muonroi.Caching.Abstractions", StringComparison.OrdinalIgnoreCase),
            because: "Muonroi.Tenancy.SiteProfile.Web does not use Muonroi.Caching.Abstractions");

        // No full Muonroi.Mediator reference (only Muonroi.Mediator.Core is permitted)
        referencedNames.Should().NotContain(
            name => name.Equals("Muonroi.Mediator", StringComparison.OrdinalIgnoreCase),
            because: "Muonroi.Tenancy.SiteProfile.Web should depend on Muonroi.Mediator.Core, not full Muonroi.Mediator");

        // Sanity check: Muonroi.Mediator.Core is referenced for IRequest / IRequestHandler
        referencedNames.Should().Contain(
            name => name.Equals("Muonroi.Mediator.Core", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PureBclSqlContracts_AreDefinedInSiteProfileWebAssembly()
    {
        Assembly webAssembly = typeof(SiteProfileDapperExtensions).Assembly;

        typeof(ISiteConnectionStringProvider).Assembly.Should().BeSameAs(webAssembly);
        typeof(ISiteSqlExecutor).Assembly.Should().BeSameAs(webAssembly);
        typeof(ISiteSqlReadExecutor).Assembly.Should().BeSameAs(webAssembly);
        typeof(ISiteSqlExecutor).IsAssignableFrom(typeof(ISiteSqlReadExecutor)).Should().BeTrue();
    }
}
