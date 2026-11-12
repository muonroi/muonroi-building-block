using Microsoft.Extensions.Configuration;

namespace Muonroi.RuleEngine.Runtime.Web;

/// <summary>
/// Service registration helpers for rule engine runtime web endpoints.
/// </summary>
public static class RuleEngineRuntimeWebExtensions
{
    /// <summary>Registers runtime web services, endpoints, and SignalR hub support.</summary>
    /// <param name="services">Service collection.</param>
    /// <param name="configuration">Configuration root.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddRuleEngineRuntimeWeb(
        this IServiceCollection services,
        IConfiguration configuration)
        => AddRuleEngineRuntimeWeb(services, configuration, configure: null);

    /// <summary>Registers runtime web services, endpoints, SignalR hub support, and security options.</summary>
    /// <param name="services">Service collection.</param>
    /// <param name="configuration">Configuration root.</param>
    /// <param name="configure">Optional callback to configure <see cref="RuleEngineRuntimeWebOptions"/>.</param>
    /// <returns>The same service collection.</returns>
    public static IServiceCollection AddRuleEngineRuntimeWeb(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<RuleEngineRuntimeWebOptions>? configure)
    {
        MGuard.NotNull(services);
        MGuard.NotNull(configuration);

        services.RequireMinimumTierFromProof(LicenseTier.Licensed, "rule-engine.runtime.web");
        services.Configure<RuleEngineRuntimeWebOptions>(options =>
            configuration.GetSection(RuleEngineRuntimeWebOptions.SectionName).Bind(options));
        if (configure is not null)
        {
            services.Configure(configure);
        }

        services.AddAuthorizationCore();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAuthorizationHandler, RuleEngineRuntimeWebDevelopmentAuthHandler>());

        services.AddRuleEngineStore(configuration);
        services.AddRuleEngineTracing(options =>
            configuration.GetSection(RuleTracingOptions.SectionName).Bind(options));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IUiEngineManifestContributor, RuntimeRuleSetManifestContributor>());
        services.TryAddScoped<IRuleDryRunService, RuleDryRunService>();
        services.TryAddSingleton(sp => new MRuleAuthoringManifestRegistry(sp));
        services.TryAddScoped<IMRuleFlowContractProvider, MDefaultRuleFlowContractProvider>();
        services.AddSignalR();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, RuleSetHubNotifier>());
        services.AddControllers().AddApplicationPart(typeof(RuleEngineRuntimeWebExtensions).Assembly);
        return services;
    }
}
