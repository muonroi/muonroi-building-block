namespace Muonroi.Pdf.Tests.Service;

/// <summary>
/// Regression guards for gaps found while evaluating Muonroi.Pdf as a DinkToPdf replacement:
/// <list type="number">
///   <item>Text nodes directly inside a block (<c>&lt;p&gt;</c>, <c>&lt;div&gt;</c>, <c>&lt;td&gt;</c>)
///   must inherit <c>color</c> / <c>font-size</c> from their parent element (CSS 2.1 §6.2). Before
///   the fix the text-node box got an empty style and always rendered 12pt black.</item>
///   <item><see cref="IMPdfService.RenderMultiPageAsync"/> must honour
///   <see cref="PdfRenderOptions.UserStyleSheet"/> and <see cref="PdfRenderOptions.Header"/> /
///   <see cref="PdfRenderOptions.Footer"/>, numbering pages across the whole merged document.</item>
/// </list>
/// Content-stream operators are asserted on the inflated FlateDecode streams.
/// </summary>
[Collection(PdfRenderCollection.Name)]
public sealed class TextInheritanceAndMultiPageOptionsTests
{
    private const string FontFace =
        "<style>@font-face{font-family:serif;src:url(test.ttf);}</style>";

    private const string RedFill = "1.0000 0.0000 0.0000 rg";
    private const string BlueFill = "0.0000 0.0000 1.0000 rg";
    private const string GreenFill = "0.0000 1.0000 0.0000 rg";

    private static string Doc(string bodyInner, string headExtra = "") =>
        "<html><head>" + FontFace + headExtra + "</head><body>" + bodyInner + "</body></html>";

    private static PdfRenderOptions Options(
        string? userStyleSheet = null, PdfHeaderFooter? header = null) => new()
    {
        TemplateId = PdfServiceTestHarness.TemplateId,
        UserStyleSheet = userStyleSheet,
        Header = header,
    };

    private static async Task<(string Content, PdfRenderResult Meta)> RenderAsync(string html, PdfRenderOptions options)
    {
        using ServiceProvider provider = PdfServiceTestHarness.BuildProvider();
        var svc = provider.GetRequiredService<IMPdfService>();
        using var ms = new MemoryStream();
        PdfRenderResult meta = await svc.RenderAsync(html, ms, options, default);
        return (InflateStreams(ms.ToArray()), meta);
    }

    private static async Task<(string Content, PdfRenderResult Meta)> RenderMultiAsync(
        IReadOnlyList<string> pages, PdfRenderOptions options)
    {
        using ServiceProvider provider = PdfServiceTestHarness.BuildProvider();
        var svc = provider.GetRequiredService<IMPdfService>();
        using var ms = new MemoryStream();
        PdfRenderResult meta = await svc.RenderMultiPageAsync(pages, ms, options, default);
        return (InflateStreams(ms.ToArray()), meta);
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        int count = 0;
        int idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += needle.Length;
        }
        return count;
    }

    // Inflate every FlateDecode stream and concatenate as Latin1 text (same approach as
    // RotateWatermarkRenderTests). Streams that are not valid zlib are skipped.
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
                    // Not a zlib stream (e.g. raw image data) — not a content stream we assert on.
                }
            }
            idx = e + "endstream".Length;
        }
        return outText.ToString();
    }

    // ── 1. Text-node inheritance ────────────────────────────────────────────────

    [Theory]
    [InlineData("normal")]
    [InlineData("nowrap")]
    public async Task RightHeader_AlignsUsingPrintedCounterWidth(string whiteSpace)
    {
        PdfRenderOptions Header(string text) => Options(header: new PdfHeaderFooter(
            RightHtml: $"<span style='color:#ff0000;white-space:{whiteSpace}'>Page {text}</span>"));
        var (actual, _) = await RenderAsync(Doc("Body"), Header("counter(page)/counter(pages)"));
        var (literal, _) = await RenderAsync(Doc("Body"), Header("1/1"));
        const string red = "1.0000 0.0000 0.0000";
        BoxModelLayoutTests.TextX(actual, red).Should().BeApproximately(BoxModelLayoutTests.TextX(literal, red), 0.1f);
    }

    [Fact]
    public async Task BlockText_InheritsColor_FromInlineStyle()
    {
        (string content, _) = await RenderAsync(Doc("<p style=\"color:#ff0000\">X</p>"), Options());

        content.Should().Contain(RedFill,
            because: "a text node inherits color from its <p> parent (CSS 2.1 §6.2)");
    }

    [Fact]
    public async Task BlockText_InheritsFontSize()
    {
        (string content, _) = await RenderAsync(Doc("<div style=\"font-size:30px\">X</div>"), Options());

        content.Should().Contain("22.50 Tf",
            because: "30px = 22.5pt must reach the text node inside the <div>");
    }

    [Fact]
    public async Task BlockText_InheritsColor_ThroughNestedBlocks()
    {
        (string content, _) = await RenderAsync(
            Doc("<div style=\"color:#0000ff\"><p>X</p></div>"), Options());

        content.Should().Contain(BlueFill,
            because: "color inherits div → p → text node");
    }

    [Fact]
    public async Task TableCellText_InheritsColor_FromStyleRule()
    {
        (string content, _) = await RenderAsync(
            Doc("<table><tr><td class=\"r\">X</td></tr></table>", "<style>.r{color:#ff0000}</style>"),
            Options());

        content.Should().Contain(RedFill, because: "text inside a styled <td> inherits its color");
    }

    [Fact]
    public async Task BlockText_InheritsColor_FromUserStyleSheet()
    {
        (string content, _) = await RenderAsync(Doc("<p>X</p>"), Options(userStyleSheet: "p{color:#ff0000}"));

        content.Should().Contain(RedFill, because: "options.UserStyleSheet participates in the cascade");
    }

    [Theory]
    [InlineData("-1px")]
    [InlineData("-50%")]
    public async Task NegativeLineHeight_IsIgnored_LikeNormal(string lineHeight)
    {
        // Negative line-height is invalid CSS (CSS 2.1 §10.8.1) and must be ignored. Real TCIS
        // templates (GTND_F "Kiểm tra / CONTAINER" cell) carry line-height:-1px; honouring it
        // stacked both lines on the same baseline.
        static List<double> BaselineYs(string content) =>
            Regex.Matches(content, @"1 0 0 1 [\d.]+ ([\d.]+) Tm")
                .Select(m => double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
                .Distinct().ToList();

        (string normal, _) = await RenderAsync(Doc("<p>Line one<br/>Line two</p>"), Options());
        (string negative, _) = await RenderAsync(
            Doc($"<p style=\"line-height:{lineHeight}\">Line one<br/>Line two</p>"), Options());

        BaselineYs(negative).Should().Equal(BaselineYs(normal),
            because: "an invalid negative line-height falls back to 'normal'");
    }

    [Fact]
    public async Task NowrapText_CollapsesSourceWhitespace()
    {
        // white-space:nowrap collapses whitespace exactly like 'normal' (CSS 2.1 §16.6.1); only
        // pre/pre-wrap preserve it. Text nodes now inherit nowrap, so source newlines/indentation
        // must not be emitted as glyphs (they rendered as a long run that right-alignment pushed
        // off-page in the TCIS eEir header).
        (string content, _) = await RenderAsync(
            Doc("<div style=\"white-space:nowrap\">\n                    AAA: x\n                </div>"), Options());

        List<int> glyphCounts = Regex.Matches(content, @"<([0-9A-F]+)> Tj")
            .Select(m => m.Groups[1].Value.Length / 4).ToList();
        glyphCounts.Should().Equal(new[] { 6 },
            because: "the nowrap run is exactly 'AAA: x' (6 glyphs) once whitespace is collapsed");
    }

    // ── 2. RenderMultiPageAsync honours UserStyleSheet + Header ────────────────

    [Fact]
    public async Task MultiPage_AppliesUserStyleSheet()
    {
        (string content, _) = await RenderMultiAsync(
            new[] { Doc("<p>A</p>"), Doc("<p>B</p>") },
            Options(userStyleSheet: "p{color:#ff0000}"));

        content.Should().Contain(RedFill,
            because: "RenderMultiPageAsync must cascade options.UserStyleSheet like RenderAsync does");
    }

    [Fact]
    public async Task MultiPage_StampsApiHeader_OnEveryFragmentPage()
    {
        var header = new PdfHeaderFooter(
            RightHtml: "<span style=\"color:#00ff00\">Trang counter(page)/counter(pages)</span>",
            HeightMm: 8);

        (string one, PdfRenderResult oneMeta) = await RenderMultiAsync(
            new[] { Doc("<p>A</p>") }, Options(header: header));
        (string two, PdfRenderResult twoMeta) = await RenderMultiAsync(
            new[] { Doc("<p>A</p>"), Doc("<p>B</p>") }, Options(header: header));

        oneMeta.PageCount.Should().Be(1);
        twoMeta.PageCount.Should().Be(2);

        int perPage = CountOccurrences(one, GreenFill);
        perPage.Should().BeGreaterThan(0, because: "the header must be stamped in multi-page mode");
        CountOccurrences(two, GreenFill).Should().Be(perPage * 2,
            because: "every page of every fragment carries the running header");
    }

    [Fact]
    public async Task MultiPage_GlyphsUsedOnlyInLaterFragments_AreEmbedded()
    {
        // Fragment 2 uses glyphs (Z, ữ, 9) that never appear in fragment 1, and the header's global
        // page numbers ("Trang 2/2") use digits that pass-1 fragment-local numbering never produced.
        // Each fragment subsets the font independently; the merged PDF keeps one subset per
        // family, so every glyph must be in that subset — otherwise the writer emits GID 0000
        // (.notdef) and the text renders as blank boxes.
        var header = new PdfHeaderFooter(RightHtml: "Trang counter(page)/counter(pages)", HeightMm: 8);

        (string content, PdfRenderResult meta) = await RenderMultiAsync(
            new[] { Doc("<p>AAAA</p>"), Doc("<p>ZZZZ ữữ 9999</p>") }, Options(header: header));

        meta.PageCount.Should().Be(2);
        Regex.IsMatch(content, @"<(?:[0-9A-F]{4})*0000(?:[0-9A-F]{4})*> Tj").Should().BeFalse(
            because: "no glyph may fall back to .notdef (GID 0000) in a merged multi-page document");
    }

    [Fact]
    public async Task MultiPage_WithoutHeader_HasNoHeaderFill()
    {
        (string content, _) = await RenderMultiAsync(
            new[] { Doc("<p>A</p>"), Doc("<p>B</p>") }, Options());

        content.Should().NotContain(GreenFill);
    }
}
