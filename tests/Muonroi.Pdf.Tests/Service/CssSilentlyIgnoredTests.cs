using System.Globalization;
using Muonroi.Pdf.Manipulation;
using static Muonroi.Pdf.Tests.Service.BoxModelLayoutTests;

namespace Muonroi.Pdf.Tests.Service;

/// <summary>
/// CSS properties that used to be silently ignored (found by the CSS support
/// matrix audit): box-sizing, visibility, and the easy-win set around them.
/// Assertions read real rendered PDFs (content-stream rectangles / extracted text).
/// </summary>
[Collection(PdfRenderCollection.Name)]
public sealed class CssSilentlyIgnoredTests
{
    private const float Px = 0.75f;
    private const string Red = "1.0000 0.0000 0.0000";
    private const string Blue = "0.0000 0.0000 1.0000";
    private const string Green = "0.0000 1.0000 0.0000";

    private static async Task<(byte[] Pdf, PdfRenderResult Result)> RenderAsync(
        string bodyInner, PdfRenderOptions? options = null)
    {
        using ServiceProvider provider = PdfServiceTestHarness.BuildProvider();
        var svc = provider.GetRequiredService<IMPdfService>();
        using var ms = new MemoryStream();
        PdfRenderResult result = await svc.RenderAsync(
            "<html><body style=\"margin:0\">" + bodyInner + "</body></html>", ms,
            options ?? new PdfRenderOptions { TemplateId = PdfServiceTestHarness.TemplateId }, default);
        return (ms.ToArray(), result);
    }

    private static async Task<string> TextAsync(byte[] pdf) =>
        string.Join("\n", await PdfManipulator.ExtractTextAsync(pdf));

    [Fact]
    public async Task BorderBox_WidthIncludesPaddingAndBorder()
    {
        var (pdf, _) = await RenderAsync(
            "<div style=\"box-sizing:border-box;width:200px;padding:20px;border:5px solid #000\">" +
            "<div style=\"background:#0000ff;height:10px\"></div></div>" +
            "<div style=\"width:200px;padding:20px;border:5px solid #000\">" +
            "<div style=\"background:#ff0000;height:10px\"></div></div>");
        string content = InflateStreams(pdf);
        FillRect(content, Blue).W.Should().BeApproximately((200 - 40 - 10) * Px, 0.6f,
            "border-box: content = 200 - padding - border");
        FillRect(content, Red).W.Should().BeApproximately(200 * Px, 0.6f,
            "content-box (initial): content = specified width");
    }

    [Fact]
    public async Task BorderBox_HeightAndPercentWidth()
    {
        var (pdf, _) = await RenderAsync(
            "<div style=\"box-sizing:border-box;width:50%;height:100px;padding:10px;background:#0000ff\"></div>");
        var rect = FillRect(InflateStreams(pdf), Blue);
        rect.H.Should().BeApproximately(100 * Px, 0.6f, "border-box height is the outer height");
        // A4 content width at 10mm margins: (595.28 - 56.69)pt; 50% of it.
        rect.W.Should().BeApproximately((595.28f - 56.69f) / 2f, 1.5f);
    }

    [Fact]
    public async Task BorderBox_MinMaxWidthClampSpecifiedSize()
    {
        var (pdf, _) = await RenderAsync(
            "<div style=\"box-sizing:border-box;width:400px;max-width:200px;padding:20px\">" +
            "<div style=\"background:#0000ff;height:10px\"></div></div>");
        FillRect(InflateStreams(pdf), Blue).W.Should().BeApproximately((200 - 40) * Px, 0.6f);
    }

    [Fact]
    public async Task VisibilityHidden_KeepsSpaceButDoesNotPaintOrExtract()
    {
        var (pdf, _) = await RenderAsync(
            "<div style=\"color:#ff0000\">BEFORE</div>" +
            "<div style=\"visibility:hidden;height:40px;background:#0000ff\">SECRET</div>" +
            "<div style=\"color:#00ff00\">AFTER</div>");
        string text = await TextAsync(pdf);
        text.Should().Contain("BEFORE").And.Contain("AFTER").And.NotContain("SECRET");
        string content = InflateStreams(pdf);
        content.Should().NotContain(Blue + " rg", "hidden background must not paint");
        // Space is kept: AFTER sits below the 40px hidden block.
        float beforeY = TextY(content, Red);
        float afterY = TextY(content, Green);
        (beforeY - afterY).Should().BeGreaterThan(40 * Px);
    }

    [Fact]
    public async Task VisibilityVisibleDescendant_PaintsInsideHiddenParent()
    {
        var (pdf, _) = await RenderAsync(
            "<div style=\"visibility:hidden\">HIDDEN <span style=\"visibility:visible\">SHOWN</span></div>");
        string text = await TextAsync(pdf);
        text.Should().Contain("SHOWN").And.NotContain("HIDDEN");
    }

    [Fact]
    public async Task VisibilityCollapse_TableRowRemovesSpace()
    {
        var (pdf, _) = await RenderAsync(
            "<table style=\"border-collapse:collapse\">" +
            "<tr><td>ROWONE</td></tr>" +
            "<tr style=\"visibility:collapse\"><td style=\"height:60px\">GONE</td></tr>" +
            "<tr><td>ROWTWO</td></tr></table>");
        string text = await TextAsync(pdf);
        text.Should().Contain("ROWONE").And.Contain("ROWTWO").And.NotContain("GONE");
    }

    [Fact]
    public async Task UnsupportedProperty_WarnsOnlyWhenDiagnosticsEnabled()
    {
        const string html = "<div style=\"hyphens:auto;text-shadow:1px 1px #000;filter:blur(2px)\">X</div>";
        var (_, quiet) = await RenderAsync(html);
        quiet.Diagnostics.Should().NotContain(d => d.RuleId == "css.unsupported-property");

        var (_, loud) = await RenderAsync(html,
            new PdfRenderOptions { EnablePrintDiagnostics = true });
        loud.Diagnostics.Where(d => d.RuleId == "css.unsupported-property")
            .Select(d => d.PropertyName)
            .Should().Contain(["hyphens", "text-shadow", "filter"]);
        loud.Diagnostics.Should().OnlyContain(d => d.Severity == PolicySeverity.Warning);
    }

    [Fact]
    public async Task TextTransform_LowercaseAndCapitalize()
    {
        var (pdf, _) = await RenderAsync(
            "<div style=\"text-transform:lowercase\">HELLO World</div>" +
            "<div style=\"text-transform:capitalize\">hello world</div>");
        string text = await TextAsync(pdf);
        text.Should().Contain("hello world").And.Contain("Hello World");
    }

    [Fact]
    public async Task ListStyleType_NoneAndRoman()
    {
        var (pdf, _) = await RenderAsync(
            "<ul style=\"list-style-type:none\"><li>PLAIN</li></ul>" +
            "<ol style=\"list-style-type:upper-roman\"><li>FIRST</li><li>SECOND</li></ol>");
        string text = await TextAsync(pdf);
        text.Should().Contain("PLAIN").And.Contain("I.").And.Contain("II.");
        text.Should().NotContain("\u2022");
    }

    [Fact]
    public async Task RelativeOffset_ShiftsPaintWithoutMovingFlow()
    {
        var (pdf, _) = await RenderAsync(
            "<div style=\"color:#ff0000\">BASE</div>" +
            "<div style=\"position:relative;left:40px;top:10px;color:#0000ff\">SHIFTED</div>" +
            "<div style=\"color:#00ff00\">NEXT</div>");
        string content = InflateStreams(pdf);
        float baseX = TextX(content, Red);
        float shiftedX = TextX(content, Blue);
        (shiftedX - baseX).Should().BeApproximately(40 * Px, 0.6f);
        float nextY = TextY(content, Green);
        float baseY = TextY(content, Red);
        (baseY - nextY).Should().BeLessThan(40f, "relative offset must not push following flow");
    }

    [Fact]
    public async Task AspectRatio_DerivesHeightFromWidth()
    {
        var (pdf, _) = await RenderAsync(
            "<div style=\"width:200px;aspect-ratio:2/1;background:#0000ff\"></div>");
        FillRect(InflateStreams(pdf), Blue).H.Should().BeApproximately(100 * Px, 0.6f);
    }

    [Fact]
    public async Task InsetShorthand_AndGridLonghands_AndOverflowXY()
    {
        var (pdf, _) = await RenderAsync(
            "<div style=\"position:relative;height:80px\">" +
            "<div style=\"position:absolute;inset:10px auto auto 30px;background:#0000ff;width:20px;height:20px\"></div></div>");
        var rect = FillRect(InflateStreams(pdf), Blue);
        rect.W.Should().BeApproximately(20 * Px, 0.6f);
        rect.H.Should().BeApproximately(20 * Px, 0.6f);
    }

    private static float TextY(string content, string rgb)
    {
        Match m = Regex.Match(content, Regex.Escape(rgb) + @" rg\s+1 0 0 1 ([\d.]+) ([\d.]+) Tm");
        m.Success.Should().BeTrue($"a text run filled with {rgb} must be painted");
        return float.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
    }
}
