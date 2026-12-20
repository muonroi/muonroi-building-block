using Microsoft.Extensions.Primitives;
using LegacyDefaultConnectionStringFactory = Muonroi.Tenancy.Core.Legacy.DefaultTenantConnectionStringFactory;
using LegacyDefaultTenantIdResolver = Muonroi.Tenancy.Core.Legacy.DefaultTenantIdResolver;
using LegacyMappingConnectionStringFactory = Muonroi.Tenancy.Core.Legacy.MappingTenantConnectionStringFactory;
using LegacyOptions = Muonroi.Tenancy.Core.Legacy.TenantConnectionStringsOptions;
using LegacyTenantContext = Muonroi.Tenancy.Core.Legacy.TenantContext;

namespace Muonroi.Tenancy.Core.Tests;

public class LegacyTenancyTests
{
    [Fact]
    public void LegacyTenantConnectionStringsOptions_Defaults_And_Assignment()
    {
        LegacyOptions options = new();
        LegacyOptions.SectionName.Should().Be("TenantConnectionStrings");
        options.ConnectionStrings.Should().NotBeNull().And.BeEmpty();

        options.ConnectionStrings["t1"] = "Server=db1;";
        options.ConnectionStrings["t1"].Should().Be("Server=db1;");
    }

    [Fact]
    public void LegacyDefaultTenantConnectionStringFactory_Returns_Shared_ConnectionString()
    {
        LegacyDefaultConnectionStringFactory factory = new("Server=shared;");

        factory.GetConnectionString("tenant-1").Should().Be("Server=shared;");
        factory.GetConnectionString(null).Should().Be("Server=shared;");
    }

    [Fact]
    public void LegacyMappingTenantConnectionStringFactory_Resolves_Mapped_And_Fallback()
    {
        LegacyOptions options = new()
        {
            ConnectionStrings = new Dictionary<string, string>
            {
                ["t1"] = "cs-t1"
            }
        };
        LegacyMappingConnectionStringFactory factory = new(Options.Create(options), "cs-default");

        factory.GetConnectionString("t1").Should().Be("cs-t1");
        factory.GetConnectionString("unknown").Should().Be("cs-default");
        factory.GetConnectionString(null).Should().Be("cs-default");
        factory.GetConnectionString("   ").Should().Be("cs-default");
    }

    [Fact]
    public void LegacyMappingTenantConnectionStringFactory_Handles_Null_Dictionary()
    {
        LegacyOptions options = new() { ConnectionStrings = null! };
        LegacyMappingConnectionStringFactory factory = new(Options.Create(options), "cs-default");

        factory.GetConnectionString("t1").Should().Be("cs-default");
    }

    [Fact]
    public async Task LegacyTenantContext_Reads_Writes_And_Delegates_AllowCrossTenantAccess()
    {
        LegacyTenantContext.CurrentTenantId = null;
        TenantContext.AllowCrossTenantAccess = false;

        LegacyTenantContext context = new();
        context.TenantId.Should().BeNull();

        context.TenantId = "legacy-tenant";
        context.TenantId.Should().Be("legacy-tenant");
        LegacyTenantContext.CurrentTenantId.Should().Be("legacy-tenant");

        LegacyTenantContext.CurrentTenantId = "legacy-static";
        context.TenantId.Should().Be("legacy-static");

        LegacyTenantContext.AllowCrossTenantAccess = true;
        LegacyTenantContext.AllowCrossTenantAccess.Should().BeTrue();
        TenantContext.AllowCrossTenantAccess.Should().BeTrue();

        string? childTenant = await Task.Run(() =>
        {
            LegacyTenantContext.CurrentTenantId = "child-legacy";
            return LegacyTenantContext.CurrentTenantId;
        });
        childTenant.Should().Be("child-legacy");
        LegacyTenantContext.CurrentTenantId.Should().Be("legacy-static");

        LegacyTenantContext.AllowCrossTenantAccess = false;
        LegacyTenantContext.CurrentTenantId = null;
    }

    [Fact]
    public async Task LegacyResolver_Returns_Claim_Trimmed()
    {
        DefaultHttpContext context = new()
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimConstants.TenantId, "  claim-t  ")]))
        };
        LegacyDefaultTenantIdResolver resolver = new();

        (await resolver.ResolveTenantIdAsync(context)).Should().Be("claim-t");
    }

    [Fact]
    public async Task LegacyResolver_Falls_Back_To_Header_When_Claim_Whitespace()
    {
        DefaultHttpContext context = new()
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimConstants.TenantId, "   ")]))
        };
        context.Request.Headers.Append(CustomHeader.TenantId, "  header-t  ");
        LegacyDefaultTenantIdResolver resolver = new();

        (await resolver.ResolveTenantIdAsync(context)).Should().Be("header-t");
    }

    [Fact]
    public async Task LegacyResolver_Skips_Empty_Header_And_Resolves_RouteValues()
    {
        DefaultHttpContext context = new();
        context.Request.Headers[CustomHeader.TenantId] = new StringValues();
        context.Request.RouteValues["tenantId"] = "  route-tid  ";
        LegacyDefaultTenantIdResolver resolver = new();

        (await resolver.ResolveTenantIdAsync(context)).Should().Be("route-tid");
    }

    [Fact]
    public async Task LegacyResolver_Resolves_RouteValue_Tenant_When_TenantId_Is_Null_Or_Whitespace()
    {
        DefaultHttpContext context1 = new();
        context1.Request.RouteValues["tenantId"] = null;
        context1.Request.RouteValues["tenant"] = "  route-t  ";

        DefaultHttpContext context2 = new();
        context2.Request.RouteValues["tenantId"] = "   ";
        context2.Request.RouteValues["tenant"] = null;

        DefaultHttpContext context3 = new();
        context3.Request.RouteValues["tenant"] = "   ";

        LegacyDefaultTenantIdResolver resolver = new();

        (await resolver.ResolveTenantIdAsync(context1)).Should().Be("route-t");
        (await resolver.ResolveTenantIdAsync(context2)).Should().BeNull();
        (await resolver.ResolveTenantIdAsync(context3)).Should().BeNull();
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("/", null)]
    [InlineData("///", null)]
    [InlineData("/api", null)]
    [InlineData("/api/tenant", null)]
    [InlineData("/api/v1/orders", null)]
    [InlineData("/api/tenant/path-t1/orders", "path-t1")]
    [InlineData("/api/tenants/path-t2/orders", "path-t2")]
    [InlineData("/swagger/index.html", null)]
    [InlineData("/health/live", null)]
    [InlineData("/grpc/service", null)]
    [InlineData("/v1/users", null)]
    [InlineData("/v2/users", null)]
    [InlineData("/v3/users", null)]
    [InlineData("/acme/orders", "acme")]
    public async Task LegacyResolver_Resolves_From_Path(string? path, string? expected)
    {
        DefaultHttpContext context = new();
        if (path is not null)
        {
            context.Request.Path = path.StartsWith('/') || path.Length == 0 ? new PathString(path) : new PathString("/" + path);
        }

        LegacyDefaultTenantIdResolver resolver = new();
        string? result = await resolver.ResolveTenantIdAsync(context);

        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("localhost", null)]
    [InlineData("localhost.", null)]
    [InlineData("127.0.0.1", null)]
    [InlineData("::1", null)]
    [InlineData("example.com", null)]
    [InlineData("intranet", null)]
    [InlineData("sub.example.com", "sub")]
    [InlineData("sub.example.com.", "sub")]
    public async Task LegacyResolver_Resolves_From_Subdomain(string host, string? expected)
    {
        DefaultHttpContext context = new();
        context.Request.Host = new HostString(host);

        LegacyDefaultTenantIdResolver resolver = new();
        string? result = await resolver.ResolveTenantIdAsync(context);

        result.Should().Be(expected);
    }
}
