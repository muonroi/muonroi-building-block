using System.Globalization;
using System.Text.RegularExpressions;
using static Muonroi.Pdf.Tests.Service.BoxModelLayoutTests;

namespace Muonroi.Pdf.Tests.Service;

/// <summary>
/// <c>position:fixed</c> in print, as wkhtmltopdf/WebKit render it: the box leaves the normal flow,
/// is positioned against the page area (the printable box inside the margins) and is repeated on
/// every page. TCIS forms use it for page footers and a centred watermark (BBKT, DKXT).
/// </summary>
[Collection(PdfRenderCollection.Name)]
public sealed class FixedPositionTests
{
    private const string FontFace = "<style>@font-face{font-family:serif;src:url(test.ttf);}body{margin:0}</style>";
    private const string Blue = "0.0000 0.0000 1.0000";
    private const string Green = "0.0000 1.0000 0.0000";
    private const float PageWidth = 595.28f, PageHeight = 841.89f, Margin = 28.3465f, Px = 0.75f;
    private const float Mm = 72f / 25.4f;

    private static async Task<(string Content, PdfRenderResult Result)> RenderAsync(string body)
    {
        using ServiceProvider provider = PdfServiceTestHarness.BuildProvider();
        var svc = provider.GetRequiredService<IMPdfService>();
        using var ms = new MemoryStream();
        PdfRenderResult result = await svc.RenderAsync("<html><head>" + FontFace + "</head><body>" + body + "</body></html>", ms,
            new PdfRenderOptions { TemplateId = PdfServiceTestHarness.TemplateId });
        return (InflateStreams(ms.ToArray()), result);
    }

    private static (float X, float Y)[] Runs(string content, string rgb) =>
        Regex.Matches(content, Regex.Escape(rgb) + @" rg\s+1 0 0 1 ([\d.]+) ([\d.]+) Tm")
            .Select(m => (float.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), float.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)))
            .ToArray();

    [Fact]
    public async Task FixedFooter_RepeatsOnEveryPage_AnchoredToThePageArea()
    {
        var (content, result) = await RenderAsync(
            string.Concat(Enumerable.Repeat("<div style=\"height:100px;background:#ffff00\"></div>", 20)) +
            "<div style=\"position:fixed;bottom:8mm;right:12mm;color:#0000ff\">FOOT</div>");

        result.PageCount.Should().Be(2);
        var runs = Runs(content, Blue);
        runs.Should().HaveCount(2, "the fixed footer is painted once per page");
        runs.Select(r => r).Distinct().Should().ContainSingle("every page places it at the same spot");
        float boxBottom = Margin + 8 * Mm; // PDF y of the footer box bottom
        runs[0].Y.Should().BeInRange(boxBottom, boxBottom + 6f, "the baseline sits just above the 8 mm inset");
        float boxRight = PageWidth - Margin - 12 * Mm;
        runs[0].X.Should().BeInRange(boxRight - 60f, boxRight, "the run ends at the 12 mm right inset");
    }

    [Fact]
    public async Task FixedBox_TakesNoSpaceInTheFlow()
    {
        const string body = "<p style=\"margin:0;color:#0000ff\">Body</p>";
        var (withFixed, _) = await RenderAsync("<div style=\"position:fixed;top:0;left:0\">F</div>" + body);
        var (plain, _) = await RenderAsync(body);

        Runs(withFixed, Blue).Should().Equal(Runs(plain, Blue));
    }

    [Fact]
    public async Task FixedTopPercentage_ResolvesAgainstThePageAreaHeight()
    {
        var (content, _) = await RenderAsync(
            "<div style=\"height:10px\"></div>" +
            "<div style=\"position:fixed;top:40%;left:0;width:10px;height:10px;background:#00ff00\"></div>");

        float top = Margin + 0.4f * (PageHeight - 2 * Margin);
        FillRect(content, Green).Y.Should().BeApproximately(PageHeight - top - 10 * Px, 0.05f);
    }

    [Fact]
    public async Task AbsoluteBottomInset_AnchorsToTheContainingBlockBottom()
    {
        var (content, _) = await RenderAsync(
            "<div style=\"position:relative;width:100px;height:100px\">" +
            "<div style=\"position:absolute;bottom:0;left:0;width:10px;height:10px;background:#00ff00\"></div></div>");

        FillRect(content, Green).Y.Should().BeApproximately(PageHeight - Margin - 100 * Px, 0.05f,
            "the box's bottom edge meets the containing block's bottom edge");
    }

    [Fact]
    public async Task AbsoluteBoxWithAnExplicitHeight_StillPaintsItsContent()
    {
        var (content, _) = await RenderAsync(
            "<div style=\"position:relative;width:200px;height:100px\">" +
            "<div style=\"position:absolute;left:50px;top:10px;height:40px;color:#0000ff\">Inside</div></div>");

        var runs = Runs(content, Blue);
        runs.Should().ContainSingle();
        runs[0].X.Should().BeApproximately(Margin + 50 * Px, 0.05f, "the text starts at the box's left inset");
    }

    [Theory]
    [InlineData("top:10px")]
    [InlineData("bottom:10px")]
    public async Task PositionedBackground_IsPaintedBelowItsOwnText(string inset)
    {
        // DKXT's fixed footer has a white background; painted after its text it hid the text.
        var (content, _) = await RenderAsync(
            "<div style=\"position:relative;width:200px;height:100px\">" +
            $"<div style=\"position:absolute;left:0;{inset};background:#00ff00;color:#0000ff\">Note</div></div>");

        int background = content.IndexOf(Green + " rg", StringComparison.Ordinal);
        int text = Regex.Match(content, Regex.Escape(Blue) + @" rg\s+1 0 0 1").Index;
        background.Should().BeGreaterThan(-1);
        background.Should().BeLessThan(text, "a box paints its background before its content (CSS 2.1 Appendix E)");
    }
}
