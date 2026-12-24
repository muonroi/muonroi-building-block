using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Muonroi.Pdf.Abstractions;

/// <summary>
/// Friendly builder for a master-detail report over detail rows of type
/// <typeparamref name="T"/>: master header fields, repeating detail rows,
/// optional grouping with subtotals, and a grand total. Aggregates are computed
/// here, in the core model — the HTML layer only formats them.
/// </summary>
/// <example>
/// <code>
/// PdfReportDocument report = new PdfReportBuilder&lt;OrderLine&gt;("Báo cáo bán hàng")
///     .MasterField("Khách hàng", order.CustomerName)
///     .Column("Sản phẩm", x =&gt; x.Name)
///     .Column("SL", x =&gt; x.Quantity, PdfReportAlign.Right, PdfAggregateFunction.Sum, "N0")
///     .Column("Thành tiền", x =&gt; x.Amount, PdfReportAlign.Right, PdfAggregateFunction.Sum, "N0")
///     .GroupBy(x =&gt; x.Category)
///     .Culture("vi-VN")
///     .Rows(lines)
///     .Build();
/// (byte[] pdf, _) = await MPdf.RenderReportToBytesAsync(report);
/// </code>
/// </example>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "Standalone OSS package — idiomatic .NET argument/state exceptions for builder misuse.")]
public sealed class PdfReportBuilder<T>
{
    private readonly List<(PdfReportColumn Column, Func<T, object?> Selector)> _columns = new();
    private readonly List<(string Label, object? Value, string? Format)> _masterFields = new();
    private readonly List<T> _rows = new();
    private string? _title;
    private string? _subtitle;
    private readonly List<(Func<T, object?> Key, Func<object?, string>? Label)> _groupLevels = new();
    private PdfHeaderFooter? _pageHeader;
    private PdfHeaderFooter? _pageFooter;
    private bool _showSubtotals = true;
    private bool _showGrandTotal = true;
    private string _subtotalLabel = "Tổng phụ";
    private string _grandTotalLabel = "Tổng cộng";
    private bool _groupPageBreakBefore;
    private bool _repeatColumnHeader = true;
    private bool _repeatGroupHeaders = true;
    private string _emptyText = "Không có dữ liệu";
    private string? _cultureName;

    /// <summary>Creates a builder, optionally with the report title.</summary>
    public PdfReportBuilder(string? title = null) => _title = title;

    /// <summary>Sets the report title (master heading).</summary>
    public PdfReportBuilder<T> Title(string title) { _title = title; return this; }

    /// <summary>Sets the subtitle under the title.</summary>
    public PdfReportBuilder<T> Subtitle(string subtitle) { _subtitle = subtitle; return this; }

    /// <summary>Adds a master-section label/value pair (formatted at Build with the report culture).</summary>
    public PdfReportBuilder<T> MasterField(string label, object? value, string? format = null)
    {
        _masterFields.Add((label, value, format));
        return this;
    }

    /// <summary>
    /// Adds a detail column. <paramref name="selector"/> extracts the raw cell value;
    /// numeric values feed <paramref name="aggregate"/> subtotals/grand total.
    /// </summary>
    public PdfReportBuilder<T> Column(
        string header,
        Func<T, object?> selector,
        PdfReportAlign align = PdfReportAlign.Left,
        PdfAggregateFunction aggregate = PdfAggregateFunction.None,
        string? format = null,
        double? widthPercent = null)
    {
        if (selector is null) throw new ArgumentNullException(nameof(selector));
        if (widthPercent is { } w && (w <= 0 || w > 100))
            throw new ArgumentOutOfRangeException(nameof(widthPercent), "WidthPercent must be in (0, 100].");
        _columns.Add((new PdfReportColumn
        {
            Header = header,
            Align = align,
            Aggregate = aggregate,
            Format = format,
            WidthPercent = widthPercent,
        }, selector));
        return this;
    }

    /// <summary>Maximum supported grouping depth (outermost → innermost).</summary>
    public const int MaxGroupLevels = 5;

    /// <summary>
    /// Adds one grouping level. Call repeatedly for nested groups, outermost
    /// first — e.g. <c>.GroupBy(x =&gt; x.Region).GroupBy(x =&gt; x.Category)
    /// .GroupBy(x =&gt; x.Brand)</c> builds a 3-level report where every level
    /// gets its own header row and subtotal (aggregated over all descendant
    /// rows), plus the grand total. Groups keep first-appearance order at
    /// every level and rows keep input order within a leaf group (sort the
    /// input first if you want sorted groups). <paramref name="labelSelector"/>
    /// customises this level's group header text; default is the key's text.
    /// </summary>
    public PdfReportBuilder<T> GroupBy(
        Func<T, object?> keySelector, Func<object?, string>? labelSelector = null)
    {
        if (keySelector is null) throw new ArgumentNullException(nameof(keySelector));
        if (_groupLevels.Count >= MaxGroupLevels)
            throw new InvalidOperationException(
                $"PdfReportBuilder supports at most {MaxGroupLevels} grouping levels.");
        _groupLevels.Add((keySelector, labelSelector));
        return this;
    }

    /// <summary>Appends detail rows.</summary>
    public PdfReportBuilder<T> Rows(IEnumerable<T> rows)
    {
        if (rows is null) throw new ArgumentNullException(nameof(rows));
        _rows.AddRange(rows);
        return this;
    }

    /// <summary>Appends one detail row.</summary>
    public PdfReportBuilder<T> AddRow(T row) { _rows.Add(row); return this; }

    /// <summary>Running page header repeated on every page (explicit render options win).</summary>
    public PdfReportBuilder<T> PageHeader(PdfHeaderFooter header) { _pageHeader = header; return this; }

    /// <summary>Running page footer repeated on every page (explicit render options win).</summary>
    public PdfReportBuilder<T> PageFooter(PdfHeaderFooter footer) { _pageFooter = footer; return this; }

    /// <summary>Shows/hides per-group subtotal rows (default shown).</summary>
    public PdfReportBuilder<T> ShowSubtotals(bool show = true) { _showSubtotals = show; return this; }

    /// <summary>Shows/hides the grand-total row (default shown).</summary>
    public PdfReportBuilder<T> ShowGrandTotal(bool show = true) { _showGrandTotal = show; return this; }

    /// <summary>Sets the subtotal row label (default "Tổng phụ").</summary>
    public PdfReportBuilder<T> SubtotalLabel(string label) { _subtotalLabel = label; return this; }

    /// <summary>Sets the grand-total row label (default "Tổng cộng").</summary>
    public PdfReportBuilder<T> GrandTotalLabel(string label) { _grandTotalLabel = label; return this; }

    /// <summary>Starts each outermost group except the first on a new page.</summary>
    public PdfReportBuilder<T> GroupPageBreakBefore(bool enabled = true)
    {
        _groupPageBreakBefore = enabled;
        return this;
    }

    /// <summary>Repeats the column header on continuation pages (default true).</summary>
    public PdfReportBuilder<T> RepeatColumnHeader(bool repeat = true)
    {
        _repeatColumnHeader = repeat;
        return this;
    }

    /// <summary>
    /// Repeats the active group headers (all levels) under the column header on
    /// continuation pages (default true).
    /// </summary>
    public PdfReportBuilder<T> RepeatGroupHeaders(bool repeat = true)
    {
        _repeatGroupHeaders = repeat;
        return this;
    }

    /// <summary>Text shown when there are no detail rows.</summary>
    public PdfReportBuilder<T> EmptyText(string text) { _emptyText = text; return this; }

    /// <summary>Culture for number/date formatting, e.g. <c>"vi-VN"</c> (default invariant).</summary>
    public PdfReportBuilder<T> Culture(string cultureName) { _cultureName = cultureName; return this; }

    /// <summary>Computes groups/subtotals/grand totals and returns the immutable model.</summary>
    public PdfReportDocument Build()
    {
        if (_columns.Count == 0)
            throw new InvalidOperationException(
                "PdfReportBuilder requires at least one Column(...) before Build().");

        List<PdfReportGroup> groups = _groupLevels.Count == 0 || _rows.Count == 0
            ? new List<PdfReportGroup> { BuildGroup(key: null, label: null, level: 0, _rows) }
            : BuildLevel(level: 0, _rows);

        return new PdfReportDocument
        {
            Title = _title,
            Subtitle = _subtitle,
            MasterFields = _masterFields.Select(f => new PdfReportMasterField(
                f.Label, FormatMasterValue(f.Value, f.Format))).ToArray(),
            Columns = _columns.Select(c => c.Column).ToArray(),
            Groups = groups,
            GrandTotals = ComputeAggregates(_rows),
            RowCount = _rows.Count,
            PageHeader = _pageHeader,
            PageFooter = _pageFooter,
            ShowSubtotals = _showSubtotals,
            ShowGrandTotal = _showGrandTotal,
            SubtotalLabel = _subtotalLabel,
            GrandTotalLabel = _grandTotalLabel,
            GroupPageBreakBefore = _groupPageBreakBefore,
            RepeatGroupHeaders = _repeatGroupHeaders,
            RepeatColumnHeader = _repeatColumnHeader,
            EmptyText = _emptyText,
            CultureName = _cultureName,
        };
    }

    private string FormatMasterValue(object? value, string? format)
    {
        CultureInfo culture = _cultureName is { } name && name.Trim().Length > 0
            ? CultureInfo.GetCultureInfo(name)
            : CultureInfo.InvariantCulture;
        return value switch
        {
            null => string.Empty,
            string s => s,
            IFormattable f => f.ToString(format, culture),
            _ => value.ToString() ?? string.Empty,
        };
    }

    // Partition rows by this level's key (first-appearance order), then recurse
    // into the next level. Subtotals at every node aggregate the node's full
    // descendant row set, so an outer subtotal always equals the sum of its
    // inner subtotals for Sum/Count (and is recomputed from raw rows for
    // Average/Min/Max, never averaged from child averages).
    private List<PdfReportGroup> BuildLevel(int level, List<T> rows)
    {
        (Func<T, object?> keySelector, Func<object?, string>? labelSelector) = _groupLevels[level];
        var order = new List<string>();
        var buckets = new Dictionary<string, List<T>>(StringComparer.Ordinal);
        foreach (T row in rows)
        {
            string key = KeyText(keySelector(row));
            if (!buckets.TryGetValue(key, out List<T>? list))
            {
                list = new List<T>();
                buckets[key] = list;
                order.Add(key);
            }
            list.Add(row);
        }

        bool isLeafLevel = level == _groupLevels.Count - 1;
        var groups = new List<PdfReportGroup>(order.Count);
        foreach (string key in order)
        {
            string label = labelSelector is not null ? labelSelector(key) : key;
            List<T> bucket = buckets[key];
            groups.Add(isLeafLevel
                ? BuildGroup(key, label, level, bucket)
                : new PdfReportGroup
                {
                    Key = key,
                    Label = label,
                    Level = level,
                    Children = BuildLevel(level + 1, bucket),
                    Subtotals = ComputeAggregates(bucket),
                });
        }
        return groups;
    }

    private PdfReportGroup BuildGroup(string? key, string? label, int level, List<T> rows) => new()
    {
        Key = key,
        Label = label,
        Level = level,
        Rows = rows.Select(r => new PdfReportRow(
            _columns.Select(c => c.Selector(r)).ToArray())).ToArray(),
        Subtotals = ComputeAggregates(rows),
    };

    private decimal?[] ComputeAggregates(IReadOnlyList<T> rows)
    {
        var totals = new decimal?[_columns.Count];
        for (int c = 0; c < _columns.Count; c++)
        {
            PdfAggregateFunction aggregate = _columns[c].Column.Aggregate;
            if (aggregate == PdfAggregateFunction.None) continue;
            if (aggregate == PdfAggregateFunction.Count)
            {
                totals[c] = rows.Count;
                continue;
            }

            decimal sum = 0m, min = 0m, max = 0m;
            int numericCount = 0;
            foreach (T row in rows)
            {
                if (!TryToDecimal(_columns[c].Selector(row), out decimal value)) continue;
                if (numericCount == 0 || value < min) min = value;
                if (numericCount == 0 || value > max) max = value;
                sum += value;
                numericCount++;
            }
            if (numericCount == 0) continue;
            totals[c] = aggregate switch
            {
                PdfAggregateFunction.Sum => sum,
                PdfAggregateFunction.Average => sum / numericCount,
                PdfAggregateFunction.Minimum => min,
                PdfAggregateFunction.Maximum => max,
                _ => null,
            };
        }
        return totals;
    }

    internal static bool TryToDecimal(object? value, out decimal result)
    {
        result = 0m;
        switch (value)
        {
            case null:
            case bool:
            case string:
            case DateTime:
            case DateTimeOffset:
                return false;
            case decimal d: result = d; return true;
            case double db when double.IsNaN(db) || double.IsInfinity(db): return false;
            case float f when float.IsNaN(f) || float.IsInfinity(f): return false;
            case IConvertible convertible:
                try
                {
                    result = convertible.ToDecimal(CultureInfo.InvariantCulture);
                    return true;
                }
                catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
                {
                    return false;
                }
            default:
                return false;
        }
    }

    private static string KeyText(object? key) => key switch
    {
        null => string.Empty,
        string s => s,
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => key.ToString() ?? string.Empty,
    };
}
