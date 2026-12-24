using System.Globalization;
using System.Text.RegularExpressions;
using static Muonroi.Pdf.Tests.Service.BoxModelLayoutTests;

namespace Muonroi.Pdf.Tests.Service;

[Collection(PdfRenderCollection.Name)]
public sealed class TableColumnWidthTests
{
    private const string Red = "1.0000 0.0000 0.0000";
    private const string Blue = "0.0000 0.0000 1.0000";
    private const string Green = "0.0000 1.0000 0.0000";
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAIAAAAmkwkpAAAAEElEQVR42mM4oaEBRwzEcQDRQxGBoNNuZAAAAABJRU5ErkJggg==";
    private const float Px = 0.75f;

    private static async Task<string> RenderAsync(string rows, int width = 200, string prefix = "",
        string bodyAttributes = "", string tableAttributes = "", string tableStyle = "border-collapse:collapse")
    {
        var services = new ServiceCollection();
        services.TryAddSingleton<IPdfCssPolicy, LegacyPrintPolicy>();
        services.AddTestDoubles(PdfServiceTestHarness.ValidConfig());
        services.AddPdf(PdfServiceTestHarness.ValidConfig());
        using ServiceProvider provider = services.BuildServiceProvider();
        var svc = provider.GetRequiredService<IMPdfService>();
        string html = "<html><head><style>@font-face{font-family:serif;src:url(test.ttf);}td{padding:0}</style></head>" +
            $"<body {bodyAttributes}>{prefix}<table {tableAttributes} style='position:relative;{tableStyle};background:#00ff00;width:{width}px'>" +
            rows + "</table></body></html>";
        var (bytes, _) = await svc.RenderToBytesAsync(html, new PdfRenderOptions { TemplateId = PdfServiceTestHarness.TemplateId });
        return InflateStreams(bytes);
    }

    [Theory]
    [InlineData("padding-left:40%", 200)]
    [InlineData("padding-right:40%", 200)]
    [InlineData("padding-left:80px", 280)]
    public async Task SpanningCell_OnlyFixedPaddingRaisesIntrinsicMinimum(string padding, int expectedWidth)
    {
        string pdf = await RenderAsync(
            "<tr><td style='width:60px'></td><td style='width:60px'></td><td style='width:80px'></td></tr>" +
            $"<tr><td colspan='2' style='{padding}'><div style='width:120px;height:12px'></div></td>" +
            "<td><div style='width:80px;height:12px'></div></td></tr>");
        FillRect(pdf, Green).W.Should().BeApproximately(expectedWidth * Px, 0.1f);
    }

    [Fact]
    public async Task PercentageIndent_CannotPushSpanningContentIntoNextColumn()
    {
        string pdf = await RenderAsync(
            "<tr><td style='width:60px'></td><td style='width:60px'></td><td style='width:80px'></td></tr>" +
            "<tr><td colspan='2' style='padding-left:40%;padding-right:10%'>" +
            "<div style='width:120px;height:12px;background:#ff0000'></div></td>" +
            "<td style='background:#0000ff'><div style='width:80px;height:12px'></div></td></tr>");
        var content = FillRect(pdf, Red);
        (content.X + content.W).Should().BeLessThanOrEqualTo(FillRect(pdf, Blue).X + 0.1f);
    }

    [Fact]
    public async Task PercentagePadding_PreservesRatioWithinRemainingWidth()
    {
        string pdf = await RenderAsync(
            "<tr><td colspan='2' style='padding-left:30%;padding-right:10%'>" +
            "<div style='width:160px;height:12px;background:#ff0000'></div></td></tr>" +
            "<tr><td></td><td></td></tr>");
        (FillRect(pdf, Red).X - FillRect(pdf, Green).X).Should().BeApproximately(30 * Px, 0.1f);
    }

    [Theory]
    [InlineData(21, 40)]
    [InlineData(60, 60)]
    public async Task Rowspan_ReservesLargerOfDeclaredAndNaturalHeight(int declared, int expected)
    {
        string pdf = await RenderAsync(
            $"<tr><td rowspan='4' style='height:{declared}px;vertical-align:top;background:#ff0000'>" +
            "<div style='height:20px'>LINE ONE</div><div style='height:20px'>LINE TWO</div></td>" +
            "<td style='height:6px'></td></tr>" +
            string.Concat(Enumerable.Repeat("<tr><td style='height:5px'></td></tr>", 3)) +
            "<tr><td colspan='2' style='height:15px;background:#0000ff'>MARKER</td></tr>");
        var span = FillRect(pdf, Red);
        var marker = FillRect(pdf, Blue);
        span.H.Should().BeApproximately(expected * Px, 0.1f);
        (marker.Y + marker.H).Should().BeApproximately(span.Y, 0.1f);
    }

    [Fact]
    public async Task DenseBorderedPagePreservesEveryStrokeAcrossCompressedChunks()
    {
        const int rows = 20, columns = 12;
        var cells = string.Concat(Enumerable.Repeat("<td style='border:1px solid #ff0000'>A</td>", columns));
        var pdf = await RenderAsync(string.Concat(Enumerable.Repeat($"<tr>{cells}</tr>", rows)), 600);
        pdf.Length.Should().BeGreaterThan(32768);
        Regex.Matches(pdf, Red + " RG").Count.Should().Be(rows * columns);
        Regex.Matches(pdf, " l S").Count.Should().Be(rows * columns * 4);
        Regex.Matches(pdf, "> Tj").Count.Should().Be(rows * columns);
    }

    [Theory]
    [InlineData("width:80px", 40)]
    [InlineData("", 20)]
    public async Task Colspan_GrowsAutoColumnsFirst_ThenInProportionToSpacerWidths(string second, int firstWidth)
    {
        string pdf = await RenderAsync(
            $"<tr><td style='width:20px;height:0'></td><td style='{second};height:0'></td></tr>" +
            "<tr><td colspan='2'><div style='width:200px;height:10px'></div></td></tr>" +
            "<tr><td style='background:#ff0000;height:10px'></td><td></td></tr>");
        FillRect(pdf, Red).W.Should().BeApproximately(firstWidth * Px, 0.1f);
    }

    [Theory]
    [InlineData(100, 180)]
    [InlineData(220, 220)]
    public async Task TableAndCells_UseLargerOfDeclaredWidthAndMinimum(int width, int expected)
    {
        string pdf = await RenderAsync(
            "<tr><td style='background:#ff0000'><div style='width:120px;height:10px'></div></td>" +
            "<td style='background:#0000ff'><div style='width:60px;height:10px'></div></td></tr>", width);
        var table = FillRect(pdf, Green);
        var last = FillRect(pdf, Blue);
        table.W.Should().BeApproximately(expected * Px, 0.1f);
        (last.X + last.W).Should().BeApproximately(table.X + table.W, 0.1f);
    }

    [Theory]
    [InlineData("120px", "60px")]
    [InlineData("120%", "60%")]
    public async Task OversubscribedCellWidths_ArePreferences_NotContentMinima(string first, string second)
    {
        string pdf = await RenderAsync(
            $"<tr><td style='width:{first};height:10px;background:#ff0000'></td>" +
            $"<td style='width:{second};background:#0000ff'></td></tr>", 100);
        FillRect(pdf, Green).W.Should().BeApproximately(100 * Px, 0.1f);
        FillRect(pdf, Red).W.Should().BeApproximately(100 * Px * 2 / 3, 0.1f);
    }

    [Fact]
    public async Task NoBreakLabel_DoesNotOverlapNextCell()
    {
        const string label = "<nobr>Long unbroken label</nobr>";
        string pdf = await RenderAsync(
            $"<tr><td>{label}</td><td style='color:#0000ff'>B</td></tr>", 40,
            $"<div>{label}<span style='color:#ff0000'>X</span></div>");
        TextX(pdf, Blue).Should().BeGreaterThanOrEqualTo(TextX(pdf, Red) - 0.1f);
    }

    [Fact]
    public async Task AbsoluteOnlyRow_AnchorsToExpandedTable_WithoutAddingHeight()
    {
        string pdf = await RenderAsync(
            "<tr><td><div style='width:240px;height:30px'></div></td></tr>" +
            "<tr><td style='position:absolute;right:0;top:0;width:25%;height:50px;background:#ff0000;color:#0000ff'>A</td></tr>", 100);
        var table = FillRect(pdf, Green);
        var cell = FillRect(pdf, Red);
        table.H.Should().BeApproximately(30 * Px, 0.1f);
        cell.W.Should().BeApproximately(60 * Px, 0.1f);
        (cell.X - table.X).Should().BeApproximately(180 * Px, 0.1f);
        TextX(pdf, Blue).Should().BeApproximately(cell.X, 0.1f);
    }

    [Theory]
    [InlineData("left:50%;top:23", 100, 23)]
    [InlineData("right:10px;top:75%", 150, 60)]
    [InlineData("left:16px", 16, 40)]
    public async Task AbsoluteCell_UsesTableOffsets_OrStaticRowTop(string offsets, int x, int y)
    {
        string pdf = await RenderAsync(
            "<tr><td style='height:40px'></td></tr><tr>" +
            $"<td colspan='2' rowspan='2' style='position:absolute;{offsets};width:40px;height:12px;background:#ff0000'>A</td>" +
            "<td style='height:40px;background:#0000ff'></td></tr>");
        var table = FillRect(pdf, Green);
        var cell = FillRect(pdf, Red);
        FillRect(pdf, Blue).W.Should().BeApproximately(200 * Px, 0.1f);
        (cell.X - table.X).Should().BeApproximately(x * Px, 0.1f);
        (table.Y + table.H - cell.Y - cell.H).Should().BeApproximately(y * Px, 0.1f);
    }

    [Theory]
    [InlineData("left:13px", 13)]
    [InlineData("right:5%", 160)]
    [InlineData("", 100)]
    public async Task AbsoluteLogo_UsesPositionedTableAndIntrinsicRatio(string offset, int x)
    {
        string pdf = await RenderAsync(
            "<tr><td colspan='2' style='height:24px'></td></tr>" +
            "<tr><td style='width:100px;height:50px'></td><td style='width:100px'>" +
            $"<div style='overflow:hidden'><img src='data:image/png;base64,{Png}' " +
            $"style='position:absolute;top:0;{offset};height:30px;max-width:60px'></div></td></tr>");
        var table = FillRect(pdf, Green);
        Match m = Regex.Match(pdf, @"([\d.]+) 0 0 ([\d.]+) ([\d.]+) ([\d.]+) cm\s+/Im\d+ Do");
        m.Success.Should().BeTrue();
        float Value(int i) => float.Parse(m.Groups[i].Value, CultureInfo.InvariantCulture);
        (Value(3) - table.X).Should().BeApproximately(x * Px, 0.1f);
        (Value(4) + Value(2)).Should().BeApproximately(table.Y + table.H, 0.1f);
        Value(1).Should().BeApproximately(30 * Px, 0.1f);
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("border-spacing:3px", 3)]
    public async Task CellSpacingAttribute_OverridesDefaultButYieldsToCss(string css, int gap)
    {
        string pdf = await RenderAsync(
            "<tr><td style='height:20px;background:#ff0000'></td><td style='background:#0000ff'></td></tr>",
            tableAttributes: "cellspacing='0'", tableStyle: css);
        var first = FillRect(pdf, Red);
        (FillRect(pdf, Blue).X - first.X - first.W).Should().BeApproximately(gap * Px, 0.1f);
        FillRect(pdf, Green).H.Should().BeApproximately((20 + 2 * gap) * Px, 0.1f);
    }

    [Theory]
    [InlineData("", 50)]
    [InlineData("style='margin:0'", 0)]
    public async Task BodyMarginHint_YieldsToAuthorCss(string css, int left)
    {
        string pdf = await RenderAsync("<tr><td style='height:10px'></td></tr>",
            bodyAttributes: $"leftMargin='50' {css}");
        FillRect(pdf, Green).X.Should().BeApproximately(28.3465f + left * Px, 0.1f);
    }

    [Fact]
    public async Task CellPercentagePadding_UsesTableWidth()
    {
        string pdf = await RenderAsync(
            "<tr><td style='width:100px'></td><td style='width:100px;padding-left:20%;background:#ff0000;color:#0000ff'>X</td></tr>");
        (TextX(pdf, Blue) - FillRect(pdf, Red).X).Should().BeApproximately(40 * Px, 0.1f);
    }

    [Fact]
    public async Task AbsoluteSignature_PreservesNegativeMarginAndZeroLineHeight()
    {
        string pdf = await RenderAsync(
            "<tr><td style='height:30px'></td></tr><tr><td style='height:10px'></td>" +
            "<td style='position:absolute;left:0;margin-top:-6px;line-height:0px;background:#ff0000'>" +
            "<div>A</div><div style='height:18px'></div><div>B</div></td></tr>");
        var table = FillRect(pdf, Green);
        var cell = FillRect(pdf, Red);
        cell.H.Should().BeApproximately(18 * Px, 0.1f);
        (table.Y + table.H - cell.Y - cell.H).Should().BeApproximately(24 * Px, 0.1f);
    }

    [Fact]
    public async Task RelativeBolderNote_UsesBoldFont()
    {
        string pdf = await RenderAsync(
            "<tr><td style='font-weight:bolder;font-style:italic'>Note</td></tr>");
        pdf.Should().Contain("2 Tr", "the test font uses synthetic bold");
    }

    [Theory]
    [InlineData(80, 20, 0, 80, 40, 80)]
    [InlineData(20, 80, 80, 0, 80, 40)]
    [InlineData(50, 50, 0, 80, 40, 80)]
    public async Task FixedWidthHintsInAutoTable_AvoidExcessGrowthInEitherOrder(
        int a, int b, int minA, int minB, int expectedA, int expectedB)
    {
        string pdf = await RenderAsync(
            $"<tr><td style='width:{a}px;background:#ff0000'><div style='height:12px;width:{minA}px'></div></td>" +
            $"<td style='width:{b}px;background:#0000ff'><div style='height:12px;width:{minB}px'></div></td></tr>" +
            "<tr><td colspan='2'><div style='width:120px;height:12px'></div></td></tr>", 100);
        FillRect(pdf, Red).W.Should().BeApproximately(expectedA * Px, 0.1f);
        FillRect(pdf, Blue).W.Should().BeApproximately(expectedB * Px, 0.1f);
    }

    [Fact]
    public async Task LegacyClosingBreak_WrapsLikeOpeningBreak()
    {
        string rows = "<tr><td><nobr>A</nobr></br>B</td></tr>";
        string actual = await RenderAsync(rows);
        string expected = await RenderAsync(rows.Replace("</br>", "<br>"));
        FillRect(actual, Green).H.Should().BeApproximately(FillRect(expected, Green).H, 0.1f);
    }

    [Fact]
    public async Task MiddleAlignedCell_CentersContentWithinDeclaredHeight()
    {
        string pdf = await RenderAsync(
            "<tr><td style='height:50px;vertical-align:middle'><div style='height:10px;background:#ff0000'></div></td></tr>");
        var cell = FillRect(pdf, Green);
        var child = FillRect(pdf, Red);
        (child.Y - cell.Y).Should().BeApproximately(20 * Px, 0.1f);
    }

    [Fact]
    public async Task SignatureParagraphs_UseInheritedFontSizeForMargins()
    {
        string pdf = await RenderAsync(
            "<tr><td style='height:30px'></td>" +
            "<td style='position:absolute;line-height:0;font-size:13px;background:#ff0000'>" +
            "<p>A</p><div style='height:25px'></div><p>B</p></td></tr>");
        FillRect(pdf, Red).H.Should().BeApproximately((3 * 13 + 25) * Px, 0.1f);
    }

    [Fact]
    public async Task StaticOverflowWrapper_DoesNotReplacePositionedTable()
    {
        string pdf = await RenderAsync(
            "<tr><td style='height:40px'></td></tr><tr><td>" +
            "<div style='overflow:hidden;width:60px;height:20px'>" +
            "<div style='position:absolute;right:10px;top:12px;width:20px;height:10px;background:#ff0000'></div>" +
            "</div></td></tr>");
        var table = FillRect(pdf, Green);
        var box = FillRect(pdf, Red);
        (box.X - table.X).Should().BeApproximately(170 * Px, 0.1f);
        (table.Y + table.H - box.Y - box.H).Should().BeApproximately(12 * Px, 0.1f);
    }

    [Theory]
    [InlineData("right", "", 160)]
    [InlineData("center", "", 80)]
    [InlineData("right", "display:block", 0)]
    public async Task InlineImage_AlignsWithinPaddedCell(string align, string display, int offset)
    {
        string pdf = await RenderAsync(
            $"<tr><td style='padding:0 10px;text-align:{align}'><div>" +
            $"<img src='data:image/png;base64,{Png}' style='width:20px;{display}'></div></td></tr>");
        var table = FillRect(pdf, Green);
        Match image = Regex.Match(pdf, @"[\d.]+ 0 0 [\d.]+ ([\d.]+) [\d.]+ cm\s+/Im\d+ Do");
        image.Success.Should().BeTrue();
        float x = float.Parse(image.Groups[1].Value, CultureInfo.InvariantCulture);
        (x - table.X).Should().BeApproximately((10 + offset) * Px, 0.1f);
    }

    [Theory]
    [InlineData("top", 6)]
    [InlineData("middle", 21)]
    [InlineData("bottom", 36)]
    public async Task CellVerticalAlignment_AppliesAsymmetricPaddingOnce(string alignment, int top)
    {
        string pdf = await RenderAsync(
            $"<tr><td style='height:40px;padding:6px 0 2px;vertical-align:{alignment}'>" +
            "<div style='height:10px;background:#ff0000'></div></td></tr>");
        var table = FillRect(pdf, Green);
        var child = FillRect(pdf, Red);
        (table.Y + table.H - child.Y - child.H).Should().BeApproximately(top * Px, 0.1f);
    }
}
