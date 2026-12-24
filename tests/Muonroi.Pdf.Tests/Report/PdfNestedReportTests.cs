using System.IO.Compression;
using Muonroi.Pdf.Export;

namespace Muonroi.Pdf.Tests.Report;

/// <summary>
/// Nested (multi-level) master-detail grouping: GroupBy called repeatedly
/// builds a group tree with a subtotal per level, group headers repeat on
/// continuation pages, and header/subtotal bands never orphan. Excel export
/// of the same HTML must sum detail rows only.
/// </summary>
[Collection(PdfRenderCollection.Name)]
public sealed class PdfNestedReportTests
{
    private sealed record Sale(string Region, string Category, string Brand, string Name, int Qty, decimal Amount);

    private static PdfReportDocument ThreeLevelReport() =>
        new PdfReportBuilder<Sale>("Báo cáo bán hàng theo khu vực")
            .Column("Sản phẩm", x => x.Name)
            .Column("SL", x => x.Qty, PdfReportAlign.Right, PdfAggregateFunction.Sum, "N0")
            .Column("Thành tiền", x => x.Amount, PdfReportAlign.Right, PdfAggregateFunction.Sum, "N0")
            .Column("Đơn giá TB", x => x.Amount / x.Qty, PdfReportAlign.Right, PdfAggregateFunction.Average, "N0")
            .GroupBy(x => x.Region, k => $"Khu vực: {k}")
            .GroupBy(x => x.Category, k => $"Nhóm hàng: {k}")
            .GroupBy(x => x.Brand)
            .Culture("vi-VN")
            .Rows(new[]
            {
                new Sale("Miền Bắc", "Điện tử", "Acer", "Laptop Acer", 2, 30_000_000m),
                new Sale("Miền Nam", "Điện tử", "Acer", "Laptop Acer", 1, 15_000_000m),
                new Sale("Miền Bắc", "Điện tử", "Dell", "Laptop Dell", 3, 60_000_000m),
                new Sale("Miền Bắc", "Gia dụng", "Sunhouse", "Nồi cơm", 5, 7_500_000m),
                new Sale("Miền Bắc", "Điện tử", "Acer", "Chuột Acer", 10, 3_000_000m),
            })
            .Build();

    [Fact]
    public void Builder_ThreeLevels_TreeSubtotalsAndGrandTotal()
    {
        PdfReportDocument report = ThreeLevelReport();

        report.GroupDepth.Should().Be(3);
        report.RowCount.Should().Be(5);
        report.Groups.Select(g => g.Key).Should().Equal("Miền Bắc", "Miền Nam");

        PdfReportGroup north = report.Groups[0];
        north.Level.Should().Be(0);
        north.IsIntermediate.Should().BeTrue();
        north.RowCount.Should().Be(4);
        north.Subtotals[2].Should().Be(100_500_000m); // 30+60+7.5+3 (triệu)
        north.Children.Select(g => g.Key).Should().Equal("Điện tử", "Gia dụng");

        PdfReportGroup electronics = north.Children[0];
        electronics.Level.Should().Be(1);
        electronics.Subtotals[1].Should().Be(15m);            // qty 2+3+10
        electronics.Subtotals[2].Should().Be(93_000_000m);
        // Average is recomputed from raw rows, never averaged from children:
        // (15.000.000 + 20.000.000 + 300.000) / 3.
        electronics.Subtotals[3].Should().Be((15_000_000m + 20_000_000m + 300_000m) / 3m);
        electronics.Children.Select(g => g.Key).Should().Equal("Acer", "Dell");

        PdfReportGroup acer = electronics.Children[0];
        acer.Level.Should().Be(2);
        acer.IsIntermediate.Should().BeFalse();
        acer.Rows.Should().HaveCount(2); // non-contiguous input rows merge into one leaf
        acer.Subtotals[2].Should().Be(33_000_000m);

        // Outer subtotal = sum of inner subtotals (Sum), grand = sum of outers.
        north.Subtotals[2].Should().Be(
            north.Children.Sum(c => c.Subtotals[2] ?? 0m));
        report.GrandTotals[2].Should().Be(115_500_000m);
        report.GrandTotals[2].Should().Be(
            report.Groups.Sum(g => g.Subtotals[2] ?? 0m));
    }

    [Fact]
    public void ToHtml_NestedHeadersSubtotalsInDepthFirstOrder_WithKeyPathLabels()
    {
        string html = ThreeLevelReport().ToHtml();

        html.Should().Contain("data-mr-row=\"group\" data-mr-level=\"0\"");
        html.Should().Contain("data-mr-row=\"group\" data-mr-level=\"2\"");
        html.Should().Contain("data-mr-repeat-group=\"1\"");
        html.Should().Contain("mr-group-l1");
        html.Should().Contain("mr-subtotal-l2");
        // Subtotal labels carry the full key path when nested.
        html.Should().Contain("Tổng phụ — Miền Bắc / Điện tử / Acer");
        html.Should().Contain("Tổng phụ — Miền Bắc / Điện tử");
        html.Should().Contain("Tổng phụ — Miền Bắc");
        html.Should().Contain("Tổng cộng");

        // Depth-first: Acer subtotal closes before Điện tử, before Miền Bắc.
        int acer = html.IndexOf("Tổng phụ — Miền Bắc / Điện tử / Acer", StringComparison.Ordinal);
        int electronics = html.IndexOf("Tổng phụ — Miền Bắc / Điện tử<", StringComparison.Ordinal);
        int north = html.IndexOf("Tổng phụ — Miền Bắc<", StringComparison.Ordinal);
        acer.Should().BeGreaterThan(0);
        electronics.Should().BeGreaterThan(acer);
        north.Should().BeGreaterThan(electronics);
    }

    [Fact]
    public void Builder_TooManyLevels_Throws()
    {
        var builder = new PdfReportBuilder<Sale>("T")
            .Column("Sản phẩm", x => x.Name);
        for (int i = 0; i < PdfReportBuilder<Sale>.MaxGroupLevels; i++)
            builder.GroupBy(x => x.Region);
        Action act = () => builder.GroupBy(x => x.Brand);
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task RenderNested_MultiPage_HeadersRepeatAndTotalsRender()
    {
        // One outer group, one inner group, many detail rows: the report spans
        // several pages inside a single leaf group, so continuation pages must
        // carry the repeated column header + both group headers (verified
        // structurally in the paginator tests; here the full pipeline renders
        // and the Vietnamese labels reach the embedded font subset).
        var sales = Enumerable.Range(1, 160)
            .Select(i => new Sale("Miền Bắc", "Điện tử", "Acer", $"Sản phẩm {i}", 1, 1000m * i))
            .ToArray();
        PdfReportDocument report = new PdfReportBuilder<Sale>("Báo cáo dài")
            .Column("Sản phẩm", x => x.Name)
            .Column("Thành tiền", x => x.Amount, PdfReportAlign.Right, PdfAggregateFunction.Sum, "N0")
            .GroupBy(x => x.Region, k => $"Khu vực: {k}")
            .GroupBy(x => x.Category, k => $"Nhóm hàng: {k}")
            .Culture("vi-VN")
            .PageFooter(new PdfHeaderFooter(
                RightHtml: "Trang <span>counter(page)</span>/<span>counter(pages)</span>"))
            .Rows(sales)
            .Build();

        (byte[] pdf, PdfRenderResult meta) = await MPdf.RenderReportToBytesAsync(report);

        meta.PageCount.Should().BeGreaterThan(2);
        Encoding.Latin1.GetString(pdf).Should().StartWith("%PDF-");
        // Grand total 1000+…+160000 = 12.880.000 — digits + Vietnamese labels
        // are in the ToUnicode maps of the embedded subsets.
        string streams = DecompressStreams(pdf);
        ToUnicodeCodePoints(streams).Should().Contain((int)'ổ'); // Tổng
        ToUnicodeCodePoints(streams).Should().Contain((int)'ự'); // Khu vực
        ToUnicodeCodePoints(streams).Should().Contain((int)'ệ'); // Điện tử / Việt
    }

    [Fact]
    public async Task RenderNested_GroupPageBreakBefore_AppliesToOutermostOnly()
    {
        PdfReportDocument report = new PdfReportBuilder<Sale>("T")
            .Column("Sản phẩm", x => x.Name)
            .Column("Thành tiền", x => x.Amount, PdfReportAlign.Right, PdfAggregateFunction.Sum, "N0")
            .GroupBy(x => x.Region)
            .GroupBy(x => x.Category)
            .GroupPageBreakBefore()
            .Rows(new[]
            {
                new Sale("A", "X", "b", "a1", 1, 100m),
                new Sale("A", "Y", "b", "a2", 1, 200m),
                new Sale("B", "X", "b", "b1", 1, 300m),
            })
            .Build();

        (_, PdfRenderResult meta) = await MPdf.RenderReportToBytesAsync(report);
        meta.PageCount.Should().Be(2); // one page per region, categories flow
    }

    [Fact]
    public async Task ExportNestedReport_ExcelGrandTotal_SumsDetailRowsOnly()
    {
        // The grand-total SUM must skip group/subtotal rows at every level;
        // a whole-body SUM would count the 115.500.000 total several times.
        (byte[] xlsx, _) = await MDocumentExport.ExportToBytesAsync(
            ThreeLevelReport().ToHtml(), DocumentExportFormat.Xlsx,
            new DocumentExportOptions { Language = "vi-VN" });

        using var zip = new ZipArchive(new MemoryStream(xlsx), ZipArchiveMode.Read);
        ZipArchiveEntry sheet = zip.GetEntry("xl/worksheets/sheet1.xml")!;
        using var reader = new StreamReader(sheet.Open());
        string xml = await reader.ReadToEndAsync();

        Match formula = Regex.Match(xml, @"<f>(SUM\([^<]+\))</f>");
        formula.Success.Should().BeTrue("grand total carries a SUM formula");
        // Multiple disjoint detail ranges (group/subtotal rows break the runs).
        formula.Groups[1].Value.Should().Contain(",");
        xml.Should().Contain("115500000"); // cached grand-total value
        xml.Should().Contain("Tổng phụ — Miền Bắc / Điện tử / Acer");
    }

    [Fact]
    public async Task ExportNestedReport_Word_KeepsNestedLabels()
    {
        (byte[] docx, _) = await MDocumentExport.ExportToBytesAsync(
            ThreeLevelReport().ToHtml(), DocumentExportFormat.Docx,
            new DocumentExportOptions { Language = "vi-VN" });

        using var zip = new ZipArchive(new MemoryStream(docx), ZipArchiveMode.Read);
        ZipArchiveEntry doc = zip.GetEntry("word/document.xml")!;
        using var reader = new StreamReader(doc.Open());
        string xml = await reader.ReadToEndAsync();
        xml.Should().Contain("Khu vực: Miền Bắc");
        xml.Should().Contain("Tổng phụ — Miền Bắc / Điện tử");
        xml.Should().Contain("115.500.000");
    }

    // ── Paginator: repeated group headers + orphan walk-back ────────────────

    private sealed class FakeNode(string? rowKind) : IStyledNode
    {
        public string LocalName => "td";
        public string? TextContent => null;
        public IComputedStyle Style => throw new NotSupportedException();
        public IReadOnlyList<IStyledNode> Children => Array.Empty<IStyledNode>();
        public string? GetAttribute(string name) => name == "data-mr-row" ? rowKind : null;
        public bool IsElement => true;
        public bool IsText => false;
    }

    private static PositionedElement Cell(
        float y, float height, string? kind = null,
        string? breakAfter = null, string? breakBefore = null) => new()
    {
        Position = new Rect(0, y, 100, height),
        Source = new TableCellBox
        {
            PageBreakAfter = breakAfter,
            PageBreakBefore = breakBefore,
            Source = kind is null ? null : new FakeNode(kind),
        },
        RenderedText = kind,
    };

    private static PositionedPageList Paginate(
        List<PositionedElement> elements,
        IReadOnlyList<RepeatRowBand>? repeatRows = null,
        float pageBodyHeight = 100f) =>
        new PaginationEngine().Paginate(
            elements, pageBodyHeight, pageTopMarginPt: 0, pageBottomMarginPt: 0,
            pageWidth: 200, pageHeight: pageBodyHeight, totalPages: 0,
            running: null, tableHeaders: null, repeatRows: repeatRows);

    [Fact]
    public void Paginator_NestedGroupHeaders_RepeatOnContinuationPage()
    {
        // thead-less table: L0 header(0..10), L1 header(10..20), details
        // 20..60, 60..100 (fills page 1), detail 100..130 → page 2 must
        // re-stamp both group headers above the detail row.
        var l0 = Cell(0, 10, "group", breakAfter: "avoid");
        var l1 = Cell(10, 10, "group", breakAfter: "avoid");
        var elements = new List<PositionedElement>
        {
            l0, l1, Cell(20, 40, "detail"), Cell(60, 40, "detail"), Cell(100, 30, "detail"),
        };
        var bands = new[]
        {
            new RepeatRowBand
            {
                Level = 0, StartY = 0, Height = 10, ActiveUntilY = 130,
                Elements = new List<PositionedElement> { l0 },
            },
            new RepeatRowBand
            {
                Level = 1, StartY = 10, Height = 10, ActiveUntilY = 130,
                Elements = new List<PositionedElement> { l1 },
            },
        };

        PositionedPageList result = Paginate(elements, bands);

        result.PageCount.Should().Be(2);
        result.Pages[1].Elements.Should().HaveCount(3);
        result.Pages[1].Elements[0].Position.Y.Should().Be(0);  // L0 repeated
        result.Pages[1].Elements[1].Position.Y.Should().Be(10); // L1 repeated
        result.Pages[1].Elements[2].Position.Y.Should().Be(20); // detail below both
    }

    [Fact]
    public void Paginator_GroupHeaderStartingNewPage_IsNotDuplicated()
    {
        // Detail fills page 1 (0..90); L0 header at 90..100 fits, its detail
        // 100..130 overflows → header chain moves to page 2. The moved header
        // is the real row: the repeat stamp must not add a second copy, but
        // the still-active parent context is the header itself.
        var elements = new List<PositionedElement>
        {
            Cell(0, 90, "detail"),
            Cell(90, 10, "group", breakAfter: "avoid"),
            Cell(100, 30, "detail"),
        };
        var bands = new[]
        {
            new RepeatRowBand
            {
                Level = 0, StartY = 90, Height = 10, ActiveUntilY = 130,
                Elements = new List<PositionedElement> { elements[1] },
            },
        };

        PositionedPageList result = Paginate(elements, bands);

        result.PageCount.Should().Be(2);
        result.Pages[1].Elements.Should().HaveCount(2); // header + detail, no stamp
        result.Pages[1].Elements[0].Position.Y.Should().Be(0);
    }

    [Fact]
    public void Paginator_NestedHeadersChain_NeverOrphansOuterHeader()
    {
        // detail(0..70), L0 header(70..80), L1 header(80..90), detail(90..120
        // overflows): BOTH headers move with the detail row — moving only the
        // L1 band would orphan L0 at the page bottom.
        var elements = new List<PositionedElement>
        {
            Cell(0, 70, "detail"),
            Cell(70, 10, "group", breakAfter: "avoid"),
            Cell(80, 10, "group", breakAfter: "avoid"),
            Cell(90, 30, "detail"),
        };

        PositionedPageList result = Paginate(elements);

        result.PageCount.Should().Be(2);
        result.Pages[0].Elements.Should().ContainSingle();
        result.Pages[1].Elements.Should().HaveCount(3);
        result.Pages[1].Elements[0].Position.Y.Should().Be(0);
    }

    [Fact]
    public void Paginator_SubtotalChain_MovesWithLastDetailRow()
    {
        // detail(0..50), detail(50..80), L1 subtotal(80..90 fits), L0 subtotal
        // (90..105 overflows, break-before:avoid): the whole chain
        // detail+L1+L0 moves, nothing strands alone.
        var elements = new List<PositionedElement>
        {
            Cell(0, 50, "detail"),
            Cell(50, 30, "detail"),
            Cell(80, 10, "subtotal", breakBefore: "avoid"),
            Cell(90, 15, "subtotal", breakBefore: "avoid"),
        };

        PositionedPageList result = Paginate(elements);

        result.PageCount.Should().Be(2);
        result.Pages[0].Elements.Should().ContainSingle();
        result.Pages[1].Elements.Should().HaveCount(3);
    }

    // ── stream helpers (same approach as PdfReportTests) ────────────────────

    private static string DecompressStreams(byte[] pdf)
    {
        var sb = new StringBuilder();
        int pos = 0;
        while (true)
        {
            int start = IndexOf(pdf, "stream\n", pos);
            if (start < 0) break;
            start += "stream\n".Length;
            int end = IndexOf(pdf, "\nendstream", start);
            if (end < 0) break;
            try
            {
                using var input = new MemoryStream(pdf, start, end - start);
                using var zlib = new ZLibStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                zlib.CopyTo(output);
                sb.Append(Encoding.Latin1.GetString(output.ToArray())).Append('\n');
            }
            catch (InvalidDataException)
            {
                sb.Append(Encoding.Latin1.GetString(pdf, start, end - start)).Append('\n');
            }
            pos = end + 1;
        }
        return sb.ToString();
    }

    private static int IndexOf(byte[] haystack, string needle, int from)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(needle);
        for (int i = from; i + bytes.Length <= haystack.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < bytes.Length; j++)
                if (haystack[i + j] != bytes[j]) { match = false; break; }
            if (match) return i;
        }
        return -1;
    }

    private static HashSet<int> ToUnicodeCodePoints(string streams)
    {
        var points = new HashSet<int>();
        foreach (Match m in Regex.Matches(streams, "<[0-9A-Fa-f]{4}>\\s*<([0-9A-Fa-f]{4,})>"))
        {
            string hex = m.Groups[1].Value;
            for (int i = 0; i + 4 <= hex.Length; i += 4)
                points.Add(Convert.ToInt32(hex.Substring(i, 4), 16));
        }
        return points;
    }
}
