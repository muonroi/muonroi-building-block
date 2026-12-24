using System.Globalization;
using System.Text.RegularExpressions;
using static Muonroi.Pdf.Tests.Service.BoxModelLayoutTests;

namespace Muonroi.Pdf.Tests.Service;

/// <summary>
/// <see cref="PdfHeaderFooter.SpacingMm"/> places running content like wkhtmltopdf/DinkToPdf
/// <c>HeaderSettings.Spacing</c>: the header sits in the top margin with its bottom that far above
/// the body, the footer in the bottom margin with its top that far below it. The margin grows only
/// when the band and the gap do not fit. Without SpacingMm the band starts at the page edge.
/// </summary>
[Collection(PdfRenderCollection.Name)]
public sealed class HeaderSpacingTests
{
    private const string FontFace = "<style>@font-face{font-family:serif;src:url(test.ttf);}body{margin:0}</style>";
    private const string Body = "<p style=\"margin:0;color:#0000ff\">Body</p>";
    private const string Blue = "0.0000 0.0000 1.0000";
    private const string LineGrey = "0.5333 0.5333 0.5333";
    private const float PageHeight = 841.89f, Margin = 28.3465f, Spacing = 7.9710f, Line = 0.7f; // A4, 10 mm, 2.812 mm

    private static async Task<string> RenderAsync(PdfHeaderFooter? header, PdfHeaderFooter? footer, float zoom = 1f)
    {
        using ServiceProvider provider = PdfServiceTestHarness.BuildProvider();
        var svc = provider.GetRequiredService<IMPdfService>();
        using var ms = new MemoryStream();
        await svc.RenderAsync("<html><head>" + FontFace + "</head><body>" + Body + "</body></html>", ms,
            new PdfRenderOptions { TemplateId = PdfServiceTestHarness.TemplateId, Zoom = zoom, Header = header, Footer = footer });
        return InflateStreams(ms.ToArray());
    }

    private static float BodyBaseline(string content)
    {
        Match m = Regex.Match(content, Regex.Escape(Blue) + @" rg\s+1 0 0 1 [\d.]+ ([\d.]+) Tm");
        m.Success.Should().BeTrue();
        return float.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    private static float[] SeparatorYs(string content) =>
        Regex.Matches(content, Regex.Escape(LineGrey) + @" rg\s+[\d.]+ ([\d.]+) [\d.]+ [\d.]+ re\s+f")
            .Select(m => float.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();

    [Theory]
    [InlineData(1f)]
    [InlineData(0.8f)]
    public async Task HeaderWithSpacing_EndsThatFarAboveTheBody(float zoom)
    {
        var header = new PdfHeaderFooter(RightHtml: "Trang counter(page)/counter(pages)", HeightMm: 0, ShowLine: true) { SpacingMm = 2.812 };

        string content = await RenderAsync(header, null, zoom);

        // Layout space is the physical page divided by the zoom; PDF y grows upwards.
        SeparatorYs(content).Should().ContainSingle().Which.Should().BeApproximately((PageHeight - Margin + Spacing) / zoom, 0.05f,
            "the header's bottom rule sits Spacing above the 10 mm body top");
        BodyBaseline(content).Should().BeApproximately(BodyBaseline(await RenderAsync(null, null, zoom)), 0.01f,
            "a header that fits in the margin does not move the body");
    }

    [Fact]
    public async Task FooterWithSpacing_StartsThatFarBelowTheBody()
    {
        var footer = new PdfHeaderFooter(RightHtml: "counter(page)", HeightMm: 0, ShowLine: true) { SpacingMm = 2.812 };

        string content = await RenderAsync(null, footer);

        SeparatorYs(content).Should().ContainSingle().Which.Should().BeApproximately(Margin - Spacing - Line, 0.05f,
            "the footer's top rule sits Spacing below the 10 mm body bottom");
    }

    [Fact]
    public async Task HeaderTallerThanTheMargin_PushesTheBodyDown()
    {
        var header = new PdfHeaderFooter(HeightMm: 0) { FullWidthHtml = "<div style=\"height:60px\"></div>", SpacingMm = 2.812 };

        string content = await RenderAsync(header, null);

        float expectedShift = 60 * 0.75f + Spacing - Margin;
        (BodyBaseline(await RenderAsync(null, null)) - BodyBaseline(content)).Should().BeApproximately(expectedShift, 0.05f);
    }

    [Fact]
    public async Task WithoutSpacing_TheHeaderBandStartsAtThePageEdge()
    {
        var header = new PdfHeaderFooter(RightHtml: "H", HeightMm: 0, ShowLine: true);

        string content = await RenderAsync(header, null);

        SeparatorYs(content).Should().ContainSingle().Which.Should().BeGreaterThan(PageHeight - Margin,
            "the historical band is page-top anchored, so its rule sits inside the top margin near the edge");
    }

    [Theory]
    [InlineData(-1d)]
    [InlineData(double.NaN)]
    public async Task NegativeOrNaNSpacing_IsRejected(double spacing)
    {
        Func<Task> act = () => RenderAsync(new PdfHeaderFooter(RightHtml: "H") { SpacingMm = spacing }, null);

        (await act.Should().ThrowAsync<PdfFormatException>()).Which.RuleId.Should().Be("OPT-HEADER-SPACING");
    }
}
