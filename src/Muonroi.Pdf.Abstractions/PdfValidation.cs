namespace Muonroi.Pdf.Abstractions;

/// <summary>
/// Conformance profile a PDF file is structurally validated against by
/// <c>Muonroi.Pdf.PdfValidator</c>. The validator performs structural checks
/// (header version, XMP identification, output intent, encryption, embedded
/// files, tagged structure, page boxes, embedded fonts) — it is a fast
/// in-process gate, <b>not</b> a replacement for a full ISO validator such as
/// veraPDF, which also checks content-stream, colour and font-program rules.
/// </summary>
public enum PdfValidationProfile
{
    /// <summary>ISO 19005-2 PDF/A-2b.</summary>
    PdfA2b = 0,

    /// <summary>ISO 19005-3 PDF/A-3b.</summary>
    PdfA3b = 1,

    /// <summary>ISO 19005-3 PDF/A-3u.</summary>
    PdfA3u = 2,

    /// <summary>ISO 19005-4:2020 PDF/A-4 (base profile, no conformance letter).</summary>
    PdfA4 = 3,

    /// <summary>ISO 19005-4:2020 PDF/A-4e (engineering).</summary>
    PdfA4e = 4,

    /// <summary>ISO 19005-4:2020 PDF/A-4f (arbitrary embedded files).</summary>
    PdfA4f = 5,

    /// <summary>ISO 14289-1 PDF/UA-1.</summary>
    PdfUa1 = 6,

    /// <summary>ISO 14289-2:2024 PDF/UA-2.</summary>
    PdfUa2 = 7,

    /// <summary>ISO 15930-7 PDF/X-4:2010 (basic structural profile).</summary>
    PdfX4 = 8
}

/// <summary>Severity of a <see cref="PdfValidationIssue"/>.</summary>
public enum PdfValidationSeverity
{
    /// <summary>Informational observation; does not affect validity.</summary>
    Info = 0,

    /// <summary>Recommended practice not followed; does not affect validity.</summary>
    Warning = 1,

    /// <summary>Profile requirement violated; the report is invalid.</summary>
    Error = 2
}

/// <summary>
/// One structural validation finding. <see cref="Code"/> is a stable,
/// machine-readable rule id (e.g. <c>PDFA4-XMP-REV</c>,
/// <c>PDFUA2-FIGURE-ALT</c>, <c>PDFX4-TRIMBOX</c>) suitable for CI gating and
/// allow-listing; <see cref="Message"/> is the human-readable explanation.
/// </summary>
/// <param name="Code">Stable rule id.</param>
/// <param name="Severity">Finding severity.</param>
/// <param name="Message">Human-readable explanation, including the offending value where relevant.</param>
public sealed record PdfValidationIssue(string Code, PdfValidationSeverity Severity, string Message);

/// <summary>
/// Result of <c>Muonroi.Pdf.PdfValidator.Validate</c>: the profile checked,
/// every structural issue found, and basic document facts. A document is
/// <see cref="IsValid"/> when no <see cref="PdfValidationSeverity.Error"/>
/// issue was reported (warnings and info do not invalidate).
/// </summary>
public sealed record PdfValidationReport
{
    /// <summary>Profile the document was validated against.</summary>
    public PdfValidationProfile Profile { get; init; }

    /// <summary>All findings, in check order. Empty for a clean document.</summary>
    public IReadOnlyList<PdfValidationIssue> Issues { get; init; } = Array.Empty<PdfValidationIssue>();

    /// <summary>Header version string (e.g. <c>2.0</c>), or null when no <c>%PDF-</c> header was found.</summary>
    public string? PdfVersion { get; init; }

    /// <summary>Number of pages found in the page tree (0 when unparseable).</summary>
    public int PageCount { get; init; }

    /// <summary>True when no error-severity issue was reported.</summary>
    public bool IsValid => Issues.All(i => i.Severity != PdfValidationSeverity.Error);

    /// <summary>Number of error-severity issues.</summary>
    public int ErrorCount => Issues.Count(i => i.Severity == PdfValidationSeverity.Error);

    /// <summary>Number of warning-severity issues.</summary>
    public int WarningCount => Issues.Count(i => i.Severity == PdfValidationSeverity.Warning);
}
