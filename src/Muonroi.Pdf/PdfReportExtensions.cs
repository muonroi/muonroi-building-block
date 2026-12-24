namespace Muonroi.Pdf;

/// <summary>
/// Renders a master-detail <see cref="PdfReportDocument"/> through the existing
/// HTML/CSS pipeline. Extension methods (rather than new <see cref="IMPdfService"/>
/// members) keep the service contract non-breaking for existing implementers.
/// </summary>
public static class PdfReportExtensions
{
    /// <summary>
    /// Renders <paramref name="report"/> to <paramref name="destination"/>.
    /// The report's page header/footer are used unless
    /// <paramref name="options"/> already specifies its own (explicit options win).
    /// All other options (page size, margins, encryption, signature, form fields,
    /// conformance…) apply exactly as for an HTML render.
    /// </summary>
    public static Task<PdfRenderResult> RenderReportAsync(
        this IMPdfService service,
        PdfReportDocument report,
        Stream destination,
        PdfRenderOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(destination);

        PdfRenderOptions effective = options ?? new PdfRenderOptions();
        if (effective.Header is null && report.PageHeader is not null)
            effective = effective with { Header = report.PageHeader };
        if (effective.Footer is null && report.PageFooter is not null)
            effective = effective with { Footer = report.PageFooter };

        return service.RenderAsync(report.ToHtml(), destination, effective, cancellationToken);
    }

    /// <summary>Convenience overload that buffers the rendered report and returns the bytes.</summary>
    public static async Task<(byte[] Bytes, PdfRenderResult Metadata)> RenderReportToBytesAsync(
        this IMPdfService service,
        PdfReportDocument report,
        PdfRenderOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        using var ms = new MemoryStream();
        PdfRenderResult meta = await service
            .RenderReportAsync(report, ms, options, cancellationToken)
            .ConfigureAwait(false);
        return (ms.ToArray(), meta);
    }
}
