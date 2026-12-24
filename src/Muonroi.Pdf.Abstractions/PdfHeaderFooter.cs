namespace Muonroi.Pdf.Abstractions;

/// <summary>
/// Header or footer content rendered into the page margin box.
/// </summary>
/// <remarks>
/// Supports CSS spec page counters via <c>counter(page)</c> and <c>counter(pages)</c> only.
/// wkhtmltopdf-style tokens such as <c>[page]</c>, <c>[topage]</c>, <c>[date]</c> are not supported —
/// migrate templates to CSS counters or the <see cref="LeftHtml"/> / <see cref="CenterHtml"/> / <see cref="RightHtml"/> fragments.
/// </remarks>
public sealed record PdfHeaderFooter(
    string? LeftHtml = null,
    string? CenterHtml = null,
    string? RightHtml = null,
    double HeightMm = 12,
    bool ShowLine = false)
{
    /// <summary>One HTML fragment across the printable width, mutually exclusive with the three columns.</summary>
    public string? FullWidthHtml { get; init; }

    /// <summary>
    /// Gap in millimetres between the band and the body, like wkhtmltopdf/DinkToPdf
    /// <c>HeaderSettings.Spacing</c> / <c>FooterSettings.Spacing</c>. When set, a header sits in the top
    /// margin with its bottom this far above the body, and a footer in the bottom margin with its top
    /// this far below the body; the margin grows only when the band and the gap do not fit. Null
    /// (default) keeps the band anchored to the page edge.
    /// </summary>
    public double? SpacingMm { get; init; }
}
