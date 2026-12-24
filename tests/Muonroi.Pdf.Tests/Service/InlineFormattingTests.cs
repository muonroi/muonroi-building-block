using System.Globalization;
using System.Text.RegularExpressions;

namespace Muonroi.Pdf.Tests.Service;

/// <summary>
/// Regression guards for inline formatting gaps found on real TCIS print templates (eEir forms
/// rendered side-by-side with wkhtmltopdf):
/// <list type="number">
///   <item>An explicit <c>font-weight:normal</c> inside a bold block stays normal (it was forced
///   bold by the block → inline weight propagation).</item>
///   <item>An inline element keeps its children: nested inline styles and <c>&lt;br&gt;</c> were
///   flattened into one text run.</item>
///   <item><c>display:inline-block</c> is an atomic inline box (CSS 2.1 §9.2.4, §10.3.9): block
///   children stack inside it, it is shrink-to-fit, honours min-width, paints its own
///   background, and its baseline is its last line box (CSS 2.1 §10.8.1).</item>
/// </list>
/// Each probe text gets a unique fill colour, so the <c>rg</c> operator identifies its run.
/// </summary>
[Collection(PdfRenderCollection.Name)]
public sealed class InlineFormattingTests
{
    private const string FontFace =
        "<style>@font-face{font-family:serif;src:url(test.ttf);}</style>";

    private const string Red = "1.0000 0.0000 0.0000";
    private const string Blue = "0.0000 0.0000 1.0000";
    private const string Green = "0.0000 1.0000 0.0000";
    private const float Px = 0.75f;

    private static string Doc(string bodyInner) =>
        "<html><head>" + FontFace + "</head><body>" + bodyInner + "</body></html>";

    private static async Task<string> RenderAsync(string bodyInner)
    {
        using ServiceProvider provider = PdfServiceTestHarness.BuildProvider();
        var svc = provider.GetRequiredService<IMPdfService>();
        using var ms = new MemoryStream();
        await svc.RenderAsync(Doc(bodyInner), ms,
            new PdfRenderOptions { TemplateId = PdfServiceTestHarness.TemplateId }, default);
        return InflateStreams(ms.ToArray());
    }

    /// <summary>
    /// Origin (PDF space, y up) and synthetic-bold flag of the first text run filled with
    /// <paramref name="rgb"/>.
    /// </summary>
    private static (float X, float Y, bool Bold) Run(string content, string rgb)
    {
        Match m = Regex.Match(content,
            Regex.Escape(rgb) + @" rg\s+(?:[\d.]+ [\d.]+ [\d.]+ RG\s+[\d.]+ w\s+)?" +
            @"1 0 (?:0|0\.2) 1 ([\d.]+) ([\d.]+) Tm\s+(2 Tr)?");
        m.Success.Should().BeTrue($"a text run filled with {rgb} must be painted");
        return (float.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
            float.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
            m.Groups[3].Success);
    }

    /// <summary>(x, y, w, h) of the first rectangle filled with colour <paramref name="rgb"/>.</summary>
    private static (float X, float Y, float W, float H) FillRect(string content, string rgb)
    {
        Match m = Regex.Match(content, Regex.Escape(rgb) + @" rg\s+([\d.]+) ([\d.]+) ([\d.]+) ([\d.]+) re\s+f");
        m.Success.Should().BeTrue($"a rectangle filled with {rgb} must be painted");
        float P(int g) => float.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture);
        return (P(1), P(2), P(3), P(4));
    }

    [Fact]
    public async Task ExplicitNormalWeight_InsideBoldBlock_StaysNormal()
    {
        string content = await RenderAsync(
            "<div style=\"font-weight:bold\"><span style=\"color:#ff0000\">B</span> " +
            "<span style=\"font-weight:normal;color:#0000ff\">N</span></div>");

        Run(content, Red).Bold.Should().BeTrue("the span inherits the block's bold weight");
        Run(content, Blue).Bold.Should().BeFalse("font-weight:normal overrides the inherited bold");
    }

    [Fact]
    public async Task NestedInlineElements_KeepTheirOwnStyles()
    {
        string content = await RenderAsync(
            "<p><span style=\"color:#ff0000\">A <b style=\"color:#0000ff\">B</b></span></p>");

        var outer = Run(content, Red);
        var inner = Run(content, Blue);

        inner.Bold.Should().BeTrue("<b> inside the span is bold");
        outer.Bold.Should().BeFalse();
        inner.X.Should().BeGreaterThan(outer.X, "B follows A on the line");
        inner.Y.Should().BeApproximately(outer.Y, 0.1f, "both sit on one line");
    }

    [Fact]
    public async Task LineBreakInsideInlineElement_StartsNewLine()
    {
        string content = await RenderAsync(
            "<p><span style=\"color:#ff0000\">A<br><span style=\"color:#0000ff\">B</span></span></p>");

        var first = Run(content, Red);
        var second = Run(content, Blue);

        second.Y.Should().BeLessThan(first.Y - 5f, "<br> moves B to the next line");
        second.X.Should().BeApproximately(first.X, 0.1f, "the new line starts at the left edge");
    }

    [Fact]
    public async Task InlineBlock_BlockChildrenStack_BaselineIsLastLine()
    {
        string content = await RenderAsync(
            "<div><span style=\"color:#00ff00\">L</span> <div style=\"display:inline-block\">" +
            "<div style=\"color:#ff0000\">A</div><div style=\"color:#0000ff\">B</div></div></div>");

        var label = Run(content, Green);
        var a = Run(content, Red);
        var b = Run(content, Blue);

        a.X.Should().BeGreaterThan(label.X, "the inline-block sits on the line after L");
        b.X.Should().BeApproximately(a.X, 0.1f, "block children start at the inline-block's left edge");
        b.Y.Should().BeLessThan(a.Y - 5f, "block children stack vertically");
        label.Y.Should().BeApproximately(b.Y, 0.1f,
            "an inline-block's baseline is the baseline of its last line box");
    }

    [Fact]
    public async Task InlineBlock_MinWidth_AlignsFollowingText()
    {
        string content = await RenderAsync(
            "<div><span style=\"display:inline-block;min-width:100px\">A:</span> <span style=\"color:#ff0000\">X</span></div>" +
            "<div><span style=\"display:inline-block;min-width:100px\">Longer:</span> <span style=\"color:#0000ff\">Y</span></div>" +
            "<div style=\"color:#00ff00\">Z</div>");

        float left = Run(content, Green).X;
        float x = Run(content, Red).X;
        float y = Run(content, Blue).X;

        y.Should().BeApproximately(x, 0.1f, "min-width gives both labels the same width");
        x.Should().BeGreaterThanOrEqualTo(left + 100 * Px, "the label box is at least 100px wide");
    }

    [Fact]
    public async Task InlineBlock_ShrinksToFit_AndFollowsTextAlign()
    {
        string content = await RenderAsync(
            "<div style=\"width:400px;text-align:right\"><div style=\"display:inline-block;text-align:left\">" +
            "<div style=\"color:#ff0000\">Short</div><div style=\"color:#0000ff\">A much longer line</div></div></div>" +
            "<div style=\"color:#00ff00\">Z</div>");

        float left = Run(content, Green).X;
        float shortX = Run(content, Red).X;
        float longX = Run(content, Blue).X;

        shortX.Should().BeApproximately(longX, 0.1f, "text-align:left applies inside the inline-block");
        longX.Should().BeGreaterThan(left + 100 * Px,
            "the shrink-to-fit box is right-aligned in the 400px container instead of filling it");
    }

    [Fact]
    public async Task InlineBlock_PaintsItsBackgroundBox()
    {
        string content = await RenderAsync(
            "<div><span style=\"display:inline-block;background:#ff0000;width:50px;height:20px\"></span></div>");

        var (_, _, w, h) = FillRect(content, Red);

        w.Should().BeApproximately(50 * Px, 0.1f);
        h.Should().BeApproximately(20 * Px, 0.1f);
    }

    [Fact]
    public async Task InlineBlock_InAutoTableCell_KeepsItsLineBreak()
    {
        string content = await RenderAsync(
            "<table style=\"width:400px;border-collapse:collapse\"><tr>" +
            "<td style=\"padding:0\">A title that takes some room</td>" +
            "<td style=\"padding:0;text-align:right\"><div style=\"display:inline-block;text-align:left\">" +
            "<span style=\"color:#ff0000\">No: 1</span><br><span style=\"color:#0000ff\">Date: 2</span>" +
            "</div></td></tr></table>");

        var no = Run(content, Red);
        var date = Run(content, Blue);

        date.Y.Should().BeLessThan(no.Y - 5f, "<br> inside the inline-block starts a new line");
        date.X.Should().BeApproximately(no.X, 0.1f, "both lines start at the inline-block's left edge");
    }

    [Fact]
    public async Task NoWrap_DoesNotBreakBetweenAdjacentRuns()
    {
        string content = await RenderAsync(
            "<div style=\"width:40px;white-space:nowrap\"><span style=\"color:#ff0000\">Label:</span> " +
            "<span style=\"color:#0000ff\">Value</span></div>");

        Run(content, Blue).Y.Should().BeApproximately(Run(content, Red).Y, 0.1f,
            "white-space:nowrap keeps both runs on one line even when it overflows");
    }

    [Fact]
    public async Task NoWrapCellContent_SetsTheColumnMinimum()
    {
        string content = await RenderAsync(
            "<table style=\"width:200px;border-collapse:collapse\"><tr>" +
            "<td style=\"padding:0\">Some long text that would happily take every bit of the width</td>" +
            "<td style=\"padding:0\"><div style=\"white-space:nowrap\"><span style=\"color:#ff0000\">Number:</span> " +
            "<span style=\"color:#0000ff\">S50782856</span></div></td></tr></table>");

        var label = Run(content, Red);
        var value = Run(content, Blue);

        value.Y.Should().BeApproximately(label.Y, 0.1f, "the nowrap line is the cell's minimum width");
        value.X.Should().BeGreaterThan(label.X);
    }

    private const string Magenta = "1.0000 0.0000 1.0000";

    [Fact]
    public async Task AdjacentRuns_AreSeparatedOnlyBySourceWhitespace()
    {
        string content = await RenderAsync(
            "<p><span style=\"color:#ff0000\">AB</span><span style=\"color:#0000ff\">CD</span></p>" +
            "<p><span style=\"color:#00ff00\">AB</span> <span style=\"color:#ff00ff\">CD</span></p>");

        float glued = Run(content, Blue).X - Run(content, Red).X;
        float spaced = Run(content, Magenta).X - Run(content, Green).X;

        glued.Should().BeGreaterThan(0f);
        (spaced - glued).Should().BeGreaterThan(1f,
            "only the source whitespace between the spans renders as a space");
    }

    [Fact]
    public async Task TextGluedToAnElement_HasNoSpace()
    {
        string content = await RenderAsync(
            "<p><b style=\"color:#ff0000\">AB</b><span style=\"color:#0000ff\">, CD</span></p>" +
            "<p><span style=\"color:#00ff00\">AB</span><span style=\"color:#ff00ff\"> , CD</span></p>");

        float glued = Run(content, Blue).X - Run(content, Red).X;
        float spaced = Run(content, Magenta).X - Run(content, Green).X;

        (spaced - glued).Should().BeGreaterThan(1f,
            "a run starting without whitespace joins the previous element's last word");
    }

    [Fact]
    public async Task GluedRun_WrapsAsOneWord()
    {
        // Measure one "AAAA" and the space in a wide container.
        string wide = await RenderAsync(
            "<div><span style=\"color:#00ff00\">AAAA</span> <span style=\"color:#ff0000\">AAAA</span>" +
            "<span style=\"color:#0000ff\">AAAA</span></div>");
        float first = Run(wide, Green).X;
        float second = Run(wide, Red).X;
        float third = Run(wide, Blue).X;
        float word = third - second;
        float wordAndSpace = second - first;
        word.Should().BeLessThan(wordAndSpace, "the glued pair has no space between its halves");

        // Room for "AAAA AAAA" plus half a word: the glued "AAAAAAAA" cannot be split.
        float widthPx = (wordAndSpace + word * 1.5f) / Px;
        string narrow = await RenderAsync(
            "<div style=\"width:" + widthPx.ToString("F2", CultureInfo.InvariantCulture) + "px\">" +
            "<span style=\"color:#00ff00\">AAAA</span> <span style=\"color:#ff0000\">AAAA</span>" +
            "<span style=\"color:#0000ff\">AAAA</span></div>");

        var line1 = Run(narrow, Green);
        var red = Run(narrow, Red);
        var blue = Run(narrow, Blue);

        red.Y.Should().BeLessThan(line1.Y - 5f, "the whole glued word moves to the next line");
        red.X.Should().BeApproximately(line1.X, 0.1f);
        blue.Y.Should().BeApproximately(red.Y, 0.1f, "its two halves stay together");
    }

    // Inflate every FlateDecode stream and concatenate as Latin1 text. Streams that are not
    // valid zlib (raw image/font data) are not content streams and are skipped.
    private static string InflateStreams(byte[] pdf)
    {
        var outText = new StringBuilder();
        string ascii = Encoding.Latin1.GetString(pdf);
        int idx = 0;
        while (true)
        {
            int s = ascii.IndexOf("stream", idx, StringComparison.Ordinal);
            if (s < 0) break;
            int dataStart = s + "stream".Length;
            if (dataStart < pdf.Length && pdf[dataStart] == '\r') dataStart++;
            if (dataStart < pdf.Length && pdf[dataStart] == '\n') dataStart++;
            int e = ascii.IndexOf("endstream", dataStart, StringComparison.Ordinal);
            if (e < 0) break;
            int len = e - dataStart;
            if (len > 0)
            {
                try
                {
                    using var ms = new MemoryStream(pdf, dataStart, len);
                    using var z = new ZLibStream(ms, CompressionMode.Decompress);
                    using var dst = new MemoryStream();
                    z.CopyTo(dst);
                    outText.Append(Encoding.Latin1.GetString(dst.ToArray()));
                }
                catch (InvalidDataException)
                {
                    // Not a zlib stream (raw image/font bytes) — not a content stream we assert on.
                }
            }
            idx = e + "endstream".Length;
        }
        return outText.ToString();
    }
}
