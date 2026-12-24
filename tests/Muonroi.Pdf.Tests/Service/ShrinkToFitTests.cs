using System.Globalization;
using System.Text.RegularExpressions;
using static Muonroi.Pdf.Tests.Service.BoxModelLayoutTests;

namespace Muonroi.Pdf.Tests.Service;

/// <summary>
/// <see cref="PdfRenderOptions.ShrinkToFit"/> mirrors wkhtmltopdf's EnableIntelligentShrinking: a
/// document whose content is wider than the printable width is laid out again on a wider virtual
/// page and painted back with a smaller scale, never below <see cref="PdfRenderOptions.MinZoom"/>.
/// Each document of a multi-page render shrinks on its own, like a wkhtmltopdf object.
/// </summary>
[Collection(PdfRenderCollection.Name)]
public sealed class ShrinkToFitTests
{
    private const string FontFace = "<style>@font-face{font-family:serif;src:url(test.ttf);}body{margin:0}</style>";
    private const float PrintableWidthPt = 595.28f - 2 * 28.3465f; // A4 minus 10 mm margins
    private const string Wide = "<div style=\"width:1000px;height:10px;background:#0000ff\"></div>";
    private const string Narrow = "<div style=\"width:100px;height:10px;background:#0000ff\"></div>";

    private static string Html(string body) => "<html><head>" + FontFace + "</head><body>" + body + "</body></html>";

    private static async Task<(string Content, PdfRenderResult Result)> RenderAsync(string body, PdfRenderOptions options)
    {
        using ServiceProvider provider = PdfServiceTestHarness.BuildProvider();
        var svc = provider.GetRequiredService<IMPdfService>();
        using var ms = new MemoryStream();
        PdfRenderResult result = await svc.RenderAsync(Html(body), ms, options with { TemplateId = PdfServiceTestHarness.TemplateId });
        return (InflateStreams(ms.ToArray()), result);
    }

    private static string[] PageScales(string content) =>
        Regex.Matches(content, @"q\n([\d.]+) 0 0 \1 0 0 cm\n").Select(m => m.Groups[1].Value).ToArray();

    private static string Scale(float zoom) => zoom.ToString("F4", CultureInfo.InvariantCulture);

    [Fact]
    public async Task WideContent_ShrinksSoItFitsThePrintableWidth()
    {
        var (content, _) = await RenderAsync(Wide, new PdfRenderOptions { ShrinkToFit = true });

        PageScales(content).Should().Equal(Scale(PrintableWidthPt / (1000 * 0.75f)));
    }

    [Fact]
    public async Task ContentThatFits_KeepsTheRequestedZoom()
    {
        var (content, _) = await RenderAsync(Narrow, new PdfRenderOptions { Zoom = 0.8f, ShrinkToFit = true });

        PageScales(content).Should().Equal("0.8000");
    }

    [Fact]
    public async Task PageBackgrounds_DoNotCountAsOverflow()
    {
        using ServiceProvider provider = PdfServiceTestHarness.BuildProvider();
        var svc = provider.GetRequiredService<IMPdfService>();
        using var ms = new MemoryStream();
        string html = "<html style=\"background:#ff0000\"><head>" + FontFace + "</head><body style=\"background:#00ff00\">" +
            Narrow + "<table style=\"width:100%\"><tr><td>x</td></tr></table></body></html>";

        await svc.RenderAsync(html, ms, new PdfRenderOptions { TemplateId = PdfServiceTestHarness.TemplateId, Zoom = 0.8f, ShrinkToFit = true });

        PageScales(InflateStreams(ms.ToArray())).Should().Equal("0.8000");
    }

    [Fact]
    public async Task ContentThatGrowsWithThePage_IsShrunkOnce_LikeWebKit()
    {
        // 100% wide plus a 100px offset overflows at every page width. WebKit lays the document out
        // once more at its overflowing width and clips what still overflows; it does not chase it.
        var (content, _) = await RenderAsync(
            "<div style=\"margin-left:100px;width:100%;height:10px;background:#0000ff\"></div>",
            new PdfRenderOptions { ShrinkToFit = true });

        PageScales(content).Should().Equal(Scale(PrintableWidthPt / (PrintableWidthPt + 100 * 0.75f)));
    }

    [Fact]
    public async Task Shrinking_StopsAtMinZoom()
    {
        var (content, _) = await RenderAsync(
            "<div style=\"width:3000px;height:10px;background:#0000ff\"></div>",
            new PdfRenderOptions { ShrinkToFit = true, MinZoom = 0.5f });

        PageScales(content).Should().Equal("0.5000");
    }

    [Fact]
    public async Task WithoutShrinkToFit_WideContentKeepsTheRequestedZoom()
    {
        var (content, _) = await RenderAsync(Wide, new PdfRenderOptions { Zoom = 0.8f });

        PageScales(content).Should().Equal("0.8000");
    }

    [Fact]
    public async Task Diagnostics_UseTheShrunkScale()
    {
        string line = "<div style=\"white-space:nowrap\">" + string.Concat(Enumerable.Repeat("WWWWW ", 14)) + "</div>";

        var (_, plain) = await RenderAsync(line, new PdfRenderOptions { EnablePrintDiagnostics = true });
        var (_, shrunk) = await RenderAsync(line, new PdfRenderOptions { EnablePrintDiagnostics = true, ShrinkToFit = true });

        plain.Diagnostics.Should().Contain(v => v.RuleId == "print.page-overflow", "the unshrunk line crosses the page edge");
        shrunk.Diagnostics.Should().NotContain(v => v.RuleId == "print.page-overflow");
    }

    [Fact]
    public async Task MultiPage_ShrinksEachDocumentOnItsOwn_AndKeepsGlobalCounters()
    {
        using ServiceProvider provider = PdfServiceTestHarness.BuildProvider();
        var svc = provider.GetRequiredService<IMPdfService>();
        using var ms = new MemoryStream();
        var options = new PdfRenderOptions
        {
            TemplateId = PdfServiceTestHarness.TemplateId,
            Zoom = 0.8f,
            ShrinkToFit = true,
            Header = new PdfHeaderFooter(RightHtml: "counter(page)/counter(pages)", HeightMm: 10),
        };

        PdfRenderResult result = await svc.RenderMultiPageAsync(new[] { Html(Wide), Html(Narrow) }, ms, options);

        result.PageCount.Should().Be(2);
        PageScales(InflateStreams(ms.ToArray())).Should().Equal(Scale(PrintableWidthPt / (1000 * 0.75f)), "0.8000");
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-1f)]
    [InlineData(float.NaN)]
    [InlineData(11f)]
    public async Task MinZoom_OutOfRange_IsRejected(float minZoom)
    {
        Func<Task> act = () => RenderAsync(Wide, new PdfRenderOptions { ShrinkToFit = true, MinZoom = minZoom });

        (await act.Should().ThrowAsync<PdfFormatException>()).Which.RuleId.Should().Be("OPT-MINZOOM-RANGE");
    }
}
