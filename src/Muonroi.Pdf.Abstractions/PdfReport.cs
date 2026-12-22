using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace Muonroi.Pdf.Abstractions;

/// <summary>Horizontal alignment of a report column.</summary>
public enum PdfReportAlign
{
    /// <summary>Left aligned (default for text).</summary>
    Left = 0,

    /// <summary>Center aligned.</summary>
    Center = 1,

    /// <summary>Right aligned (typical for numbers).</summary>
    Right = 2,
}

/// <summary>
/// Aggregate computed over a column for each group subtotal and the grand total.
/// Aggregates are computed in the core model (not by the HTML layer) from the raw
/// cell values; only numeric cell values (int/long/decimal/double/float/…) take
/// part — nulls and non-numeric values are skipped, except <see cref="Count"/>
/// which counts rows.
/// </summary>
public enum PdfAggregateFunction
{
    /// <summary>No aggregate; the subtotal/grand-total cell stays empty.</summary>
    None = 0,

    /// <summary>Sum of numeric values.</summary>
    Sum = 1,

    /// <summary>Number of detail rows.</summary>
    Count = 2,

    /// <summary>Mean of numeric values.</summary>
    Average = 3,

    /// <summary>Smallest numeric value.</summary>
    Minimum = 4,

    /// <summary>Largest numeric value.</summary>
    Maximum = 5,
}

/// <summary>One detail column of a master-detail report.</summary>
public sealed record PdfReportColumn
{
    /// <summary>Column header text (repeated at the top of every page the table spans).</summary>
    public string Header { get; init; } = string.Empty;

    /// <summary>Cell alignment. Default <see cref="PdfReportAlign.Left"/>.</summary>
    public PdfReportAlign Align { get; init; } = PdfReportAlign.Left;

    /// <summary>Aggregate for subtotal/grand-total rows. Default <see cref="PdfAggregateFunction.None"/>.</summary>
    public PdfAggregateFunction Aggregate { get; init; } = PdfAggregateFunction.None;

    /// <summary>
    /// .NET format string applied to cell values and aggregates when they are
    /// <see cref="IFormattable"/> (e.g. <c>"N0"</c>, <c>"#,##0"</c>, <c>"dd/MM/yyyy"</c>).
    /// </summary>
    public string? Format { get; init; }

    /// <summary>Optional column width as a percentage of the table width (1–100).</summary>
    public double? WidthPercent { get; init; }
}

/// <summary>One label/value pair of the master (header) section, e.g. customer, date, invoice no.</summary>
public sealed record PdfReportMasterField(string Label, string Value);

/// <summary>One detail row: raw cell values, one per column, in column order.</summary>
public sealed record PdfReportRow(IReadOnlyList<object?> Cells);

/// <summary>
/// One group of detail rows sharing a group key, with its computed subtotals
/// (one entry per column; null where the column has no aggregate or no numeric data).
/// An ungrouped report has a single group with a null <see cref="Key"/>.
/// Groups nest: a group with <see cref="Children"/> is an intermediate level
/// (its <see cref="Rows"/> is empty and its subtotals aggregate every descendant
/// detail row); a leaf group carries the detail <see cref="Rows"/> directly.
/// </summary>
public sealed record PdfReportGroup
{
    /// <summary>Group key text; null for an ungrouped report.</summary>
    public string? Key { get; init; }

    /// <summary>Group header label shown above the group's rows; null hides the header row.</summary>
    public string? Label { get; init; }

    /// <summary>Zero-based nesting level (0 = outermost group; ungrouped = 0).</summary>
    public int Level { get; init; }

    /// <summary>
    /// Detail rows in input order. Only leaf groups carry rows; intermediate
    /// groups aggregate through <see cref="Children"/> instead.
    /// </summary>
    public IReadOnlyList<PdfReportRow> Rows { get; init; } = Array.Empty<PdfReportRow>();

    /// <summary>Nested sub-groups (next grouping level), in first-appearance order.</summary>
    public IReadOnlyList<PdfReportGroup> Children { get; init; } = Array.Empty<PdfReportGroup>();

    /// <summary>
    /// Computed subtotal per column over every descendant detail row
    /// (see <see cref="PdfAggregateFunction"/>).
    /// </summary>
    public IReadOnlyList<decimal?> Subtotals { get; init; } = Array.Empty<decimal?>();

    /// <summary>True when this group has nested sub-groups instead of direct rows.</summary>
    public bool IsIntermediate => Children.Count > 0;

    /// <summary>Total detail rows in this group including all descendants.</summary>
    public int RowCount => Rows.Count + Children.Sum(c => c.RowCount);

    /// <summary>Depth of this subtree: 1 for a leaf group, +1 per nesting level below.</summary>
    public int Depth => Children.Count == 0 ? 1 : 1 + Children.Max(c => c.Depth);
}

/// <summary>
/// Built master-detail report model: a master header section (title + label/value
/// fields), grouped detail rows with per-group subtotals, and a grand-total row.
/// Build it with <see cref="PdfReportBuilder{T}"/> and render it through the normal
/// pipeline via <c>IMPdfService.RenderReportAsync</c> / <c>MPdf.RenderReportAsync</c>
/// (in Muonroi.Pdf), which compile the model to HTML — a repeating <c>&lt;thead&gt;</c>,
/// keep-together group/subtotal rows, optional page break per group — and run the
/// existing parse → layout → paginate → write pipeline, so running page
/// header/footer, encryption, signing and AcroForm fields all compose as usual.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "Standalone OSS package — idiomatic .NET InvalidOperationException for a malformed report model.")]
public sealed record PdfReportDocument
{
    /// <summary>Report title (master heading). Null/empty hides it.</summary>
    public string? Title { get; init; }

    /// <summary>Optional subtitle under the title.</summary>
    public string? Subtitle { get; init; }

    /// <summary>Master-section label/value pairs shown above the detail table.</summary>
    public IReadOnlyList<PdfReportMasterField> MasterFields { get; init; } =
        Array.Empty<PdfReportMasterField>();

    /// <summary>Detail columns, in display order. At least one is required.</summary>
    public IReadOnlyList<PdfReportColumn> Columns { get; init; } = Array.Empty<PdfReportColumn>();

    /// <summary>Groups of detail rows, in first-appearance order of their key.</summary>
    public IReadOnlyList<PdfReportGroup> Groups { get; init; } = Array.Empty<PdfReportGroup>();

    /// <summary>Computed grand total per column (null where not applicable).</summary>
    public IReadOnlyList<decimal?> GrandTotals { get; init; } = Array.Empty<decimal?>();

    /// <summary>Total number of detail rows across all groups.</summary>
    public int RowCount { get; init; }

    /// <summary>Running page header repeated on every page (explicit render options win over this).</summary>
    public PdfHeaderFooter? PageHeader { get; init; }

    /// <summary>Running page footer repeated on every page (explicit render options win over this).</summary>
    public PdfHeaderFooter? PageFooter { get; init; }

    /// <summary>Show a subtotal row after each group. Default true (grouped reports only).</summary>
    public bool ShowSubtotals { get; init; } = true;

    /// <summary>Show the grand-total row at the end of the table. Default true.</summary>
    public bool ShowGrandTotal { get; init; } = true;

    /// <summary>Label of each subtotal row. Default "Tổng phụ".</summary>
    public string SubtotalLabel { get; init; } = "Tổng phụ";

    /// <summary>Label of the grand-total row. Default "Tổng cộng".</summary>
    public string GrandTotalLabel { get; init; } = "Tổng cộng";

    /// <summary>
    /// Start each outermost group (except the first) on a new page. Default false.
    /// Nested sub-groups never force a page break by themselves.
    /// </summary>
    public bool GroupPageBreakBefore { get; init; }

    /// <summary>
    /// Repeat the active group header rows (every nesting level) under the column
    /// header at the top of continuation pages, so a group spanning pages stays
    /// identified. Default true. The header row itself is never duplicated when
    /// the page break lands exactly on it.
    /// </summary>
    public bool RepeatGroupHeaders { get; init; } = true;

    /// <summary>
    /// Number of grouping levels (0 = ungrouped, 1 = single-level grouping,
    /// 2–3 = nested groups).
    /// </summary>
    public int GroupDepth =>
        Groups.Any(g => g.Key is not null) ? Groups.Max(g => g.Depth) : 0;

    /// <summary>Repeat the column header row at the top of continuation pages. Default true.</summary>
    public bool RepeatColumnHeader { get; init; } = true;

    /// <summary>Text shown instead of detail rows when the report has no data.</summary>
    public string EmptyText { get; init; } = "Không có dữ liệu";

    /// <summary>
    /// Culture name used for cell/aggregate formatting (e.g. <c>"vi-VN"</c>).
    /// Null = invariant culture.
    /// </summary>
    public string? CultureName { get; init; }

    internal CultureInfo Culture =>
        CultureName is { } name && name.Trim().Length > 0
            ? CultureInfo.GetCultureInfo(name)
            : CultureInfo.InvariantCulture;

    /// <summary>
    /// Compiles the model to the HTML fed into the rendering pipeline.
    /// All model text is HTML-escaped — data values can never inject markup.
    /// Exposed for inspection/testing; rendering normally goes through
    /// <c>RenderReportAsync</c> so header/footer merging is handled for you.
    /// </summary>
    public string ToHtml()
    {
        if (Columns.Count == 0)
            throw new InvalidOperationException("PdfReportDocument requires at least one column.");

        CultureInfo culture = Culture;
        var sb = new StringBuilder(4096);
        sb.Append("<html><head><meta charset=\"utf-8\"/><style>");
        sb.Append(ReportCss);
        sb.Append("</style></head><body>");

        if (!string.IsNullOrWhiteSpace(Title))
            sb.Append("<h1 class=\"mr-title\">").Append(Escape(Title)).Append("</h1>");
        if (!string.IsNullOrWhiteSpace(Subtitle))
            sb.Append("<p class=\"mr-subtitle\">").Append(Escape(Subtitle)).Append("</p>");

        if (MasterFields.Count > 0)
        {
            sb.Append("<table class=\"mr-master\"><tbody>");
            foreach (PdfReportMasterField field in MasterFields)
            {
                sb.Append("<tr><th>").Append(Escape(field.Label)).Append("</th><td>")
                  .Append(Escape(field.Value)).Append("</td></tr>");
            }
            sb.Append("</tbody></table>");
        }

        sb.Append("<table class=\"mr-detail\">");
        AppendColumnHeader(sb, inHead: RepeatColumnHeader);

        bool grouped = Groups.Any(g => g.Key is not null);
        bool firstGroup = true;
        foreach (PdfReportGroup group in Groups)
        {
            sb.Append("<tbody>");
            if (!RepeatColumnHeader && firstGroup)
                AppendColumnHeaderRow(sb);
            AppendGroup(sb, group, grouped, culture,
                pageBreakBefore: GroupPageBreakBefore && !firstGroup,
                keyPath: Array.Empty<string>());
            sb.Append("</tbody>");
            firstGroup = false;
        }

        if (ShowGrandTotal && RowCount > 0)
        {
            sb.Append("<tfoot>");
            AppendTotalRow(sb, "mr-grand", GrandTotalLabel, GrandTotals, culture);
            sb.Append("</tfoot>");
        }

        sb.Append("</table></body></html>");
        return sb.ToString();
    }

    // Depth-first group rendering: header row, then children (or detail rows),
    // then this level's subtotal — so subtotals close innermost-first and the
    // outermost subtotal is the last row of the group. The data-mr-* attributes
    // are the contract with the layout/pagination/export layers:
    //   data-mr-row="group|detail|subtotal" + data-mr-level="N"
    // lets the paginator repeat active group headers on continuation pages,
    // keep header/subtotal bands from orphaning, and lets the Excel exporter
    // sum detail rows only (never double-counting nested subtotals).
    private void AppendGroup(
        StringBuilder sb, PdfReportGroup group, bool grouped, CultureInfo culture,
        bool pageBreakBefore, IReadOnlyList<string> keyPath)
    {
        string level = group.Level.ToString(CultureInfo.InvariantCulture);
        IReadOnlyList<string> path = group.Key is null
            ? keyPath
            : keyPath.Concat(new[] { group.Key }).ToArray();

        if (group.Label is not null)
        {
            // break-after:avoid keeps the header with the next row (sub-group
            // header or first detail row); the paginator walks the whole chain
            // of consecutive avoid-bands so nested headers never orphan.
            string breakStyle = pageBreakBefore
                ? "break-before:page;break-after:avoid;"
                : "break-after:avoid;";
            string indent = group.Level > 0
                ? "padding-left:" + (6 + group.Level * 14).ToString(CultureInfo.InvariantCulture) + "px;"
                : string.Empty;
            string repeatAttr = RepeatGroupHeaders ? " data-mr-repeat-group=\"1\"" : string.Empty;
            sb.Append("<tr class=\"mr-group mr-group-l").Append(level)
              .Append("\" data-mr-row=\"group\" data-mr-level=\"").Append(level).Append('"')
              .Append(repeatAttr)
              .Append("><td colspan=\"")
              .Append(Columns.Count.ToString(CultureInfo.InvariantCulture))
              .Append("\" data-mr-row=\"group\" data-mr-level=\"").Append(level).Append('"')
              .Append(repeatAttr)
              .Append(" style=\"").Append(breakStyle).Append(indent).Append("\">")
              .Append(Escape(group.Label)).Append("</td></tr>");
        }

        if (group.RowCount == 0 && RowCount == 0)
        {
            sb.Append("<tr class=\"mr-empty\"><td colspan=\"")
              .Append(Columns.Count.ToString(CultureInfo.InvariantCulture))
              .Append("\">").Append(Escape(EmptyText)).Append("</td></tr>");
        }

        foreach (PdfReportGroup child in group.Children)
            AppendGroup(sb, child, grouped, culture, pageBreakBefore: false, path);

        foreach (PdfReportRow row in group.Rows)
        {
            sb.Append("<tr class=\"mr-row\" data-mr-row=\"detail\">");
            for (int c = 0; c < Columns.Count; c++)
            {
                object? value = c < row.Cells.Count ? row.Cells[c] : null;
                sb.Append("<td class=\"").Append(AlignClass(Columns[c].Align))
                  .Append("\" data-mr-row=\"detail\">")
                  .Append(Escape(FormatValue(value, Columns[c], culture))).Append("</td>");
            }
            sb.Append("</tr>");
        }

        if (grouped && ShowSubtotals && group.RowCount > 0)
        {
            AppendTotalRow(sb, "mr-subtotal mr-subtotal-l" + level,
                SubtotalLabelFor(path), group.Subtotals, culture,
                rowKind: "subtotal", level: group.Level);
        }
    }

    // Single-level reports keep the historic "Tổng phụ — <key>" label; nested
    // subtotals carry the full key path ("Tổng phụ — Điện tử / Laptop") so a
    // sub-group key repeated under different parents stays unambiguous.
    private string SubtotalLabelFor(IReadOnlyList<string> keyPath) =>
        keyPath.Count == 0
            ? SubtotalLabel
            : SubtotalLabel + " — " + string.Join(" / ", keyPath);

    private void AppendColumnHeader(StringBuilder sb, bool inHead)
    {
        if (!inHead) return;
        sb.Append("<thead>");
        AppendColumnHeaderRow(sb);
        sb.Append("</thead>");
    }

    private void AppendColumnHeaderRow(StringBuilder sb)
    {
        sb.Append("<tr class=\"mr-head\">");
        foreach (PdfReportColumn column in Columns)
        {
            sb.Append("<th class=\"").Append(AlignClass(column.Align)).Append('"');
            if (column.WidthPercent is { } width && width > 0)
            {
                sb.Append(" style=\"width:")
                  .Append(width.ToString("0.##", CultureInfo.InvariantCulture)).Append("%;\"");
            }
            sb.Append('>').Append(Escape(column.Header)).Append("</th>");
        }
        sb.Append("</tr>");
    }

    // The label spans the columns before the first aggregated column (at least one),
    // so put a text column first if the first column itself is aggregated.
    private void AppendTotalRow(
        StringBuilder sb, string cssClass, string label,
        IReadOnlyList<decimal?> totals, CultureInfo culture,
        string rowKind = "grand", int level = -1)
    {
        int firstAggregate = Columns.Count;
        for (int c = 0; c < Columns.Count; c++)
        {
            if (Columns[c].Aggregate != PdfAggregateFunction.None) { firstAggregate = c; break; }
        }
        int labelSpan = Math.Max(1, firstAggregate);
        string levelAttr = level >= 0
            ? " data-mr-level=\"" + level.ToString(CultureInfo.InvariantCulture) + "\""
            : string.Empty;

        sb.Append("<tr class=\"").Append(cssClass)
          .Append("\" data-mr-row=\"").Append(rowKind).Append('"').Append(levelAttr).Append('>');
        sb.Append("<td class=\"mr-total-label\" data-mr-row=\"").Append(rowKind).Append('"')
          .Append(levelAttr)
          .Append(" style=\"break-before:avoid;\" colspan=\"")
          .Append(labelSpan.ToString(CultureInfo.InvariantCulture)).Append("\">")
          .Append(Escape(label)).Append("</td>");
        for (int c = labelSpan; c < Columns.Count; c++)
        {
            decimal? total = c < totals.Count ? totals[c] : null;
            sb.Append("<td class=\"").Append(AlignClass(Columns[c].Align))
              .Append("\" data-mr-row=\"").Append(rowKind).Append('"').Append(levelAttr)
              .Append(" style=\"break-before:avoid;\">");
            if (total is { } value)
                sb.Append(Escape(FormatAggregate(value, Columns[c], culture)));
            sb.Append("</td>");
        }
        sb.Append("</tr>");
    }

    internal static string FormatValue(object? value, PdfReportColumn column, CultureInfo culture)
    {
        switch (value)
        {
            case null: return string.Empty;
            case string s: return s;
            case bool b: return b ? "true" : "false";
            case IFormattable formattable:
                return formattable.ToString(column.Format, culture);
            default:
                return value.ToString() ?? string.Empty;
        }
    }

    private static string FormatAggregate(decimal value, PdfReportColumn column, CultureInfo culture)
    {
        string? format = column.Format
            ?? (column.Aggregate == PdfAggregateFunction.Count ? "N0" : null);
        return value.ToString(format, culture);
    }

    private static string AlignClass(PdfReportAlign align) => align switch
    {
        PdfReportAlign.Center => "mr-c",
        PdfReportAlign.Right => "mr-r",
        _ => "mr-l",
    };

    internal static string Escape(string? text)
    {
        if (text is null || text.Length == 0) return string.Empty;
        var sb = new StringBuilder(text.Length);
        foreach (char ch in text)
        {
            switch (ch)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\'': sb.Append("&#39;"); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }

    // border-collapse:separate + border-spacing:0 keeps the report renderable under
    // DefaultStrictPolicy (which forbids collapse) as well as LegacyPrintPolicy.
    // break-after/before:avoid on group/subtotal cells is honoured by the paginator
    // (keeps a group header with its first row and a total with the preceding row).
    private const string ReportCss =
        "html,body{margin:0;padding:0;}" +
        "body{font-family:\"Liberation Sans\",Arial,sans-serif;font-size:12px;color:#111111;}" +
        ".mr-title{font-size:18px;margin:0 0 4px 0;}" +
        ".mr-subtitle{font-size:12px;color:#444444;margin:0 0 10px 0;}" +
        ".mr-master{border-collapse:separate;border-spacing:0;margin:0 0 12px 0;}" +
        ".mr-master th{text-align:left;font-weight:bold;padding:2px 12px 2px 0;}" +
        ".mr-master td{padding:2px 0;}" +
        ".mr-detail{width:100%;border-collapse:separate;border-spacing:0;table-layout:fixed;}" +
        ".mr-detail th,.mr-detail td{border-bottom:1px solid #cccccc;padding:4px 6px;}" +
        ".mr-head th{background-color:#eeeeee;border-bottom:2px solid #888888;font-weight:bold;}" +
        ".mr-group td{background-color:#e8e8e8;font-weight:bold;break-after:avoid;}" +
        ".mr-group-l1 td{background-color:#f2f2f2;font-size:11px;}" +
        ".mr-group-l2 td{background-color:#f8f8f8;font-size:11px;font-weight:normal;font-style:italic;}" +
        ".mr-subtotal-l1 td{border-top:1px dashed #aaaaaa;font-weight:normal;}" +
        ".mr-subtotal-l2 td{border-top:1px dotted #bbbbbb;font-weight:normal;font-style:italic;}" +
        ".mr-row td{break-inside:avoid;}" +
        ".mr-subtotal td{font-weight:bold;border-top:1px solid #888888;break-before:avoid;}" +
        ".mr-grand td{font-weight:bold;border-top:2px solid #333333;break-before:avoid;}" +
        ".mr-total-label{text-align:right;}" +
        ".mr-empty td{text-align:center;color:#666666;padding:12px 6px;}" +
        ".mr-l{text-align:left;}.mr-c{text-align:center;}.mr-r{text-align:right;}";
}
