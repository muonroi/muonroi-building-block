using Muonroi.Core.Abstractions.Guards;

namespace Muonroi.RuleEngine.DecisionTable.Web;

/// <summary>
/// DI helpers for decision table web features.
/// </summary>
public static class DecisionTableWebExtensions
{
    /// <summary>
    /// Registers decision table web services and controllers.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional engine configuration.</param>
    /// <returns>The updated service collection.</returns>
    public static IServiceCollection AddDecisionTableWeb(
        this IServiceCollection services,
        Action<DecisionTableEngineOptions>? configure = null)
        => AddDecisionTableWeb(services, configure, configureWeb: null);

    /// <summary>
    /// Registers decision table web services, controllers, and web security options.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional engine configuration.</param>
    /// <param name="configureWeb">Optional web hosting and security configuration.</param>
    /// <returns>The updated service collection.</returns>
    public static IServiceCollection AddDecisionTableWeb(
        this IServiceCollection services,
        Action<DecisionTableEngineOptions>? configure,
        Action<DecisionTableWebOptions>? configureWeb)
    {
        MGuard.NotNull(services);

        services.RequireMinimumTierFromProof(LicenseTier.Licensed, "decision-table.web");
        services.AddOptions<DecisionTableWebOptions>();
        if (configureWeb is not null)
        {
            services.Configure(configureWeb);
        }

        services.AddAuthorizationCore();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAuthorizationHandler, DecisionTableWebDevelopmentAuthHandler>());

        services.AddDecisionTableEngine(configure);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IUiEngineManifestContributor, DecisionTableManifestContributor>());
        services.AddControllers()
            .AddApplicationPart(typeof(DecisionTableWebExtensions).Assembly);
        return services;
    }
}
