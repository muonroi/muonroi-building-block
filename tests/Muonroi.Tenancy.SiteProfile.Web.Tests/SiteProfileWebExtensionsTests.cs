using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.Hosting;
using Muonroi.Tenancy.SiteProfile.Web.Behaviors;
using Muonroi.Tenancy.SiteProfile.Web.HotReload;
using Muonroi.Tenancy.SiteProfile.Web.Telemetry;

namespace Muonroi.Tenancy.SiteProfile.Web.Tests;

public class SiteProfileWebExtensionsTests
{
    private sealed class SampleSiteProfile : ISiteProfile
    {
        public string SiteId => "SAMPLE";
        public string SiteName => "Sample Site";
        public void RegisterServices(IServiceCollection services, IConfiguration configuration) { }
    }

    [SiteProfileBehavior(typeof(SiteCachingBehavior))]
    [SiteProfileBehavior(typeof(SiteObservabilityBehavior))]
    private sealed class DecoratedSiteProfile : ISiteProfile
    {
        public string SiteId => "DECO";
        public string SiteName => "Decorated Site";
        public void RegisterServices(IServiceCollection services, IConfiguration configuration) { }
    }

    [SiteProfileBehavior(typeof(string))]
    private sealed class InvalidBehaviorSiteProfile : ISiteProfile
    {
        public string SiteId => "BAD";
        public string SiteName => "Bad Site";
        public void RegisterServices(IServiceCollection services, IConfiguration configuration) { }
    }

    // -----------------------------------------------------------------------
    // AddSiteProfileHotReload
    // -----------------------------------------------------------------------

    [Fact]
    public void AddSiteProfileHotReload_RegistersOptionsRegistryAndHostedService()
    {
        var services = new ServiceCollection();
        Func<Task<string?>> tokenFactory = () => Task.FromResult<string?>("tok");

        services.AddSiteProfileHotReload(o =>
        {
            o.ControlPlaneUrl = "https://cp.example.com";
            o.AccessTokenFactory = tokenFactory;
            o.ReconnectDelay = TimeSpan.FromSeconds(5);
        });

        using var sp = services.BuildServiceProvider();
        var options = sp.GetRequiredService<SiteProfileHotReloadOptions>();
        options.ControlPlaneUrl.Should().Be("https://cp.example.com");
        options.AccessTokenFactory.Should().BeSameAs(tokenFactory);
        options.ReconnectDelay.Should().Be(TimeSpan.FromSeconds(5));

        sp.GetRequiredService<ISiteProfileStateRegistry>().Should().BeOfType<SiteProfileStateRegistry>();
        sp.GetServices<IHostedService>().Should().ContainSingle(s => s is SiteProfileHotReloadClient);
    }

    // -----------------------------------------------------------------------
    // UseSiteProfileStateMiddleware & UseSiteProfileTelemetry
    // -----------------------------------------------------------------------

    [Fact]
    public async Task UseSiteProfileStateMiddleware_And_UseSiteProfileTelemetry_ExecuteInPipeline()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Mock.Of<IMLog<SiteProfileTelemetryMiddleware>>());
        using var sp = services.BuildServiceProvider();

        var app = new ApplicationBuilder(sp);
        app.UseSiteProfileStateMiddleware();
        app.UseSiteProfileTelemetry();

        bool terminalCalled = false;
        app.Run(_ =>
        {
            terminalCalled = true;
            return Task.CompletedTask;
        });

        var pipeline = app.Build();
        var ctx = new DefaultHttpContext { RequestServices = sp };
        await pipeline(ctx);

        terminalCalled.Should().BeTrue();
    }

    // -----------------------------------------------------------------------
    // AddSiteControllers
    // -----------------------------------------------------------------------

    [Fact]
    public void AddSiteControllers_AddsDistinctApplicationParts()
    {
        var services = new ServiceCollection();
        var asm = typeof(SiteProfileWebExtensionsTests).Assembly;

        var mvcBuilder = services.AddSiteControllers(asm, asm);

        mvcBuilder.Should().NotBeNull();
        mvcBuilder.PartManager.ApplicationParts
            .OfType<AssemblyPart>()
            .Count(p => p.Assembly == asm)
            .Should().Be(1);
    }

    // -----------------------------------------------------------------------
    // AddSiteInfrastructure
    // -----------------------------------------------------------------------

    [Fact]
    public void AddSiteInfrastructure_MissingSiteCodeAccessor_Throws()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();

        var act = () => services.AddSiteInfrastructure(config, o =>
        {
            o.SiteAssemblies = [typeof(SiteProfileWebExtensionsTests).Assembly];
        });

        act.Should().Throw<MException>();
    }

    [Fact]
    public void AddSiteInfrastructure_MissingProfilesAndAssemblies_Throws()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();

        var act = () => services.AddSiteInfrastructure(config, o =>
        {
            o.SiteCodeAccessor = _ => "SAMPLE";
        });

        act.Should().Throw<MException>();
    }

    [Fact]
    public void AddSiteInfrastructure_WithManifestProfiles_RegistersCoreAndConfiguration()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Sites:SAMPLE:Key"] = "v1" })
            .Build();
        services.AddSingleton<IConfiguration>(config);

        services.AddSiteInfrastructure(config, o =>
        {
            o.SiteCodeAccessor = _ => "SAMPLE";
            o.ManifestProfiles = [new SampleSiteProfile()];
            o.EnableControllerDiscovery = false;
            o.SkipStartupValidation = false;
        });

        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        var siteConfig = scope.ServiceProvider.GetRequiredService<ISiteConfiguration>();
        siteConfig.GetValue<string>("Key").Should().Be("v1");
    }

    [Fact]
    public void AddSiteInfrastructure_WithAssemblies_ControllerDiscoveryAndSkipValidation_RegistersAll()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();
        services.AddSingleton<IConfiguration>(config);

        services.AddSiteInfrastructure(config, o =>
        {
            o.SiteCodeAccessor = _ => "SAMPLE";
            o.SiteAssemblies = [typeof(SiteProfileWebExtensionsTests).Assembly];
            o.EnableControllerDiscovery = true;
            o.SkipStartupValidation = true;
        });

        services.Should().Contain(d => d.ServiceType == typeof(ISiteConfiguration));
        services.Should().Contain(d => d.ServiceType == typeof(ApplicationPartManager));
    }

    // -----------------------------------------------------------------------
    // AddSiteProfileBehaviors
    // -----------------------------------------------------------------------

    [Fact]
    public void AddSiteProfileBehaviors_NullArguments_ThrowMArgumentException()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();
        var profile = new SampleSiteProfile();

        var actNullProfile = () => services.AddSiteProfileBehaviors(null!, config);
        var actNullConfig = () => services.AddSiteProfileBehaviors(profile, null!);

        actNullProfile.Should().Throw<MArgumentException>();
        actNullConfig.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void AddSiteProfileBehaviors_WithNoAttributes_IsNoOp()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();

        var result = services.AddSiteProfileBehaviors(new SampleSiteProfile(), config);

        result.Should().BeSameAs(services);
        services.Should().BeEmpty();
    }

    [Fact]
    public void AddSiteProfileBehaviors_AppliesDeclaredBehaviors()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();

        services.AddSiteProfileBehaviors(new DecoratedSiteProfile(), config);

        using var sp = services.BuildServiceProvider();
        sp.GetRequiredKeyedService<ISiteCacheKeyPrefix>("DECO").Prefix.Should().Be("site:DECO:");
        sp.GetRequiredKeyedService<ISiteActivityEnricher>("DECO").Should().NotBeNull();
    }

    [Fact]
    public void AddSiteProfileBehaviors_InvalidBehaviorType_Throws()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();

        var act = () => services.AddSiteProfileBehaviors(new InvalidBehaviorSiteProfile(), config);

        act.Should().Throw<MException>();
    }
}
