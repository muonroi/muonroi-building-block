// Typed Pdf* exceptions are the public error contract.
#pragma warning disable MSTD0001, MSTD0002
using System.Diagnostics.CodeAnalysis;

namespace Muonroi.Pdf.Ocr;

/// <summary>
/// Default <see cref="IPdfOcrService"/>: rasterizes pages with
/// <see cref="IPdfRasterizer"/>, recognizes them with the registered
/// <see cref="IPdfOcrEngine"/>, and stamps invisible text layers with
/// <see cref="PdfManipulator.OverlayAsync(byte[], byte[], PdfOverlayOptions, PdfManipulationLimits, CancellationToken)"/>
/// so the original scanned page content is preserved byte-for-byte in the
/// copied object graph.
/// </summary>
public sealed class PdfOcrService(IPdfRasterizer rasterizer, IPdfOcrEngine engine)
    : IPdfOcrService
{
    /// <inheritdoc/>
    public async Task<IReadOnlyList<PdfOcrPageResult>> OcrPdfAsync(byte[] pdf,
        PdfOcrOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        options ??= new PdfOcrOptions();
        int pageCount = rasterizer.GetPageCount(pdf);
        IReadOnlyList<int> indexes = options.PageIndexes
            ?? Enumerable.Range(0, pageCount).ToArray();
        var results = new List<PdfOcrPageResult>();
        foreach (int index in indexes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RasterizedPage page = await rasterizer.RasterizePageAsync(pdf, index,
                new PdfRasterizeOptions { Dpi = options.Dpi }, cancellationToken)
                .ConfigureAwait(false);
            PdfOcrResult result = await Recognize(page.ToPng(), page.Width,
                page.Height, options, cancellationToken).ConfigureAwait(false);
            results.Add(new PdfOcrPageResult(index, page.PageWidthPoints,
                page.PageHeightPoints, page.Width, page.Height, options.Dpi, result));
        }
        return results;
    }

    /// <inheritdoc/>
    public async Task<byte[]> CreateSearchablePdfAsync(byte[] pdf,
        PdfOcrOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        options ??= new PdfOcrOptions();
        IReadOnlyList<PdfOcrPageResult> pages = await OcrPdfAsync(pdf, options,
            cancellationToken).ConfigureAwait(false);
        byte[] current = pdf;
        foreach (PdfOcrPageResult page in pages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            byte[] overlay = SearchablePdfBuilder.BuildTextLayerPdf(
                page.PageWidthPoints, page.PageHeightPoints,
                page.ImageWidth, page.ImageHeight, page.Result.Words);
            current = await PdfManipulator.OverlayAsync(current, overlay,
                new PdfOverlayOptions { TargetPageIndexes = [page.PageIndex] },
                limits: null, cancellationToken).ConfigureAwait(false);
        }
        return current;
    }

    /// <inheritdoc/>
    public async Task<byte[]> CreateSearchablePdfFromImagesAsync(
        IReadOnlyList<(byte[] Image, double Dpi)> images,
        PdfOcrOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(images);
        if (images.Count == 0)
            throw new PdfFormatException("ocr.no-images", "At least one page image is required.");
        options ??= new PdfOcrOptions();
        var pages = new List<(byte[], double, PdfOcrResult)>();
        foreach ((byte[] image, double dpi) in images)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (int width, int height, byte[] png) = PrepareImage(image);
            PdfOcrResult result = await Recognize(png, width, height, options,
                cancellationToken).ConfigureAwait(false);
            pages.Add((image, dpi <= 0 ? options.Dpi : dpi, result));
        }
        return SearchablePdfBuilder.BuildImagePdf(pages);
    }

    private async Task<PdfOcrResult> Recognize(byte[] png, int width, int height,
        PdfOcrOptions options, CancellationToken cancellationToken)
    {
        PdfOcrResult result = await engine.RecognizeAsync(
            new PdfOcrImage(png, width, height, options.Dpi), options, cancellationToken)
            .ConfigureAwait(false);
        if (options.MinConfidence > 0)
        {
            result = new PdfOcrResult(result.Words
                .Where(w => w.Confidence >= options.MinConfidence).ToArray());
        }
        return result;
    }

    private static (int Width, int Height, byte[] Png) PrepareImage(byte[] image)
    {
        if (image.Length >= 8 && image.AsSpan(0, 8).SequenceEqual(
                new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
        {
            // PNG: read IHDR dimensions without a full decode.
            int width = (image[16] << 24) | (image[17] << 16) | (image[18] << 8) | image[19];
            int height = (image[20] << 24) | (image[21] << 16) | (image[22] << 8) | image[23];
            return (width, height, image);
        }
        if (image.Length >= 2 && image[0] == 0xFF && image[1] == 0xD8)
        {
            // JPEG: decode to PNG for the engine; the original JPEG bytes are
            // embedded unchanged in the searchable PDF.
            (byte[] rgba, int w, int h) = PdfJpegCodec.Decode(image);
            return (w, h, PdfPngCodec.Encode(rgba, w, h));
        }
        throw new PdfFormatException("ocr.image-format",
            "Unsupported page image format; PNG or JPEG expected.");
    }
}

/// <summary>Dependency-injection registration for the OCR pipeline.</summary>
public static class PdfOcrServiceCollectionExtensions
{
    /// <summary>
    /// Registers the rasterizer and <see cref="IPdfOcrService"/>. Register an
    /// <see cref="IPdfOcrEngine"/> separately (e.g. <c>AddTesseractOcr()</c>
    /// from Muonroi.Pdf.Ocr.Tesseract).
    /// </summary>
    public static IServiceCollection AddPdfOcr(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddPdfRasterizer();
        services.TryAddSingleton<IPdfOcrService, PdfOcrService>();
        return services;
    }

    /// <summary>Registers the OCR pipeline with a specific engine type.</summary>
    public static IServiceCollection AddPdfOcr<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TEngine>(
        this IServiceCollection services)
        where TEngine : class, IPdfOcrEngine
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IPdfOcrEngine, TEngine>();
        return services.AddPdfOcr();
    }
}
