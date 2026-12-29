using Muonroi.Pdf.Enterprise.Designer;
using Muonroi.Pdf.Enterprise.Quality;
using Muonroi.Pdf.Enterprise.Registry;

namespace Muonroi.Pdf.Enterprise.Extensions;

/// <summary>
/// Extension methods for registering PDF Enterprise services in the DI container.
/// </summary>
public static class PdfEnterpriseServiceExtensions
{
    private sealed class PdfEnterpriseMarker;

    /// <summary>
    /// Registers PDF Enterprise services: the license-backed <see cref="IFeatureGate"/>,
    /// the metering <see cref="EnterprisePdfServiceWrapper"/> as the active
    /// <see cref="IMPdfService"/>, and the gated template registry
    /// (<see cref="IMPdfTemplateRegistry"/>).
    /// </summary>
    /// <remarks>
    /// <para><b>Call order:</b> <c>AddPdf()</c> (inner <see cref="IMPdfService"/>) and
    /// <c>AddMEnterpriseGovernance()</c> (license state) must be called first.
    /// Missing inner service fails fast instead of silently skipping metering.</para>
    /// <para>Idempotent: calling twice does not double-wrap (which would double-count
    /// metering). The license gate replaces any pre-registered gate unless
    /// <see cref="PdfEnterpriseOptions.AllowGateOverride"/> is set.</para>
    /// <para>Quota metering resolves the scoped <see cref="ITenantQuotaTracker"/> per
    /// render inside a scope; register it via <c>AddTenantQuotaManagement()</c>.
    /// Without it, renders still succeed and metering is skipped with a warning.</para>
    /// </remarks>
    public static IServiceCollection AddPdfEnterprise(
        this IServiceCollection services,
        Action<PdfEnterpriseOptions>? configure = null)
    {
        MGuard.NotNull(services);
        var options = new PdfEnterpriseOptions();
        configure?.Invoke(options);

        if (services.Any(d => d.ServiceType == typeof(PdfEnterpriseMarker)))
            return services; // already wired — do not double-wrap

        ServiceDescriptor? innerDescriptor = services
            .LastOrDefault(d => d.ServiceType == typeof(IMPdfService));
        if (innerDescriptor is null)
        {
#pragma warning disable MSTD0001
            throw new InvalidOperationException(
                "[PDF] AddPdfEnterprise requires an inner IMPdfService registration. " +
                "Call AddPdf() (and AddMEnterpriseGovernance()) before AddPdfEnterprise().");
#pragma warning restore MSTD0001
        }

        services.AddSingleton<PdfEnterpriseMarker>();
        services.AddSingleton(options);
        services.AddSingleton(options.Registry);

        // License-backed gate (singleton-safe: LicenseState + LicenseRuntimeStatus
        // are singletons; ILicenseGuard is scoped and must not be captured).
        ServiceDescriptor gateDescriptor = ServiceDescriptor.Singleton<IFeatureGate>(sp =>
        {
            LicenseState? state = sp.GetService<LicenseState>();
            if (state is not null)
                return new LicenseFeatureGate(state, sp.GetService<LicenseRuntimeStatus>());
            ILicenseGuard guard = sp.GetRequiredService<ILicenseGuard>();
            return new LicenseFeatureGate(guard);
        });
        if (options.AllowGateOverride)
            services.TryAdd(gateDescriptor);
        else
            services.Replace(gateDescriptor);

        // Template registry (gated on pdf.registry) + named HttpClient.
        if (options.Registry.BaseAddress is not null)
        {
            services.AddHttpClient(PdfTemplateRegistryOptions.HttpClientName, client =>
            {
                client.BaseAddress = options.Registry.BaseAddress;
                client.Timeout = options.Registry.Timeout;
            });
        }
        else
        {
            services.AddHttpClient(PdfTemplateRegistryOptions.HttpClientName, client =>
            {
                client.Timeout = options.Registry.Timeout;
            });
        }
        services.TryAddSingleton<IMPdfTemplateRegistry>(sp => new HttpPdfTemplateRegistry(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<PdfTemplateRegistryOptions>(),
            sp.GetService<IMLog<HttpPdfTemplateRegistry>>(),
            sp.GetRequiredService<IFeatureGate>()));

        // Designer P1-P3: binding renderer, lifecycle store/manager, canary gate.
        services.TryAddSingleton<IPdfTemplateRenderer>(sp => new PdfTemplateRenderer(
            sp.GetRequiredService<IMPdfService>(), sp.GetRequiredService<IFeatureGate>()));
        services.TryAddSingleton<IPdfTemplateStore, InMemoryPdfTemplateStore>();
        services.TryAddSingleton<IPdfCanaryPublishGate>(sp => new PdfCanaryPublishGate(
            sp.GetRequiredService<IPdfTemplateRenderer>(), sp.GetRequiredService<IFeatureGate>(),
            sp.GetService<PdfCanaryOptions>(), sp.GetService<IPdfPageRasterizer>()));
        services.TryAddSingleton<IPdfTemplateLifecycle>(sp => new PdfTemplateLifecycle(
            sp.GetRequiredService<IPdfTemplateStore>(), sp.GetRequiredService<IFeatureGate>(),
            sp.GetService<IPdfCanaryPublishGate>()));

        // Decorate IMPdfService with the metering wrapper, preserving lifetime.
        services.Remove(innerDescriptor);
        services.Add(new ServiceDescriptor(
            typeof(IMPdfService),
            sp =>
            {
                IMPdfService innerService = ResolveFromDescriptor(sp, innerDescriptor);
                return new EnterprisePdfServiceWrapper(
                    innerService,
                    sp.GetRequiredService<IServiceScopeFactory>(),
                    sp.GetService<ISystemExecutionContextAccessor>(),
                    sp.GetService<IMLog<EnterprisePdfServiceWrapper>>());
            },
            innerDescriptor.Lifetime));

        return services;
    }

    private static IMPdfService ResolveFromDescriptor(IServiceProvider sp, ServiceDescriptor descriptor)
    {
        if (descriptor.ImplementationInstance is IMPdfService instance)
            return instance;
        if (descriptor.ImplementationFactory is not null)
            return (IMPdfService)descriptor.ImplementationFactory(sp);
        if (descriptor.ImplementationType is not null)
            return (IMPdfService)ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType);

#pragma warning disable MSTD0001
        throw new InvalidOperationException(
            "[PDF] Cannot resolve inner IMPdfService from captured descriptor: " +
            "no ImplementationInstance, ImplementationFactory, or ImplementationType.");
#pragma warning restore MSTD0001
    }
}
