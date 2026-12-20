using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Primitives;
using Muonroi.Tenancy.Abstractions.Licensing;
using LegacyITenantIdResolver = Muonroi.Tenancy.Core.Legacy.ITenantIdResolver;
using LegacyTenantContext = Muonroi.Tenancy.Core.Legacy.TenantContext;

namespace Muonroi.Tenancy.Core.Tests;

public class LegacyTenantContextMiddlewareTests
{
    private static Endpoint CreateEndpoint(bool allowAnonymous = false)
    {
        List<object> metadata = [];
        if (allowAnonymous)
        {
            metadata.Add(new AllowAnonymousAttribute());
        }

        return new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(metadata), "test-endpoint");
    }

    private static ClaimsPrincipal CreateUser(bool authenticated, string? tenantClaim = null)
    {
        List<Claim> claims = [];
        if (tenantClaim is not null)
        {
            claims.Add(new Claim(ClaimConstants.TenantId, tenantClaim));
        }

        ClaimsIdentity identity = authenticated
            ? new ClaimsIdentity(claims, "TestAuth")
            : new ClaimsIdentity(claims);
        return new ClaimsPrincipal(identity);
    }

    [Fact]
    public async Task Invoke_With_Default_Options_Propagates_Tenant_And_Cleans_Up()
    {
        string? observedTenant = null;
        bool nextCalled = false;
        LegacyITenantIdResolver resolver = Substitute.For<LegacyITenantIdResolver>();
        resolver.ResolveTenantIdAsync(Arg.Any<HttpContext>()).Returns("  tenant-a  ");

        IMLogContextScope scope = Substitute.For<IMLogContextScope>();
        IMLogContext logContext = Substitute.For<IMLogContext>();
        logContext.PushProperty("TenantId", "tenant-a").Returns(scope);

        TenantContextMiddleware middleware = new(
            _ =>
            {
                nextCalled = true;
                observedTenant = LegacyTenantContext.CurrentTenantId;
                return Task.CompletedTask;
            },
            resolver,
            logContext);

        DefaultHttpContext context = new();
        await middleware.Invoke(context);

        nextCalled.Should().BeTrue();
        observedTenant.Should().Be("tenant-a");
        LegacyTenantContext.CurrentTenantId.Should().BeNull();
        logContext.Received(1).PushProperty("TenantId", "tenant-a");
        scope.Received(1).Dispose();
    }

    [Fact]
    public async Task Invoke_Clears_TenantContext_Even_When_Next_Throws()
    {
        LegacyITenantIdResolver resolver = Substitute.For<LegacyITenantIdResolver>();
        resolver.ResolveTenantIdAsync(Arg.Any<HttpContext>()).Returns("tenant-err");

        IMLogContextScope scope = Substitute.For<IMLogContextScope>();
        IMLogContext logContext = Substitute.For<IMLogContext>();
        logContext.PushProperty("TenantId", "tenant-err").Returns(scope);

        TenantContextMiddleware middleware = new(
            _ => throw new InvalidOperationException("boom"),
            resolver,
            logContext);

        DefaultHttpContext context = new();
        Func<Task> act = () => middleware.Invoke(context);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("boom");
        LegacyTenantContext.CurrentTenantId.Should().BeNull();
        scope.Received(1).Dispose();
    }

    [Fact]
    public async Task Invoke_Skips_Strict_Validation_When_Endpoint_Is_Null_Or_AllowAnonymous()
    {
        LegacyITenantIdResolver resolver = Substitute.For<LegacyITenantIdResolver>();
        resolver.ResolveTenantIdAsync(Arg.Any<HttpContext>()).Returns((string?)null);
        IMLogContext logContext = Substitute.For<IMLogContext>();
        logContext.PushProperty(Arg.Any<string>(), Arg.Any<object?>()).Returns(Substitute.For<IMLogContextScope>());
        ITenantLicenseFeatureGate licenseGate = Substitute.For<ITenantLicenseFeatureGate>();
        licenseGate.HasFeature(TenantLicenseFeatures.Premium.MultiTenant).Returns(false);

        int calls = 0;
        TenantContextMiddleware middleware = new(
            _ =>
            {
                calls++;
                return Task.CompletedTask;
            },
            resolver,
            logContext,
            licenseGate,
            Options.Create(new MultiTenantConfigs { Enabled = true, RequireTenantClaimForAuthenticatedUser = true }));

        // No endpoint
        DefaultHttpContext noEndpointContext = new();
        await middleware.Invoke(noEndpointContext);
        calls.Should().Be(1);

        // AllowAnonymous endpoint
        DefaultHttpContext anonContext = new();
        anonContext.SetEndpoint(CreateEndpoint(allowAnonymous: true));
        await middleware.Invoke(anonContext);
        calls.Should().Be(2);
    }

    [Fact]
    public async Task Invoke_Returns_403_When_License_Feature_Missing()
    {
        LegacyITenantIdResolver resolver = Substitute.For<LegacyITenantIdResolver>();
        resolver.ResolveTenantIdAsync(Arg.Any<HttpContext>()).Returns("tenant-a");
        IMLogContext logContext = Substitute.For<IMLogContext>();
        ITenantLicenseFeatureGate licenseGate = Substitute.For<ITenantLicenseFeatureGate>();
        licenseGate.HasFeature(TenantLicenseFeatures.Premium.MultiTenant).Returns(false);

        bool nextCalled = false;
        TenantContextMiddleware middleware = new(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            resolver,
            logContext,
            licenseGate,
            Options.Create(new MultiTenantConfigs { Enabled = true }));

        DefaultHttpContext context = new();
        context.SetEndpoint(CreateEndpoint());

        await middleware.Invoke(context);

        nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [Theory]
    [InlineData(null, "tenant-a", "tenant-a", true, true, StatusCodes.Status401Unauthorized, false)] // missing context
    [InlineData("   ", "tenant-a", "tenant-a", true, true, StatusCodes.Status401Unauthorized, false)] // whitespace context
    [InlineData("tenant-a", null, null, true, true, StatusCodes.Status401Unauthorized, false)] // missing required claim
    [InlineData("tenant-a", "   ", null, true, true, StatusCodes.Status401Unauthorized, false)] // whitespace claim
    [InlineData("tenant-a", "tenant-b", null, true, true, StatusCodes.Status401Unauthorized, false)] // tenant mismatch
    [InlineData("tenant-a", "tenant-a", "tenant-b", true, true, StatusCodes.Status401Unauthorized, false)] // header-claim mismatch
    [InlineData("tenant-a", "tenant-a", "tenant-a", true, true, StatusCodes.Status200OK, true)] // all matching
    [InlineData("tenant-a", "tenant-a", null, true, true, StatusCodes.Status200OK, true)] // matching claim, no header
    [InlineData("tenant-a", null, null, true, false, StatusCodes.Status200OK, true)] // authenticated, claim not required
    [InlineData("tenant-a", null, "tenant-a", false, true, StatusCodes.Status200OK, true)] // unauthenticated, claim not required
    public async Task Invoke_Enforces_Legacy_TenantSecurityValidator_Rules(
        string? resolvedTenant,
        string? claimTenant,
        string? headerTenant,
        bool isAuthenticated,
        bool requireClaimForAuthenticated,
        int expectedStatus,
        bool expectNextCalled)
    {
        LegacyITenantIdResolver resolver = Substitute.For<LegacyITenantIdResolver>();
        resolver.ResolveTenantIdAsync(Arg.Any<HttpContext>()).Returns(resolvedTenant);

        IMLogContext logContext = Substitute.For<IMLogContext>();
        logContext.PushProperty(Arg.Any<string>(), Arg.Any<object?>()).Returns(Substitute.For<IMLogContextScope>());

        ITenantLicenseFeatureGate licenseGate = Substitute.For<ITenantLicenseFeatureGate>();
        licenseGate.HasFeature(TenantLicenseFeatures.Premium.MultiTenant).Returns(true);

        bool nextCalled = false;
        TenantContextMiddleware middleware = new(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            resolver,
            logContext,
            licenseGate,
            Options.Create(new MultiTenantConfigs
            {
                Enabled = true,
                RequireTenantClaimForAuthenticatedUser = requireClaimForAuthenticated
            }));

        DefaultHttpContext context = new()
        {
            User = CreateUser(isAuthenticated, claimTenant)
        };
        context.SetEndpoint(CreateEndpoint());
        if (headerTenant is not null)
        {
            context.Request.Headers.Append(CustomHeader.TenantId, headerTenant);
        }

        await middleware.Invoke(context);

        nextCalled.Should().Be(expectNextCalled);
        context.Response.StatusCode.Should().Be(expectedStatus);
    }

    [Fact]
    public async Task Invoke_Handles_Empty_Header_Values_And_Null_Identity()
    {
        LegacyITenantIdResolver resolver = Substitute.For<LegacyITenantIdResolver>();
        resolver.ResolveTenantIdAsync(Arg.Any<HttpContext>()).Returns("tenant-a");

        IMLogContext logContext = Substitute.For<IMLogContext>();
        logContext.PushProperty(Arg.Any<string>(), Arg.Any<object?>()).Returns(Substitute.For<IMLogContextScope>());

        bool nextCalled = false;
        TenantContextMiddleware middleware = new(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            resolver,
            logContext,
            licenseGuard: null,
            options: Options.Create(new MultiTenantConfigs { Enabled = true, RequireTenantClaimForAuthenticatedUser = true }));

        DefaultHttpContext context = new()
        {
            User = new ClaimsPrincipal() // Identity is null
        };
        context.SetEndpoint(CreateEndpoint());
        context.Request.Headers[CustomHeader.TenantId] = new StringValues();

        await middleware.Invoke(context);

        nextCalled.Should().BeTrue();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }
}
