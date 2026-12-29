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

/// <summary>
/// Page segmentation mode (Tesseract --psm values). Exposed engine-neutrally;
/// engines that do not support a mode may ignore it.
/// </summary>
public enum PdfOcrPageSegmentationMode
{
    /// <summary>Orientation/script detection only, no OCR (psm 0).</summary>
    OrientationAndScriptDetectionOnly = 0,
    /// <summary>Automatic segmentation with OSD (psm 1).</summary>
    AutomaticWithOsd = 1,
    /// <summary>Automatic segmentation, no OSD, no OCR (psm 2).</summary>
    AutomaticNoOsdNoOcr = 2,
    /// <summary>Fully automatic segmentation, no OSD (psm 3, engine default).</summary>
    FullyAutomatic = 3,
    /// <summary>Single column of text of variable sizes (psm 4).</summary>
    SingleColumnVariableSizes = 4,
    /// <summary>Uniform block of vertically aligned text (psm 5).</summary>
    UniformBlockVerticalText = 5,
    /// <summary>Uniform block of text (psm 6). Good for table regions.</summary>
    UniformBlock = 6,
    /// <summary>Single text line (psm 7).</summary>
    SingleTextLine = 7,
    /// <summary>Single word (psm 8).</summary>
    SingleWord = 8,
    /// <summary>Single word in a circle (psm 9).</summary>
    SingleWordInCircle = 9,
    /// <summary>Single character (psm 10).</summary>
    SingleCharacter = 10,
    /// <summary>Sparse text, find as much as possible (psm 11).</summary>
    SparseText = 11,
    /// <summary>Sparse text with OSD (psm 12).</summary>
    SparseTextWithOsd = 12,
    /// <summary>Raw line, bypassing Tesseract-specific hacks (psm 13).</summary>
    RawLine = 13,
}

/// <summary>How words below the confidence thresholds are handled.</summary>
public enum PdfOcrConfidenceMode
{
    /// <summary>
    /// Drop words below <see cref="PdfOcrOptions.MinConfidence"/> (the 1.0.0
    /// behavior); remaining words below the low-confidence threshold are
    /// still flagged. Default.
    /// </summary>
    Drop,

    /// <summary>Keep every word; flag low-confidence ones via
    /// <see cref="PdfOcrWord.IsLowConfidence"/> for review queues.</summary>
    Flag,

    /// <summary>Keep every word unflagged (raw engine output).</summary>
    Keep,
}

/// <summary>Options for OCR recognition and the searchable-PDF pipeline.</summary>
public sealed record PdfOcrOptions
{
    /// <summary>Languages to recognize. Default Vietnamese + English.</summary>
    public PdfOcrLanguages Languages { get; init; } =
        PdfOcrLanguages.Vietnamese | PdfOcrLanguages.English;

    /// <summary>
    /// Extra engine language codes passed through verbatim (e.g. "fra",
    /// "chi_sim", "vie_latn"), appended after vie/eng. Set
    /// <see cref="Languages"/> to None to use only these codes. Codes must
    /// match [A-Za-z0-9_-]+; invalid codes throw
    /// <see cref="ArgumentException"/> from <see cref="ResolveLanguageCodes"/>.
    /// </summary>
    public IReadOnlyList<string>? AdditionalLanguageCodes { get; init; }

    /// <summary>Rasterization DPI for PDF pages before OCR. Default 300.</summary>
    public double Dpi { get; init; } = 300;

    /// <summary>Drop words below this confidence (0..100) in
    /// <see cref="PdfOcrConfidenceMode.Drop"/> mode. Default 0 (keep all).</summary>
    public double MinConfidence { get; init; }

    /// <summary>Confidence gating mode. Default Drop (1.0.0 behavior).</summary>
    public PdfOcrConfidenceMode ConfidenceMode { get; init; } = PdfOcrConfidenceMode.Drop;

    /// <summary>
    /// Words below this confidence (0..100) are flagged
    /// <see cref="PdfOcrWord.IsLowConfidence"/>. Default 60.
    /// </summary>
    public double LowConfidenceThreshold { get; init; } = 60;

    /// <summary>
    /// Page segmentation mode; null = engine default (Tesseract: its
    /// configured psm, 3 unless overridden).
    /// </summary>
    public PdfOcrPageSegmentationMode? PageSegmentationMode { get; init; }

    /// <summary>
    /// Image preprocessing (deskew/denoise/contrast/autocrop/upscale/
    /// binarize) applied before recognition. Defaults target degraded
    /// scans; set to <see cref="PdfOcrPreprocessingOptions.None"/> for the
    /// raw 1.0.0 behavior.
    /// </summary>
    public PdfOcrPreprocessingOptions Preprocessing { get; init; } = new();

    /// <summary>0-based pages to process; null = all pages.</summary>
    public IReadOnlyList<int>? PageIndexes { get; init; }

    /// <summary>
    /// Resolved engine language codes: vie/eng from <see cref="Languages"/>
    /// followed by <see cref="AdditionalLanguageCodes"/> (deduplicated).
    /// Falls back to ["eng"] when nothing is selected.
    /// </summary>
    public IReadOnlyList<string> ResolveLanguageCodes()
    {
        var codes = new List<string>();
        if (Languages.HasFlag(PdfOcrLanguages.Vietnamese)) codes.Add("vie");
        if (Languages.HasFlag(PdfOcrLanguages.English)) codes.Add("eng");
        if (AdditionalLanguageCodes is not null)
        {
            foreach (string code in AdditionalLanguageCodes)
            {
                if (string.IsNullOrWhiteSpace(code)
                    || code.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_' && c != '-'))
                    throw new ArgumentException(
                        $"Invalid OCR language code '{code}'. Expected [A-Za-z0-9_-]+.",
                        nameof(AdditionalLanguageCodes));
                if (!codes.Contains(code)) codes.Add(code);
            }
        }
        return codes.Count == 0 ? ["eng"] : codes;
    }
}

/// <summary>An image handed to an OCR engine: PNG bytes plus geometry.</summary>
public sealed record PdfOcrImage(byte[] Png, int Width, int Height, double Dpi);

/// <summary>Axis-aligned box in image pixel coordinates (top-left origin).</summary>
public sealed record PdfOcrBox(int X, int Y, int Width, int Height);

/// <summary>One recognized word with its box and confidence (0..100).</summary>
public sealed record PdfOcrWord(
    string Text, PdfOcrBox Box, double Confidence,
    int BlockIndex = 0, int ParagraphIndex = 0, int LineIndex = 0)
{
    /// <summary>
    /// True when confidence gating flagged this word as low-confidence
    /// (below <see cref="PdfOcrOptions.LowConfidenceThreshold"/>). Route
    /// flagged words to human review instead of trusting them blindly.
    /// </summary>
    public bool IsLowConfidence { get; init; }
}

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

    /// <summary>Words flagged low-confidence by confidence gating.</summary>
    public IReadOnlyList<PdfOcrWord> LowConfidenceWords =>
        Words.Where(w => w.IsLowConfidence).ToArray();

    /// <summary>Layout lines grouped by word geometry.</summary>
    public IReadOnlyList<PdfOcrLine> Lines => PdfOcrLayoutAnalyzer.GetLines(this);

    /// <summary>Layout blocks (paragraphs/regions) grouped by geometry.</summary>
    public IReadOnlyList<PdfOcrBlock> Blocks => PdfOcrLayoutAnalyzer.GetBlocks(this);
}

/// <summary>OCR result for one PDF page.</summary>
public sealed record PdfOcrPageResult(
    int PageIndex, double PageWidthPoints, double PageHeightPoints,
    int ImageWidth, int ImageHeight, double Dpi, PdfOcrResult Result)
{
    /// <summary>Skew angle (degrees) detected/corrected by preprocessing; 0 if none.</summary>
    public double DeskewAngleDegrees { get; init; }

    /// <summary>Size of the image actually handed to the engine (after
    /// preprocessing); equals ImageWidth/ImageHeight when disabled.</summary>
    public int PreprocessedWidth { get; init; }

    /// <summary>See <see cref="PreprocessedWidth"/>.</summary>
    public int PreprocessedHeight { get; init; }
}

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
