namespace Muonroi.Pdf.Export;

/// <summary>
/// Per-call options for HTML → Excel/Word export. Independent of PDF rendering options;
/// the same HTML template can be rendered to PDF and exported to Office formats.
/// </summary>
public sealed record DocumentExportOptions
{
    /// <summary>
    /// Document title written to core properties (and used as the default sheet name
    /// for Excel). When null, the HTML <c>&lt;title&gt;</c> is used if present.
    /// </summary>
    public string? Title { get; init; }

    /// <summary>
    /// Excel sheet name. Sanitised to Excel rules (max 31 chars, no <c>[]:*?/\</c>).
    /// Defaults to <see cref="Title"/>, then the HTML title, then <c>Sheet1</c>.
    /// Ignored for Word export.
    /// </summary>
    public string? SheetName { get; init; }

    /// <summary>
    /// When true (default), table cells whose whole text is a number — including
    /// Vietnamese formatting (<c>1.234.567,89</c>), invariant formatting
    /// (<c>1,234,567.89</c>), percentages and currency amounts (<c>₫</c>, <c>VND</c>,
    /// <c>$</c>, …) — become typed numeric Excel cells instead of text.
    /// </summary>
    public bool DetectNumbers { get; init; } = true;

    /// <summary>
    /// When true (default), a numeric total cell in a table footer (<c>tfoot</c>)
    /// becomes a live <c>SUM</c> formula over the data rows of its column in Excel,
    /// with the authored total kept as the cached value. Ignored for Word export.
    /// </summary>
    public bool TotalsAsFormulas { get; init; } = true;

    /// <summary>
    /// When true (default), table header rows repeat on every printed page
    /// (Excel print titles / Word repeating header row) and Excel freezes panes
    /// below the first table header.
    /// </summary>
    public bool RepeatHeaderRows { get; init; } = true;

    /// <summary>
    /// BCP-47 language tag written into the document (Word <c>w:lang</c>).
    /// Default <c>vi-VN</c>.
    /// </summary>
    public string Language { get; init; } = "vi-VN";
}
