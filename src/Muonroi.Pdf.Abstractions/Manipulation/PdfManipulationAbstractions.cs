#pragma warning disable CS1591
namespace Muonroi.Pdf.Abstractions.Manipulation;

/// <summary>Safety limits for parsing existing (untrusted) PDF files.</summary>
public sealed record PdfManipulationLimits
{
    public long MaxFileBytes { get; init; } = 100L * 1024 * 1024;
    public int MaxObjects { get; init; } = 200_000;
    public long MaxDecompressedStreamBytes { get; init; } = 64L * 1024 * 1024;
    public double MaxDecompressionRatio { get; init; } = 200;
    public int MaxRecursionDepth { get; init; } = 64;
    public int MaxPages { get; init; } = 10_000;
}

public sealed record PdfPageInfo(int Index, double WidthPoints, double HeightPoints, int Rotation);

public sealed record PdfDocumentInfo(
    int PageCount,
    IReadOnlyList<PdfPageInfo> Pages,
    bool IsEncrypted,
    string? Title,
    string? Author,
    string? Creator,
    string? Producer);

/// <summary>1-based inclusive page range, e.g. pages 2-4.</summary>
public readonly record struct PdfPageRange(int FromPage, int ToPage)
{
    public static PdfPageRange Single(int page) => new(page, page);
    public static PdfPageRange All => new(1, int.MaxValue);
}

/// <summary>Rectangle in PDF points, origin at top-left of the page (unrotated).</summary>
public readonly record struct PdfRect(double X, double Y, double Width, double Height);

public sealed record PdfRedactionRegion(int PageIndex, PdfRect Rect);

public sealed record PdfRedactOptions
{
    public bool ScrubMetadata { get; init; } = true;
    public bool RemoveAnnotationsOnRedactedPages { get; init; } = true;
}

public sealed record PdfOverlayOptions
{
    /// <summary>0-based target page indexes; null = all pages.</summary>
    public IReadOnlyList<int>? TargetPageIndexes { get; init; }
    public double X { get; init; }
    public double Y { get; init; }
    /// <summary>Scale factor applied to overlay page size.</summary>
    public double Scale { get; init; } = 1.0;
}
