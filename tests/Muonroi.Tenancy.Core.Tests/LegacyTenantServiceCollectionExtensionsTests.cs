using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.Ecosystem;
using Muonroi.Core.Abstractions.Exceptions;
using Muonroi.Tenancy.Abstractions.Licensing;
using LegacyDefaultTenantIdResolver = Muonroi.Tenancy.Core.Legacy.DefaultTenantIdResolver;
using LegacyITenantContext = Muonroi.Tenancy.Core.Legacy.ITenantContext;
using LegacyITenantIdResolver = Muonroi.Tenancy.Core.Legacy.ITenantIdResolver;
using LegacyTenantContext = Muonroi.Tenancy.Core.Legacy.TenantContext;

namespace Muonroi.Tenancy.Core.Tests;

public class LegacyTenantServiceCollectionExtensionsTests
{
    private sealed class CustomLegacyResolver : LegacyITenantIdResolver
    {
        public Task<string?> ResolveTenantIdAsync(HttpContext context) => Task.FromResult<string?>("custom-tenant");
    }

    [Fact]
    public void AddTenantContext_Throws_MConfigurationException_When_LicenseGate_Not_Registered()
    {
        ServiceCollection services = new();

        Action act = () => services.AddTenantContext();

        act.Should().Throw<MConfigurationException>()
            .WithMessage("*ITenantLicenseFeatureGate*");
    }

    [Fact]
    public void AddTenantContext_Throws_MInternalException_When_License_Missing_MultiTenant_Feature()
    {
        ServiceCollection services = new();
        ITenantLicenseFeatureGate gate = Substitute.For<ITenantLicenseFeatureGate>();
        gate.HasFeature(TenantLicenseFeatures.Premium.MultiTenant).Returns(false);
        services.AddSingleton(gate);

        Action act = () => services.AddTenantContext();

        act.Should().Throw<MInternalException>()
            .WithMessage("*multi-tenant*");
    }

    [Fact]
    public async Task AddTenantContext_Without_Configuration_Registers_Services_And_NullMLogContext_Fallback()
    {
        ServiceCollection services = new();
        ITenantLicenseFeatureGate gate = Substitute.For<ITenantLicenseFeatureGate>();
        gate.HasFeature(TenantLicenseFeatures.Premium.MultiTenant).Returns(true);
        services.AddSingleton(gate);

        IServiceCollection returned = services.AddTenantContext();

        returned.Should().BeSameAs(services);

        using ServiceProvider provider = services.BuildServiceProvider();
        provider.GetRequiredService<LegacyITenantContext>().Should().BeOfType<LegacyTenantContext>();

        using IServiceScope scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<LegacyITenantIdResolver>().Should().BeOfType<LegacyDefaultTenantIdResolver>();
        TenantContextMiddleware middleware = scope.ServiceProvider.GetRequiredService<TenantContextMiddleware>();

        // Invoking middleware built without IMLogContext exercises NullMLogContext.PushProperty, NullScope.Dispose, and default next delegate
        DefaultHttpContext httpContext = new();
        httpContext.Request.Headers.Append(CustomHeader.TenantId, "tenant-di");
        await middleware.Invoke(httpContext);
        LegacyTenantContext.CurrentTenantId.Should().BeNull();
    }

    [Fact]
    public async Task AddTenantContext_With_Configuration_Enabled_Binds_Options_And_Uses_Registered_LogContext()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{MultiTenantConfigs.SectionName}:Enabled"] = "true",
                [$"{MultiTenantConfigs.SectionName}:RequireTenantClaimForAuthenticatedUser"] = "false"
            })
            .Build();

        ServiceCollection services = new();
        ITenantLicenseFeatureGate gate = Substitute.For<ITenantLicenseFeatureGate>();
        gate.HasFeature(TenantLicenseFeatures.Premium.MultiTenant).Returns(true);
        services.AddSingleton(gate);

        IMLogContext logContext = Substitute.For<IMLogContext>();
        logContext.PushProperty(Arg.Any<string>(), Arg.Any<object?>()).Returns(Substitute.For<IMLogContextScope>());
        services.AddSingleton(logContext);

        services.AddTenantContext(configuration);

        using ServiceProvider provider = services.BuildServiceProvider();
        MultiTenantConfigs bound = provider.GetRequiredService<IOptions<MultiTenantConfigs>>().Value;
        bound.Enabled.Should().BeTrue();
        bound.RequireTenantClaimForAuthenticatedUser.Should().BeFalse();

        using IServiceScope scope = provider.CreateScope();
        TenantContextMiddleware middleware = scope.ServiceProvider.GetRequiredService<TenantContextMiddleware>();
        DefaultHttpContext httpContext = new();
        httpContext.Request.Headers.Append(CustomHeader.TenantId, "tenant-cfg");
        await middleware.Invoke(httpContext);

        logContext.Received(1).PushProperty("TenantId", "tenant-cfg");
    }

    [Fact]
    public void AddTenantContext_With_Configuration_Disabled_Skips_Registration_And_License_Check()
    {
        IConfiguration configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{MultiTenantConfigs.SectionName}:Enabled"] = "false"
            })
            .Build();

        ServiceCollection services = new();

        services.AddTenantContext(configuration);

        using ServiceProvider provider = services.BuildServiceProvider();
        provider.GetRequiredService<IOptions<MultiTenantConfigs>>().Value.Enabled.Should().BeFalse();
        provider.GetService<LegacyITenantContext>().Should().BeNull();
        provider.GetService<LegacyITenantIdResolver>().Should().BeNull();
        provider.GetService<TenantContextMiddleware>().Should().BeNull();
    }

    [Fact]
    public void AddTenantIdResolver_Registers_Custom_Resolver()
    {
        ServiceCollection services = new();

        IServiceCollection returned = services.AddTenantIdResolver<CustomLegacyResolver>();

        returned.Should().BeSameAs(services);
        using ServiceProvider provider = services.BuildServiceProvider();
        using IServiceScope scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<LegacyITenantIdResolver>().Should().BeOfType<CustomLegacyResolver>();
    }
}
