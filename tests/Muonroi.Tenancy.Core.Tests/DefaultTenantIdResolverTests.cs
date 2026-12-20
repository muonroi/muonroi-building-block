using Microsoft.Extensions.Primitives;

namespace Muonroi.Tenancy.Core.Tests;

public class DefaultTenantIdResolverTests
{
    [Fact]
    public async Task ResolveTenantIdAsync_ReturnsClaimTenantId()
    {
        DefaultHttpContext context = new()
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimConstants.TenantId, "claimTenant")
            ]))
        };

        DefaultTenantIdResolver resolver = new();
        string? tenantId = await resolver.ResolveTenantIdAsync(context);

        Assert.Equal("claimTenant", tenantId);
    }

    [Fact]
    public async Task ResolveTenantIdAsync_ReturnsHeaderTenantId_WhenNoClaim()
    {
        DefaultHttpContext context = new();
        context.Request.Headers.Append(CustomHeader.TenantId, "headerTenant");

        DefaultTenantIdResolver resolver = new();
        string? tenantId = await resolver.ResolveTenantIdAsync(context);

        Assert.Equal("headerTenant", tenantId);
    }

    [Fact]
    public async Task ResolveTenantIdAsync_ParsesSubdomain_WhenNoClaimOrHeader()
    {
        DefaultHttpContext context = new();
        context.Request.Host = new HostString("tenant.example.com");

        DefaultTenantIdResolver resolver = new();
        string? tenantId = await resolver.ResolveTenantIdAsync(context);

        Assert.Equal("tenant", tenantId);
    }

    [Fact]
    public async Task ResolveTenantIdAsync_ParsesPath_WhenNoClaimOrHeader()
    {
        DefaultHttpContext context = new();
        context.Request.Path = "/tenant-x/orders";

        DefaultTenantIdResolver resolver = new();
        string? tenantId = await resolver.ResolveTenantIdAsync(context);

        Assert.Equal("tenant-x", tenantId);
    }

    [Fact]
    public async Task ResolveTenantIdAsync_DoesNotTreatApiPrefixAsTenant()
    {
        DefaultHttpContext context = new();
        context.Request.Path = "/api/v1/orders";

        DefaultTenantIdResolver resolver = new();
        string? tenantId = await resolver.ResolveTenantIdAsync(context);

        Assert.Null(tenantId);
    }

    [Fact]
    public async Task ResolveTenantIdAsync_UsesRouteValueTenantId_WhenAvailable()
    {
        DefaultHttpContext context = new();
        context.Request.RouteValues["tenantId"] = "route-tenant";
        context.Request.Path = "/api/tenant/route-tenant/orders";

        DefaultTenantIdResolver resolver = new();
        string? tenantId = await resolver.ResolveTenantIdAsync(context);

        Assert.Equal("route-tenant", tenantId);
    }

    [Fact]
    public async Task ResolveTenantIdAsync_ParsesApiTenantRoute_WhenRouteValuesMissing()
    {
        DefaultHttpContext context = new();
        context.Request.Path = "/api/tenant/path-tenant/orders";

        DefaultTenantIdResolver resolver = new();
        string? tenantId = await resolver.ResolveTenantIdAsync(context);

        Assert.Equal("path-tenant", tenantId);
    }

    [Fact]
    public async Task ResolveTenantIdAsync_DoesNotTreatIpv4AsSubdomainTenant()
    {
        DefaultHttpContext context = new();
        context.Request.Host = new HostString("127.0.0.1");

        DefaultTenantIdResolver resolver = new();
        string? tenantId = await resolver.ResolveTenantIdAsync(context);

        Assert.Null(tenantId);
    }

    [Fact]
    public async Task ResolveTenantIdAsync_DoesNotTreatIpv6AsSubdomainTenant()
    {
        DefaultHttpContext context = new();
        context.Request.Host = new HostString("::1");

        DefaultTenantIdResolver resolver = new();
        string? tenantId = await resolver.ResolveTenantIdAsync(context);

        Assert.Null(tenantId);
    }

    [Fact]
    public async Task ResolveTenantIdAsync_Handles_WhitespaceClaim_And_EmptyHeader_And_RouteValues()
    {
        DefaultHttpContext context1 = new()
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimConstants.TenantId, "   ")]))
        };
        context1.Request.Headers[CustomHeader.TenantId] = new StringValues();
        context1.Request.RouteValues["tenantId"] = null;
        context1.Request.RouteValues["tenant"] = "  route-tenant-alt  ";

        DefaultHttpContext context2 = new();
        context2.Request.Headers.Append(CustomHeader.TenantId, "   ");
        context2.Request.RouteValues["tenantId"] = "   ";
        context2.Request.RouteValues["tenant"] = null;

        DefaultHttpContext context3 = new();
        context3.Request.RouteValues["tenant"] = "   ";

        DefaultTenantIdResolver resolver = new();

        (await resolver.ResolveTenantIdAsync(context1)).Should().Be("route-tenant-alt");
        (await resolver.ResolveTenantIdAsync(context2)).Should().BeNull();
        (await resolver.ResolveTenantIdAsync(context3)).Should().BeNull();
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("/", null)]
    [InlineData("///", null)]
    [InlineData("/api", null)]
    [InlineData("/api/tenant", null)]
    [InlineData("/api/tenants/plural-tenant/items", "plural-tenant")]
    [InlineData("/swagger/index.html", null)]
    [InlineData("/health", null)]
    [InlineData("/grpc/service", null)]
    [InlineData("/v1/orders", null)]
    [InlineData("/v2/orders", null)]
    [InlineData("/v3/orders", null)]
    public async Task ResolveTenantIdAsync_Covers_Path_Branches(string path, string? expected)
    {
        DefaultHttpContext context = new();
        context.Request.Path = new PathString(path);

        DefaultTenantIdResolver resolver = new();
        string? result = await resolver.ResolveTenantIdAsync(context);

        result.Should().Be(expected);
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("localhost", null)]
    [InlineData("localhost.", null)]
    [InlineData("example.com", null)]
    [InlineData("singlehost", null)]
    [InlineData("sub.example.com.", "sub")]
    public async Task ResolveTenantIdAsync_Covers_Subdomain_Branches(string host, string? expected)
    {
        DefaultHttpContext context = new();
        context.Request.Host = new HostString(host);

        DefaultTenantIdResolver resolver = new();
        string? result = await resolver.ResolveTenantIdAsync(context);

        result.Should().Be(expected);
    }
}
