namespace Muonroi.Core.Abstractions.Ecosystem;

/// <summary>
/// ASP.NET Core DI helpers for the ecosystem capability registry. Split out of
/// <c>Muonroi.Core.Abstractions</c> (core-purity): the core registry no longer
/// auto-registers an <see cref="IStartupFilter"/>; web hosts opt in here.
/// Namespace and method name are unchanged from the pre-split core API, so
/// existing call sites compile unchanged once this package is referenced.
/// </summary>
public static class AspNetCoreEcosystemServiceCollectionExtensions
{
    /// <summary>
    /// Registers the ecosystem startup-capability log as an
    /// <see cref="IStartupFilter"/> singleton. Idempotent — uses
    /// <c>TryAddEnumerable</c> so multiple calls are safe. Call this (or
    /// <c>AddMuonroiCoreAspNetCore()</c>) in web hosts to restore the startup
    /// log line that <c>GetOrCreateRegistry()</c> registered automatically
    /// before the core-purity split.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <returns>The same <see cref="IServiceCollection"/> instance.</returns>
    public static IServiceCollection AddEcosystemStartupLog(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IStartupFilter, MEcosystemStartupFilter>());
        return services;
    }
}
