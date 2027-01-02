// Typed Pdf* exceptions are the public error contract for untrusted-input parsing.
#pragma warning disable MSTD0001, MSTD0002
using Muonroi.Pdf.Rasterizer.Internal;

namespace Muonroi.Pdf.Rasterizer;

/// <summary>Options for <see cref="PdfRasterizer"/>.</summary>
public sealed record PdfRasterizeOptions
{
    /// <summary>Render resolution in dots per inch. Default 150.</summary>
    public double Dpi { get; init; } = 150;

    /// <summary>
    /// Supersampling factor for anti-aliasing (1 = none, 2 = 2x2, 4 = 4x4).
    /// Default 2. Higher values cost quadratically more time/memory.
    /// </summary>
    public int Supersample { get; init; } = 2;

    /// <summary>Background color as (R,G,B,A) bytes. Default opaque white.</summary>
    public (byte R, byte G, byte B, byte A) Background { get; init; } = (255, 255, 255, 255);

    /// <summary>Maximum accepted input size in bytes. Default 256 MiB.</summary>
    public long MaxFileBytes { get; init; } = 256L * 1024 * 1024;

    /// <summary>Maximum pixels per rendered page (before supersampling). Default 100 MP.</summary>
    public long MaxPixels { get; init; } = 100_000_000;
}

/// <summary>One rasterized page: RGBA pixels (row-major, top-left origin).</summary>
public sealed record RasterizedPage(
    int PageIndex, int Width, int Height, byte[] Rgba,
    double PageWidthPoints, double PageHeightPoints, double Dpi)
{
    /// <summary>Encode as PNG (RGBA8).</summary>
    public byte[] ToPng() => PngCodec.EncodeRgba(Rgba, Width, Height);

    /// <summary>RGB triplets (alpha dropped), e.g. for SSIM comparison.</summary>
    public byte[] ToRgb()
    {
        var rgb = new byte[Width * Height * 3];
        for (int i = 0, j = 0; i < Rgba.Length; i += 4, j += 3)
        {
            rgb[j] = Rgba[i];
            rgb[j + 1] = Rgba[i + 1];
            rgb[j + 2] = Rgba[i + 2];
        }
        return rgb;
    }
}

/// <summary>PDF page rasterizer abstraction (pure-managed implementation: <see cref="PdfRasterizer"/>).</summary>
public interface IPdfRasterizer
{
    /// <summary>Rasterize one page (0-based index).</summary>
    Task<RasterizedPage> RasterizePageAsync(byte[] pdf, int pageIndex,
        PdfRasterizeOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Rasterize every page.</summary>
    Task<IReadOnlyList<RasterizedPage>> RasterizeAllPagesAsync(byte[] pdf,
        PdfRasterizeOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Page count without rendering.</summary>
    int GetPageCount(byte[] pdf);
}

/// <summary>
/// Pure-managed PDF page rasterizer: parses the document, interprets each
/// page content stream (paths, clipping, color spaces, ExtGState alpha,
/// form/image XObjects, inline images, axial/radial shading, tiling patterns)
/// and renders text from embedded TrueType glyph outlines, falling back to
/// bundled Liberation outlines for non-embedded standard-14/CFF fonts.
/// Zero third-party dependencies; NativeAOT compatible.
/// </summary>
/// <remarks>
/// v1 limits (honest): encrypted input must be decrypted first via
/// <c>PdfManipulator</c>; progressive JPEG, JPX/JBIG2/CCITT images, mesh
/// shadings (flat fallback), blend modes other than Normal, ExtGState soft
/// masks/transparency groups and optional-content visibility are not
/// reproduced exactly. See the package README for the full list.
/// </remarks>
public sealed class PdfRasterizer : IPdfRasterizer
{
    /// <inheritdoc/>
    public int GetPageCount(byte[] pdf)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        return PdfDoc.Open(pdf, new PdfRasterizeOptions().MaxFileBytes).Pages.Count;
    }

    /// <inheritdoc/>
    public Task<RasterizedPage> RasterizePageAsync(byte[] pdf, int pageIndex,
        PdfRasterizeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new PdfRasterizeOptions();
        PdfDoc doc = PdfDoc.Open(pdf, options.MaxFileBytes);
        if (pageIndex < 0 || pageIndex >= doc.Pages.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(pageIndex), pageIndex,
                $"Page index must be within 0..{doc.Pages.Count - 1}.");
        }
        return Task.FromResult(RenderPage(doc, pageIndex, options));
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<RasterizedPage>> RasterizeAllPagesAsync(byte[] pdf,
        PdfRasterizeOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pdf);
        options ??= new PdfRasterizeOptions();
        PdfDoc doc = PdfDoc.Open(pdf, options.MaxFileBytes);
        var pages = new List<RasterizedPage>(doc.Pages.Count);
        for (int i = 0; i < doc.Pages.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            pages.Add(RenderPage(doc, i, options));
        }
        return Task.FromResult<IReadOnlyList<RasterizedPage>>(pages);
    }

    private static RasterizedPage RenderPage(PdfDoc doc, int pageIndex, PdfRasterizeOptions options)
    {
        PdfPageInfo page = doc.Pages[pageIndex];
        double[] crop = page.CropBox ?? page.MediaBox;
        double cropWidth = Math.Abs(crop[2] - crop[0]);
        double cropHeight = Math.Abs(crop[3] - crop[1]);
        int rotate = ((page.Rotate % 360) + 360) % 360;
        bool swapped = rotate is 90 or 270;
        double displayWidth = (swapped ? cropHeight : cropWidth) * page.UserUnit;
        double displayHeight = (swapped ? cropWidth : cropHeight) * page.UserUnit;
        double scale = options.Dpi / 72.0;
        int width = Math.Max(1, (int)Math.Round(displayWidth * scale));
        int height = Math.Max(1, (int)Math.Round(displayHeight * scale));
        if ((long)width * height > options.MaxPixels)
            throw new PdfInputLimitException("rasterizer.pixels", "MaxPixels",
                (long)width * height, options.MaxPixels);
        int supersample = Math.Clamp(options.Supersample, 1, 4);
        // Supersampled pixel buffer is pooled and returned on Dispose after
        // downsampling; at SS=1 the pixel buffer is handed to the caller.
        using var canvas = new Canvas(width * supersample, height * supersample,
            poolPixels: supersample > 1);
        (byte br, byte bg, byte bb, byte ba) = options.Background;
        canvas.Clear(new RgbaColor(br / 255.0, bg / 255.0, bb / 255.0, ba / 255.0));

        double s = scale * supersample * page.UserUnit;
        double x0 = Math.Min(crop[0], crop[2]), y0 = Math.Min(crop[1], crop[3]);
        // Page space (y up) -> display (u right, v up) -> device (y down).
        Matrix pageToDisplay = rotate switch
        {
            90 => new Matrix(0, -1, 1, 0, -y0, cropWidth + x0),
            180 => new Matrix(-1, 0, 0, -1, cropWidth + 2 * x0, cropHeight + 2 * y0),
            270 => new Matrix(0, 1, -1, 0, cropHeight + y0, -x0),
            _ => new Matrix(1, 0, 0, 1, -x0, -y0),
        };
        // Verify 90: u = 0*x + 1*y - y0 ; v = -1*x + 0*y + cropWidth + x0. OK.
        // 270: u = -y + cropHeight + y0 ; v = x - x0. OK.
        var displayToDevice = new Matrix(s, 0, 0, -s, 0, displayHeight / page.UserUnit * s);
        Matrix initialCtm = displayToDevice.Concat(pageToDisplay);

        var interpreter = new ContentInterpreter(doc, canvas, initialCtm);
        PdfDictVal? resources = doc.ResolveDict(page.Resources);
        interpreter.Execute(doc.ContentBytes(page.Dict.Get("Contents")), resources);
        byte[] rgba = canvas.Downsample(supersample);
        return new RasterizedPage(pageIndex, width, height, rgba,
            displayWidth, displayHeight, options.Dpi);
    }
}

/// <summary>Dependency-injection registration for the rasterizer.</summary>
public static class PdfRasterizerServiceCollectionExtensions
{
    /// <summary>Registers <see cref="IPdfRasterizer"/> (singleton, stateless).</summary>
    public static IServiceCollection AddPdfRasterizer(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<IPdfRasterizer, PdfRasterizer>();
        return services;
    }
}

/// <summary>PNG encode/decode helpers (pure-managed, RGBA8).</summary>
public static class PdfPngCodec
{
    /// <summary>Encode RGBA pixels as PNG.</summary>
    public static byte[] Encode(byte[] rgba, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        return PngCodec.EncodeRgba(rgba, width, height);
    }

    /// <summary>
    /// Decode a PNG to RGBA pixels. Supports gray/RGB/palette/gray+alpha/RGBA
    /// at 1/2/4/8/16 bits per component, non-interlaced.
    /// </summary>
    public static (byte[] Rgba, int Width, int Height) Decode(byte[] png)
    {
        ArgumentNullException.ThrowIfNull(png);
        return PngCodec.Decode(png);
    }
}

/// <summary>Baseline JPEG decode helper (pure-managed).</summary>
public static class PdfJpegCodec
{
    /// <summary>
    /// Decode a baseline DCT JPEG to RGBA pixels (grayscale, YCbCr, Adobe
    /// CMYK/YCCK; chroma upsampling). Progressive JPEG throws
    /// <see cref="PdfFormatException"/> in v1.
    /// </summary>
    public static (byte[] Rgba, int Width, int Height) Decode(byte[] jpeg)
    {
        ArgumentNullException.ThrowIfNull(jpeg);
        return JpegDecoder.Decode(jpeg);
    }
}
