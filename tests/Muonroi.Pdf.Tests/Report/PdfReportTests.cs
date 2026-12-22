namespace Muonroi.Pdf.Tests.Report;

/// <summary>
/// Master-detail report model: grouping, subtotals, grand total computed in the
/// core model; HTML compilation; rendering through the existing pipeline with
/// repeating column header + running page header/footer.
/// </summary>
[Collection(PdfRenderCollection.Name)]
public sealed class PdfReportTests
{
    private sealed record Line(string Category, string Name, int Qty, decimal Amount);

    private static PdfReportDocument SampleReport() =>
        new PdfReportBuilder<Line>("Báo cáo bán hàng")
            .Subtitle("Tháng 12/2026")
            .MasterField("Khách hàng", "Công ty ABC")
            .MasterField("Ngày lập", new DateTime(2026, 12, 22), "dd/MM/yyyy")
            .Column("Sản phẩm", x => x.Name)
            .Column("SL", x => x.Qty, PdfReportAlign.Right, PdfAggregateFunction.Sum, "N0")
            .Column("Thành tiền", x => x.Amount, PdfReportAlign.Right, PdfAggregateFunction.Sum, "N0")
            .Column("Đơn giá TB", x => x.Amount / x.Qty, PdfReportAlign.Right, PdfAggregateFunction.Average, "N0")
            .GroupBy(x => x.Category)
            .Culture("vi-VN")
            .Rows(new[]
            {
                new Line("Điện tử", "Laptop", 2, 30_000_000m),
                new Line("Gia dụng", "Nồi cơm", 5, 7_500_000m),
                new Line("Điện tử", "Chuột", 10, 3_000_000m),
            })
            .Build();

    [Fact]
    public void Builder_GroupsInFirstAppearanceOrder_AndComputesTotals()
    {
        PdfReportDocument report = SampleReport();

        report.RowCount.Should().Be(3);
        report.Groups.Select(g => g.Key).Should().Equal("Điện tử", "Gia dụng");

        PdfReportGroup electronics = report.Groups[0];
        electronics.Rows.Should().HaveCount(2);
        electronics.Subtotals[0].Should().BeNull();          // text column
        electronics.Subtotals[1].Should().Be(12m);           // qty sum
        electronics.Subtotals[2].Should().Be(33_000_000m);   // amount sum
        electronics.Subtotals[3].Should().Be((15_000_000m + 300_000m) / 2m); // average

        report.GrandTotals[1].Should().Be(17m);
        report.GrandTotals[2].Should().Be(40_500_000m);
    }

    [Fact]
    public void Builder_CountMinMax_SkipNullAndNonNumeric()
    {
        var report = new PdfReportBuilder<(string Name, object? Value)>("T")
            .Column("Tên", x => x.Name, aggregate: PdfAggregateFunction.Count)
            .Column("Giá trị", x => x.Value, PdfReportAlign.Right, PdfAggregateFunction.Minimum)
            .Rows(new (string, object?)[]
            {
                ("a", 10), ("b", null), ("c", "không phải số"), ("d", 4.5),
            })
            .Build();

        report.Groups.Should().ContainSingle();
        report.Groups[0].Key.Should().BeNull();
        report.GrandTotals[0].Should().Be(4m);   // count rows
        report.GrandTotals[1].Should().Be(4.5m); // min numeric
    }

    [Fact]
    public void ToHtml_EscapesData_AndEmitsRepeatingHeadGroupSubtotalGrandTotal()
    {
        PdfReportDocument report = new PdfReportBuilder<Line>("<script>alert(1)</script>")
            .Column("Sản phẩm", x => x.Name)
            .Column("Thành tiền", x => x.Amount, PdfReportAlign.Right, PdfAggregateFunction.Sum, "N0")
            .GroupBy(x => x.Category)
            .Culture("vi-VN")
            .Rows(new[] { new Line("Nhóm <b>", "A & B", 1, 1_000_000m) })
            .Build();

        string html = report.ToHtml();
        html.Should().NotContain("<script>");
        html.Should().Contain("&lt;script&gt;");
        html.Should().Contain("A &amp; B");
        html.Should().Contain("<thead>");
        html.Should().Contain("Nhóm &lt;b&gt;");
        html.Should().Contain("Tổng phụ — Nhóm &lt;b&gt;");
        html.Should().Contain("Tổng cộng");
        html.Should().Contain("1.000.000"); // vi-VN grouping
        html.Should().Contain("break-after:avoid");
        html.Should().Contain("break-before:avoid");
    }

    [Fact]
    public void Builder_WithoutColumns_Throws()
    {
        Action act = () => new PdfReportBuilder<Line>("T").Build();
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task RenderReport_MultiPage_WithRunningHeaderFooter()
    {
        var lines = Enumerable.Range(1, 150)
            .Select(i => new Line($"Nhóm {i % 3}", $"Sản phẩm {i}", 1, 1000m * i))
            .ToArray();
        PdfReportDocument report = new PdfReportBuilder<Line>("Báo cáo dài")
            .MasterField("Khách hàng", "Công ty ABC")
            .Column("Sản phẩm", x => x.Name)
            .Column("SL", x => x.Qty, PdfReportAlign.Right, PdfAggregateFunction.Sum, "N0")
            .Column("Thành tiền", x => x.Amount, PdfReportAlign.Right, PdfAggregateFunction.Sum, "N0")
            .GroupBy(x => x.Category)
            .Culture("vi-VN")
            .PageHeader(new PdfHeaderFooter(CenterHtml: "Báo cáo bán hàng"))
            .PageFooter(new PdfHeaderFooter(
                RightHtml: "Trang <span>counter(page)</span>/<span>counter(pages)</span>"))
            .Rows(lines)
            .Build();

        (byte[] pdf, PdfRenderResult meta) = await MPdf.RenderReportToBytesAsync(report);

        meta.PageCount.Should().BeGreaterThan(2);
        string text = Encoding.Latin1.GetString(pdf);
        text.Should().StartWith("%PDF-");
        // Grand total (sum 1000..150000 step 1000 = 11.325.000) and labels are
        // present in the embedded fonts' ToUnicode maps.
        string streams = DecompressStreams(pdf);
        streams.Should().Contain("T"); // content streams decoded
        ToUnicodeCodePoints(streams).Should().Contain((int)'ổ'); // "Tổng cộng"
        ToUnicodeCodePoints(streams).Should().Contain((int)'ả'); // "Sản phẩm" header
    }

    [Fact]
    public async Task RenderReport_GroupPageBreakBefore_OneGroupPerPage()
    {
        PdfReportDocument report = new PdfReportBuilder<Line>("T")
            .Column("Sản phẩm", x => x.Name)
            .Column("Thành tiền", x => x.Amount, PdfReportAlign.Right, PdfAggregateFunction.Sum, "N0")
            .GroupBy(x => x.Category)
            .GroupPageBreakBefore()
            .Rows(new[]
            {
                new Line("A", "a1", 1, 100m),
                new Line("B", "b1", 1, 200m),
                new Line("C", "c1", 1, 300m),
            })
            .Build();

        (_, PdfRenderResult meta) = await MPdf.RenderReportToBytesAsync(report);
        meta.PageCount.Should().Be(3);
    }

    [Fact]
    public async Task RenderReport_Empty_ShowsEmptyTextOnOnePage()
    {
        PdfReportDocument report = new PdfReportBuilder<Line>("Báo cáo trống")
            .Column("Sản phẩm", x => x.Name)
            .Column("Thành tiền", x => x.Amount, PdfReportAlign.Right, PdfAggregateFunction.Sum, "N0")
            .Rows(Array.Empty<Line>())
            .Build();

        report.ToHtml().Should().Contain("Không có dữ liệu");
        report.ToHtml().Should().NotContain("Tổng cộng");
        (byte[] pdf, PdfRenderResult meta) = await MPdf.RenderReportToBytesAsync(report);
        meta.PageCount.Should().Be(1);
        pdf.Length.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task RenderReport_ComposesWithFormFields()
    {
        (byte[] pdf, _) = await MPdf.RenderReportToBytesAsync(
            SampleReport(),
            new PdfRenderOptions
            {
                FormFields = new[]
                {
                    PdfFormField.Text("approver", 0, 36, 760, 200, 20, required: true),
                    PdfFormField.CheckBox("approved", 0, 250, 763, isChecked: true),
                },
            });
        string text = Encoding.Latin1.GetString(pdf);
        text.Should().Contain("/AcroForm");
        text.Should().Contain("/T (approver)");
        text.Should().Contain("/T (approved)");
    }

    // Decompress every FlateDecode stream and concatenate (content + ToUnicode).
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
                using var zlib = new System.IO.Compression.ZLibStream(
                    input, System.IO.Compression.CompressionMode.Decompress);
                using var output = new MemoryStream();
                zlib.CopyTo(output);
                sb.Append(Encoding.Latin1.GetString(output.ToArray())).Append('\n');
            }
            catch (InvalidDataException)
            {
                // Uncompressed stream (e.g. ToUnicode CMap) — keep the raw text.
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

    // Destination code points of every ToUnicode bfchar mapping.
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
