namespace Muonroi.Pdf;

/// <summary>
/// Zero-DI direct factory facade for standalone PDF generation.
/// Enables one-line HTML/CSS → PDF rendering in console apps, workers, Azure Functions,
/// NativeAOT binaries, and unit tests without constructing a DI container or <c>IConfiguration</c>.
/// </summary>
public static class MPdf
{
    /// <summary>
    /// Creates a self-contained <see cref="IMPdfService"/> instance with zero DI ceremony.
    /// </summary>
    public static IMPdfService Create(
        Action<PdfConfigs>? configure = null,
        IFontResolver? fontResolver = null,
        IPdfCssPolicy? policy = null,
        IResourceResolver? resourceResolver = null,
        ILoggerFactory? loggerFactory = null,
        IEnumerable<IFontFallbackProvider>? fontFallbackProviders = null)
    {
        var configs = new PdfConfigs();
        configure?.Invoke(configs);
        IOptions<PdfConfigs> options = Options.Create(configs);

        ILogger<MPdfService>? svcLogger = loggerFactory?.CreateLogger<MPdfService>();
        ILogger<DefaultFontResolver>? fontLogger = loggerFactory?.CreateLogger<DefaultFontResolver>();

        return new MPdfService(
            new OwnedHtmlParser(options),
            new OwnedCssCascadeEngine(),
            policy ?? new LegacyPrintPolicy(options),
            new OwnedPdfWriter(),
            new PureImageDecoder(),
            resourceResolver ?? new ThrowingResourceResolver(),
            options,
            svcLogger,
            fontResolver ?? new DefaultFontResolver(options, hostEnvironment: null, logger: fontLogger),
            NullPdfTenantResolver.Instance,
            fontFallbackProviders);
    }

    /// <summary>Renders HTML/CSS directly to a stream with zero DI setup.</summary>
    public static Task<PdfRenderResult> RenderAsync(
        string html,
        Stream destination,
        PdfRenderOptions? options = null,
        Action<PdfConfigs>? configure = null,
        CancellationToken cancellationToken = default) =>
        Create(configure).RenderAsync(html, destination, options ?? new PdfRenderOptions(), cancellationToken);

    /// <summary>Renders HTML/CSS directly to a byte array with zero DI setup.</summary>
    public static Task<(byte[] Bytes, PdfRenderResult Metadata)> RenderToBytesAsync(
        string html,
        PdfRenderOptions? options = null,
        Action<PdfConfigs>? configure = null,
        CancellationToken cancellationToken = default) =>
        Create(configure).RenderToBytesAsync(html, options ?? new PdfRenderOptions(), cancellationToken);

    /// <summary>
    /// Renders a master-detail report (see <see cref="PdfReportBuilder{T}"/>) directly
    /// to a stream with zero DI setup.
    /// </summary>
    public static Task<PdfRenderResult> RenderReportAsync(
        PdfReportDocument report,
        Stream destination,
        PdfRenderOptions? options = null,
        Action<PdfConfigs>? configure = null,
        CancellationToken cancellationToken = default) =>
        Create(configure).RenderReportAsync(report, destination, options, cancellationToken);

    /// <summary>Renders a master-detail report directly to a byte array with zero DI setup.</summary>
    public static Task<(byte[] Bytes, PdfRenderResult Metadata)> RenderReportToBytesAsync(
        PdfReportDocument report,
        PdfRenderOptions? options = null,
        Action<PdfConfigs>? configure = null,
        CancellationToken cancellationToken = default) =>
        Create(configure).RenderReportToBytesAsync(report, options, cancellationToken);
}
