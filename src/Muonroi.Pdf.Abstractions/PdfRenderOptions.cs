namespace Muonroi.Pdf.Abstractions;

/// <summary>
/// Per-call rendering options. Independent of any singleton configuration; safe to vary per request.
/// </summary>
/// <remarks>
/// Tenant context flows ambiently via <c>ITenantContext</c> resolved from DI — do not
/// thread a tenant identifier through this options record.
/// </remarks>
public sealed record PdfRenderOptions
{
    /// <summary>Target page size. Default <see cref="PdfPageSize.A4"/>.</summary>
    public PdfPageSize PageSize { get; init; } = PdfPageSize.A4;

    /// <summary>Page orientation. Default <see cref="PdfOrientation.Portrait"/>.</summary>
    public PdfOrientation Orientation { get; init; } = PdfOrientation.Portrait;

    /// <summary>Page margins in millimetres. Default 10 mm uniform.</summary>
    public PdfMargins Margins { get; init; } = PdfMargins.Default10mm;

    /// <summary>
    /// Uniform content scale. The document (body and running header/footer) is laid out on a
    /// virtual page of <c>page size / Zoom</c> and painted onto the real page scaled by
    /// <c>Zoom</c>; the physical page size and margins do not change. Default <c>1</c>
    /// (1 CSS px = 0.75 pt). Use about <c>0.8</c> to reproduce wkhtmltopdf/DinkToPdf output,
    /// whose page stream applies a 0.8 scale (1 CSS px ≈ 0.6 pt). Valid range: (0, 10].
    /// </summary>
    public float Zoom { get; init; } = 1f;

    /// <summary>
    /// Shrink a document whose laid-out content is wider than the printable width, like
    /// wkhtmltopdf/DinkToPdf <c>EnableIntelligentShrinking</c>. The document is laid out again on a
    /// wider virtual page and painted with a smaller scale than <see cref="Zoom"/>, never below
    /// <see cref="MinZoom"/>. Each document of a multi-page render shrinks on its own. Default
    /// <c>false</c>.
    /// </summary>
    public bool ShrinkToFit { get; init; }

    /// <summary>
    /// Smallest scale <see cref="ShrinkToFit"/> may apply. Default <c>0.5</c>, the limit of
    /// wkhtmltopdf's intelligent shrinking. Valid range: (0, 10].
    /// </summary>
    public float MinZoom { get; init; } = 0.5f;

    /// <summary>Optional running header.</summary>
    public PdfHeaderFooter? Header { get; init; }

    /// <summary>Optional running footer.</summary>
    public PdfHeaderFooter? Footer { get; init; }

    /// <summary>Optional plain-text watermark behind the content on every printed page.</summary>
    public PdfWatermark? Watermark { get; init; }

    /// <summary>Optional centered image behind the content, resolved through the normal image pipeline.</summary>
    public PdfImageWatermark? ImageWatermark { get; init; }

    /// <summary>Include page and element warnings in the render result. No field values are recorded.</summary>
    public bool EnablePrintDiagnostics { get; init; }

    /// <summary>
    /// When <see langword="true"/>, abort rendering with a <see cref="Exceptions.PdfFormatException"/>
    /// (rule <c>FONT-MISSING-GLYPH</c>) if any shaped codepoint has no glyph in its resolved font,
    /// instead of rendering it as <c>.notdef</c>. Missing glyphs are always reported as
    /// <c>font.missing-glyph</c> warnings in <see cref="PdfRenderResult.Diagnostics"/> regardless of
    /// this option and of <see cref="EnablePrintDiagnostics"/>. Default <see langword="false"/>.
    /// </summary>
    public bool ThrowOnMissingGlyphs { get; init; }

    /// <summary>Embed distinct available font variants before falling back to synthetic styling.</summary>
    public bool PreferNativeFontStyles { get; init; }

    /// <summary>Source HTML encoding. Default UTF-8.</summary>
    public string DefaultEncoding { get; init; } = "utf-8";

    /// <summary>
    /// User stylesheet appended after document stylesheets. Cascade order matches CSS spec
    /// (author origin), unlike wkhtmltopdf which placed it last regardless of specificity.
    /// </summary>
    public string? UserStyleSheet { get; init; }

    /// <summary>
    /// CSS subset policy. When null, the engine uses the policy registered via DI;
    /// in absence of a registered policy, <c>DefaultStrictPolicy</c> applies.
    /// </summary>
    public IPdfCssPolicy? Policy { get; init; }

    /// <summary>
    /// Per-call font resolver override. When null, the engine uses the resolver registered via DI.
    /// </summary>
    public IFontResolver? FontResolver { get; init; }

    /// <summary>
    /// Per-call font fallback provider: faces consulted after the CSS <c>font-family</c> stack
    /// for codepoints no stack family covers (CJK, Arabic, …). Merged ahead of any
    /// <see cref="IFontFallbackProvider"/> registrations from DI. Only faces that text actually
    /// resolves to are subset and embedded.
    /// </summary>
    public IFontFallbackProvider? FontFallbackProvider { get; init; }

    /// <summary>
    /// Per-call resource resolver override. When null, the engine uses the resolver registered via DI.
    /// </summary>
    public IResourceResolver? ResourceResolver { get; init; }

    /// <summary>
    /// Correlation identifier emitted in telemetry tags. Not used for tenant scoping (use <c>ITenantContext</c>).
    /// </summary>
    public string? CorrelationId { get; init; }

    /// <summary>
    /// Template identifier emitted in telemetry tags (hashed, no content). Optional but recommended.
    /// </summary>
    public string? TemplateId { get; init; }

    /// <summary>Optional ISO 32000 AES-128/AES-256 password encryption and permission settings.</summary>
    public PdfEncryptionOptions? Encryption { get; init; }

    /// <summary>Optional archival PDF/A conformance level (e.g. <see cref="PdfAConformance.PdfA2b"/>).</summary>
    public PdfAConformance Conformance { get; init; } = PdfAConformance.None;

    /// <summary>
    /// Optional files embedded as associated files (catalog <c>/AF</c> +
    /// <c>/Names /EmbeddedFiles</c>). Arbitrary files require
    /// <see cref="PdfAConformance.PdfA3b"/>/<see cref="PdfAConformance.PdfA3u"/>,
    /// <see cref="PdfAConformance.PdfA4f"/> or no PDF/A claim;
    /// <see cref="PdfAConformance.PdfA2b"/> rejects attachments and base
    /// <see cref="PdfAConformance.PdfA4"/>/<see cref="PdfAConformance.PdfA4e"/>
    /// only accept attachments that are themselves PDF/A conforming
    /// (part 1, 2 or 4 identification). Empty/null = none.
    /// </summary>
    public IReadOnlyList<PdfAttachment>? Attachments { get; init; }

    /// <summary>
    /// Optional Factur-X 1.0 / ZUGFeRD 2.x hybrid e-invoice packaging: embeds the
    /// caller-supplied invoice XML as <c>factur-x.xml</c> in a PDF/A-3 document.
    /// Implies PDF/A-3 (upgrades <see cref="PdfAConformance.None"/> to
    /// <see cref="PdfAConformance.PdfA3b"/>; rejects <see cref="PdfAConformance.PdfA2b"/>).
    /// </summary>
    public PdfFacturXOptions? FacturX { get; init; }

    /// <summary>
    /// When <see langword="true"/>, emits PDF/UA-1 tagged structure (<c>/StructTreeRoot</c>, <c>/MarkInfo</c>,
    /// <c>/ParentTree</c>, <c>BDC</c>/<c>EMC</c> marked content, and <c>pdfuaid:part=1</c> XMP metadata).
    /// Kept for backward compatibility; prefer <see cref="UaConformance"/>. When both are set,
    /// <see cref="UaConformance"/> wins.
    /// </summary>
    public bool EnableTaggedPdf { get; init; }

    /// <summary>
    /// Accessible tagged-PDF level (<see cref="PdfUaConformance.PdfUa1"/> /
    /// <see cref="PdfUaConformance.PdfUa2"/>). Setting this implies tagged output
    /// regardless of <see cref="EnableTaggedPdf"/>. PDF/UA-2 requires an explicit
    /// document language and title in <see cref="Metadata"/>, alternative text on
    /// images, and header cells in data tables — violations abort with a typed
    /// <see cref="Exceptions.PdfFormatException"/> instead of fabricating values.
    /// </summary>
    public PdfUaConformance UaConformance { get; init; } = PdfUaConformance.None;

    /// <summary>
    /// Print-exchange level. <see cref="PdfXConformance.PdfX4"/> emits the basic
    /// ISO 15930-7 envelope (PDF 1.6, <c>pdfxid:GTS_PDFXVersion</c> XMP + Info,
    /// <c>/GTS_PDFX</c> output intent with embedded ICC, TrimBox/BleedBox on every
    /// page, no encryption). Cannot combine with PDF/A, PDF/UA-2, attachments,
    /// Factur-X, signatures or form fields.
    /// </summary>
    public PdfXConformance XConformance { get; init; } = PdfXConformance.None;

    /// <summary>Output writer buffering/compression mode. Default: <see cref="PdfWriterMode.Buffered"/>.</summary>
    public PdfWriterMode WriterMode { get; init; } = PdfWriterMode.Buffered;

    /// <summary>Optional document metadata (<c>/Info</c> and XMP metadata stream).</summary>
    public PdfDocumentMetadata? Metadata { get; init; }

    /// <summary>Optional PAdES-B/T/LT or PKCS#7 digital signature settings.</summary>
    public PdfSignatureOptions? Signature { get; init; }

    /// <summary>
    /// Optional fillable AcroForm fields (text / check box / radio group / drop-down),
    /// placed at absolute page positions or anchored to HTML placeholders
    /// (<see cref="PdfFormField.AnchoredTo"/>). Emitted as widget annotations plus a catalog
    /// <c>/AcroForm</c> dictionary; composes with <see cref="Signature"/> (the signature
    /// field joins the same <c>/Fields</c> array). Empty/null = no form fields and the
    /// output is byte-identical to renders without this option.
    /// </summary>
    public IReadOnlyList<PdfFormField>? FormFields { get; init; }
}

/// <summary>A single centered line of plain text on every page, scaled down to fit.</summary>
/// <param name="Text">The watermark label.</param>
/// <param name="FontSizePt">Maximum physical type size in points.</param>
/// <param name="AngleDegrees">Clockwise rotation in degrees.</param>
/// <param name="Color">CSS color for the watermark text.</param>
public sealed record PdfWatermark(string Text, float FontSizePt = 54f, float AngleDegrees = -35f, string Color = "#d5d9de");

/// <summary>A centered image with preserved aspect ratio on each page.</summary>
/// <param name="Source">Image data URI or a resource URI accepted by the configured resolver.</param>
/// <param name="WidthMm">Maximum printed width in millimetres.</param>
/// <param name="Opacity">Opacity from zero (transparent) to one (opaque).</param>
public sealed record PdfImageWatermark(string Source, float WidthMm = 70f, float Opacity = 0.15f);
