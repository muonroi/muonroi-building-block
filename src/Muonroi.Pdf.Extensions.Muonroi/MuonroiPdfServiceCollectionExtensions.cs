using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Core.Abstractions.Ecosystem;
using Muonroi.Core.Abstractions.Interfaces;
using Muonroi.Logging;
using Muonroi.Pdf.Abstractions;
using Muonroi.Pdf.Internal.Telemetry;

namespace Muonroi.Pdf.Extensions;

/// <summary>
/// Muonroi Building Block integration entry point for <c>Muonroi.Pdf</c>.
/// Wires <c>Muonroi.Logging</c>, <see cref="ISystemExecutionContextAccessor"/>,
/// <see cref="Muonroi.MuonroiPdfTenantResolver"/>, and
/// <see cref="PdfTelemetryDescriptor"/> on top of the standalone <see cref="PdfServiceCollectionExtensions.AddPdf(IServiceCollection, IConfiguration)"/>.
/// </summary>
public static class MuonroiPdfServiceCollectionExtensions
{
    /// <summary>
    /// Registers the standalone PDF pipeline plus full Muonroi Building Block integration
    /// (Muonroi.Logging, ambient tenancy telemetry, and OtelSetup telemetry descriptor discovery).
    /// Idempotent via <c>TryAdd*</c>.
    /// </summary>
    [RequiresUnreferencedCode("Binding configuration to strongly typed options may require dynamic code.")]
    [RequiresDynamicCode("Binding configuration to strongly typed options may require dynamic code at runtime.")]
    public static IServiceCollection AddMuonroiPdf(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        IMEcosystemRegistry registry = services.GetOrCreateRegistry();
        if (!registry.Has(MCapability.Logging))
        {
            services.AddLogging(b => b.AddMuonroiLogging());
        }

        services.TryAddSingleton<ISystemExecutionContextAccessor, SystemExecutionContextAccessor>();
        services.TryAddSingleton<IPdfTenantResolver, global::Muonroi.Pdf.Extensions.Muonroi.MuonroiPdfTenantResolver>();

        services.AddPdf(configuration);

        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<ITelemetryDescriptor, PdfTelemetryDescriptor>());

        return services;
    }
}
