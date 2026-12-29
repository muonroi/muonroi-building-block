using Muonroi.Pdf.Rasterizer;

namespace Muonroi.Pdf.Enterprise.Quality;

/// <summary>
/// Built-in <see cref="IPdfPageRasterizer"/> backed by the pure-managed
/// <c>Muonroi.Pdf.Rasterizer</c> package, so the canary publish gate can run
/// true SSIM comparison without a PDFium/Poppler sidecar. Register with
/// <c>AddPdfCanaryRasterizer()</c> before <c>AddPdfEnterprise()</c> (or any
/// time before the gate is resolved).
/// </summary>
public sealed class ManagedPdfPageRasterizer(IPdfRasterizer rasterizer, double dpi = 150)
    : IPdfPageRasterizer
{
    private readonly IPdfRasterizer _rasterizer = rasterizer;
    private readonly double _dpi = dpi;

    /// <summary>Creates an adapter with its own stateless rasterizer instance.</summary>
    public ManagedPdfPageRasterizer(double dpi = 150)
        : this(new PdfRasterizer(), dpi)
    {
    }

    /// <inheritdoc/>
    public async Task<(byte[] Rgb, int Width, int Height)> RasterizeFirstPageAsync(
        byte[] pdf, CancellationToken cancellationToken = default)
    {
        RasterizedPage page = await _rasterizer.RasterizePageAsync(pdf, 0,
            new PdfRasterizeOptions { Dpi = _dpi }, cancellationToken)
            .ConfigureAwait(false);
        return (page.ToRgb(), page.Width, page.Height);
    }
}
