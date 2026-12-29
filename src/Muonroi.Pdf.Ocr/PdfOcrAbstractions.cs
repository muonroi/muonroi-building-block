// Typed Pdf* exceptions are the public error contract.
#pragma warning disable MSTD0001, MSTD0002
namespace Muonroi.Pdf.Ocr;

/// <summary>OCR language selection. Engines map these to their own codes (Tesseract: vie/eng).</summary>
[Flags]
public enum PdfOcrLanguages
{
    /// <summary>No language selected (engine default).</summary>
    None = 0,
    /// <summary>Vietnamese.</summary>
    Vietnamese = 1,
    /// <summary>English.</summary>
    English = 2,
}

/// <summary>Options for OCR recognition and the searchable-PDF pipeline.</summary>
public sealed record PdfOcrOptions
{
    /// <summary>Languages to recognize. Default Vietnamese + English.</summary>
    public PdfOcrLanguages Languages { get; init; } =
        PdfOcrLanguages.Vietnamese | PdfOcrLanguages.English;

    /// <summary>Rasterization DPI for PDF pages before OCR. Default 300.</summary>
    public double Dpi { get; init; } = 300;

    /// <summary>Drop words below this confidence (0..100). Default 0 (keep all).</summary>
    public double MinConfidence { get; init; }

    /// <summary>0-based pages to process; null = all pages.</summary>
    public IReadOnlyList<int>? PageIndexes { get; init; }
}

/// <summary>An image handed to an OCR engine: PNG bytes plus geometry.</summary>
public sealed record PdfOcrImage(byte[] Png, int Width, int Height, double Dpi);

/// <summary>Axis-aligned box in image pixel coordinates (top-left origin).</summary>
public sealed record PdfOcrBox(int X, int Y, int Width, int Height);

/// <summary>One recognized word with its box and confidence (0..100).</summary>
public sealed record PdfOcrWord(
    string Text, PdfOcrBox Box, double Confidence,
    int BlockIndex = 0, int ParagraphIndex = 0, int LineIndex = 0);

/// <summary>OCR result for one page image.</summary>
public sealed record PdfOcrResult(IReadOnlyList<PdfOcrWord> Words)
{
    /// <summary>Plain text reconstructed line by line from word boxes.</summary>
    public string Text => string.Join("\n",
        Words.GroupBy(w => (w.BlockIndex, w.ParagraphIndex, w.LineIndex))
            .Select(line => string.Join(" ", line.Select(w => w.Text))));

    /// <summary>Mean word confidence (0..100), 0 when no words.</summary>
    public double MeanConfidence =>
        Words.Count == 0 ? 0 : Words.Average(w => w.Confidence);
}

/// <summary>OCR result for one PDF page.</summary>
public sealed record PdfOcrPageResult(
    int PageIndex, double PageWidthPoints, double PageHeightPoints,
    int ImageWidth, int ImageHeight, double Dpi, PdfOcrResult Result);

/// <summary>
/// Pluggable OCR engine. Implementations recognize one page image and return
/// words with pixel boxes and confidences. The bundled adapter is
/// <c>Muonroi.Pdf.Ocr.Tesseract</c>; cloud OCR services can implement this
/// interface directly.
/// </summary>
public interface IPdfOcrEngine
{
    /// <summary>Recognize text in one page image.</summary>
    Task<PdfOcrResult> RecognizeAsync(PdfOcrImage image, PdfOcrOptions options,
        CancellationToken cancellationToken = default);
}

/// <summary>OCR pipeline: rasterize → recognize → searchable PDF.</summary>
public interface IPdfOcrService
{
    /// <summary>Rasterize and OCR the selected pages of a PDF.</summary>
    Task<IReadOnlyList<PdfOcrPageResult>> OcrPdfAsync(byte[] pdf,
        PdfOcrOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// OCR a (scanned) PDF and return a searchable copy: the original page
    /// content is preserved untouched and an invisible text layer (render
    /// mode 3, positioned over each word) is stamped on top, so text
    /// extraction, search and copy/paste work in any reader.
    /// </summary>
    Task<byte[]> CreateSearchablePdfAsync(byte[] pdf,
        PdfOcrOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Build a searchable PDF directly from page images (PNG or JPEG bytes),
    /// OCR-ing each image and embedding it with an invisible text layer.
    /// </summary>
    Task<byte[]> CreateSearchablePdfFromImagesAsync(
        IReadOnlyList<(byte[] Image, double Dpi)> images,
        PdfOcrOptions? options = null, CancellationToken cancellationToken = default);
}
