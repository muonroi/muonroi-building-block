using static Muonroi.Pdf.Tests.Service.BoxModelLayoutTests;

namespace Muonroi.Pdf.Tests.Service;

[Collection(PdfRenderCollection.Name)]
public sealed class TableColumnWidthTests
{
    private const string Red = "1.0000 0.0000 0.0000";
    private const string Blue = "0.0000 0.0000 1.0000";
    private const string Green = "0.0000 1.0000 0.0000";
    private const float Px = 0.75f;

    private static async Task<string> RenderAsync(string rows, int width = 200, string prefix = "")
    {
        var services = new ServiceCollection();
        services.TryAddSingleton<IPdfCssPolicy, LegacyPrintPolicy>();
        services.AddTestDoubles(PdfServiceTestHarness.ValidConfig());
        services.AddPdf(PdfServiceTestHarness.ValidConfig());
        using ServiceProvider provider = services.BuildServiceProvider();
        var svc = provider.GetRequiredService<IMPdfService>();
        string html = "<html><head><style>@font-face{font-family:serif;src:url(test.ttf);}td{padding:0}</style></head>" +
            $"<body>{prefix}<table style='position:relative;border-collapse:collapse;background:#00ff00;width:{width}px'>" +
            rows + "</table></body></html>";
        var (bytes, _) = await svc.RenderToBytesAsync(html, new PdfRenderOptions { TemplateId = PdfServiceTestHarness.TemplateId });
        return InflateStreams(bytes);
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
}
