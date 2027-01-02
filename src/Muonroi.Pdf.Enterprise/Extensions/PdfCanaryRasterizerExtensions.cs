using Muonroi.Pdf.Enterprise.Quality;
using Muonroi.Pdf.Rasterizer;

namespace Muonroi.Pdf.Enterprise.Extensions;

/// <summary>Registers the built-in managed rasterizer for the canary SSIM gate.</summary>
public static class PdfCanaryRasterizerExtensions
{
    /// <summary>
    /// Registers <see cref="ManagedPdfPageRasterizer"/> as the
    /// <see cref="IPdfPageRasterizer"/> used by <c>IPdfCanaryPublishGate</c>,
    /// enabling true SSIM canary comparison with no native sidecar.
    /// </summary>
    public static IServiceCollection AddPdfCanaryRasterizer(
        this IServiceCollection services, double dpi = 150)
    {
        MGuard.NotNull(services);
        services.AddPdfRasterizer();
        services.TryAddSingleton<IPdfPageRasterizer>(sp =>
            new ManagedPdfPageRasterizer(sp.GetRequiredService<IPdfRasterizer>(), dpi));
        return services;
    }
}
