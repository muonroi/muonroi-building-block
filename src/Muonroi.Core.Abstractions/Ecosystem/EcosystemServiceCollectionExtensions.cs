namespace Muonroi.Core.Abstractions.Ecosystem;

/// <summary>
/// DI helpers for the ecosystem capability registry.
/// </summary>
public static class EcosystemServiceCollectionExtensions
{
    /// <summary>
    /// Ensures an <see cref="IMEcosystemRegistry"/> singleton is registered and returns the
    /// instance that will be used at runtime.
    /// Uses <c>TryAddSingleton</c> so the first registration wins — subsequent calls from
    /// other packages are no-ops.
    /// Host-agnostic: it does not register any ASP.NET Core startup filter. Web hosts that
    /// want the startup capability log call <c>AddEcosystemStartupLog()</c> from
    /// <c>Muonroi.AspNetCore.Abstractions</c>.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <returns>The <see cref="IMEcosystemRegistry"/> singleton instance.</returns>
    public static IMEcosystemRegistry GetOrCreateRegistry(this IServiceCollection services)
    {
        // Check if IMEcosystemRegistry is already registered.
        // If so, we cannot retrieve the existing instance without building a provider,
        // but we need to return the same instance that will be used at runtime.
        // Strategy: register as instance singleton — the exact instance we create here
        // is what gets stored in the DI container, so callers registering capabilities
        // on it are writing to the same object the app will resolve at runtime.
        ServiceDescriptor? existing = services
            .FirstOrDefault(sd => sd.ServiceType == typeof(IMEcosystemRegistry));

        if (existing is null)
        {
            MEcosystemRegistry registry = new();
            services.AddSingleton<IMEcosystemRegistry>(registry);
            return registry;
        }

        // Already registered — the first registration above stores the registry as an
        // instance singleton, so we can hand back the exact same object without building a
        // temporary provider (which would be the BuildServiceProvider-during-registration
        // anti-pattern this codebase otherwise avoids).
        if (existing.ImplementationInstance is IMEcosystemRegistry instance)
        {
            return instance;
        }

        // Fallback (rare): registry was registered via a factory/type rather than an instance.
        // The core must not build a temporary service provider during registration
        // (and no longer references the DI implementation package), so fail loudly
        // with the supported registration shape instead of resolving eagerly.
        return MGuard.Fail<IMEcosystemRegistry>(
            "IMEcosystemRegistry is already registered without an instance. " +
            "Register it as an instance singleton (services.AddSingleton<IMEcosystemRegistry>(new MEcosystemRegistry())) " +
            "or let GetOrCreateRegistry() create it.");
    }

}
