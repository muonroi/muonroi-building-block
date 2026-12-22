namespace Muonroi.Pdf.Internal.Export;

/// <summary>Format-neutral document model extracted from the shared HTML DOM.</summary>
internal sealed class DocumentModel
{
    internal string? Title { get; set; }
    internal List<DocumentBlock> Blocks { get; } = new();
    internal int TableCount => Blocks.OfType<TableBlock>().Count();
    internal int DataRowCount => Blocks.OfType<TableBlock>().Sum(t => t.DataRows.Count);
}

internal abstract record DocumentBlock;

/// <summary>Heading h1–h6.</summary>
internal sealed record HeadingBlock(int Level, IReadOnlyList<DocumentRun> Runs) : DocumentBlock;

/// <summary>Paragraph, optionally a list item.</summary>
internal sealed record ParagraphBlock(
    IReadOnlyList<DocumentRun> Runs,
    bool IsListItem = false,
    bool OrderedList = false) : DocumentBlock;

/// <summary>Table with distinct header, data and footer (total) row groups.</summary>
internal sealed record TableBlock(
    IReadOnlyList<DocumentRun>? Caption,
    IReadOnlyList<IReadOnlyList<DocumentCell>> HeaderRows,
    IReadOnlyList<IReadOnlyList<DocumentCell>> DataRows,
    IReadOnlyList<IReadOnlyList<DocumentCell>> FooterRows) : DocumentBlock
{
    internal IEnumerable<IReadOnlyList<DocumentCell>> AllRows =>
        HeaderRows.Concat(DataRows).Concat(FooterRows);
}

/// <summary>One table cell. Text may contain '\n' from &lt;br&gt;.</summary>
internal sealed record DocumentCell(
    IReadOnlyList<DocumentRun> Runs,
    int ColSpan = 1,
    int RowSpan = 1,
    string? Align = null,
    // Report row kind from data-mr-row ("detail" | "group" | "subtotal" |
    // "grand"); null for ordinary HTML tables. Lets the Excel exporter sum
    // detail rows only instead of double-counting group subtotals.
    string? RowKind = null)
{
    internal string Text => string.Concat(Runs.Select(r => r.Text));
}

/// <summary>Inline run with basic character formatting.</summary>
internal sealed record DocumentRun(string Text, bool Bold = false, bool Italic = false, bool Underline = false);

internal static class DocumentRuns
{
    internal static string PlainText(IReadOnlyList<DocumentRun> runs) =>
        string.Concat(runs.Select(r => r.Text));

    internal static bool IsBlank(IReadOnlyList<DocumentRun> runs) =>
        runs.All(r => string.IsNullOrWhiteSpace(r.Text));
}
