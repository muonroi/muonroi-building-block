namespace Muonroi.Pdf.Tests.Font;

public sealed class VietnameseDiacriticTests
{
    private const string FontFamily = "Noto Sans";

    private static (TrueTypeTextMetrics Metrics, TrueTypeFontCollection Collection) BuildMetrics()
    {
        byte[] fontBytes = LoadTestFontBytes();
        var collection = new TrueTypeFontCollection();
        collection.Add(fontBytes);
        return (new TrueTypeTextMetrics(collection), collection);
    }

    [Fact]
    public void VietnamesePrecomposed_CharWidth_Positive()
    {
        var (metrics, _) = BuildMetrics();

        float widthECircumflexAcute = metrics.GetCharWidth('ế', FontFamily, 12f, false, false);
        widthECircumflexAcute.Should().BeGreaterThan(0f, because: "U+1EBF (ế) is a glyph present in Noto Sans");

        float widthEDotBelow = metrics.GetCharWidth('ẹ', FontFamily, 12f, false, false);
        widthEDotBelow.Should().BeGreaterThan(0f, because: "U+1EB9 (ẹ) is a glyph present in Noto Sans");
    }

    [Fact]
    public void MixedLatinVietnamese_LineHeight_Positive()
    {
        var (metrics, _) = BuildMetrics();

        float lineHeight = metrics.GetLineHeight(FontFamily, 12f);
        lineHeight.Should().BeGreaterThan(0f);

        float ascender = metrics.GetAscender(FontFamily, 12f);
        ascender.Should().BeGreaterThan(0f);
    }

    [Fact]
    public void AstralChar_GlyphCollector_CollectedAsSingleCodepoint()
    {
        var (_, collection) = BuildMetrics();

        var inlineBox = new InlineBox
        {
            Text = "𐀀",
            FontFamily = FontFamily,
            FontSize = 12f
        };

        var element = new PositionedElement
        {
            Source = inlineBox,
            Position = new Rect(0, 0, 100, 20),
            PageIndex = 0
        };

        var page = new PositionedPage();
        page.Elements.Add(element);

        var pageList = new PositionedPageList();
        pageList.Pages.Add(page);

        var collector = new GlyphCollector();
        IReadOnlyDictionary<string, IReadOnlySet<int>> result = collector.Collect(pageList, collection);

        // U+10000 is collected as one astral codepoint (Rune-based collection), never as
        // two surrogate halves and never silently skipped.
        result[FontFamily].Should().Contain(0x10000);
        result[FontFamily].Should().NotContain(cp => cp >= 0xD800 && cp <= 0xDFFF);
    }

    // ── Bundled-font integration tests (font gate fix regression, Wave 6) ─────────────────────
    // These tests FAIL before the LayoutEngine font-gate fix (PdfFormatException: FONT-GID-MAP-MISSING)
    // and PASS after it. No @font-face declaration — exercises the bundled Liberation font path.

    /// <summary>
    /// Renders basic serif text using font-family:'Times New Roman' (no @font-face declaration).
    /// Before the font-gate fix this throws FONT-GID-MAP-MISSING because bundled fonts were
    /// not synthesized into EmbeddedFontInfo when no @font-face existed.
    /// </summary>
    [Fact]
    public async Task BundledFont_RendersBasicSerifText_NoFontFace()
    {
        const string html =
            "<html><head><style>p{margin:0;font-family:'Times New Roman';font-size:12pt;}</style></head>" +
            "<body><p>Hello</p></body></html>";

        byte[] pdf = await RenderNoBundledFontFaceAsync(html);

        pdf.Should().NotBeEmpty(because: "render must succeed and produce a non-empty PDF");
        Encoding.Latin1.GetString(pdf, 0, Math.Min(pdf.Length, 8))
            .Should().StartWith("%PDF-", because: "output must start with the PDF magic bytes");
    }

    /// <summary>
    /// Renders Vietnamese text with diacritics using font-family:'Times New Roman' (no @font-face).
    /// Before the font-gate fix, this throws FONT-GID-MAP-MISSING.
    /// Every precomposed character must map to a nonzero glyph in the ToUnicode CMap.
    /// </summary>
    [Fact]
    public async Task BundledFont_RendersVietnameseDiacritics_NoFontFace()
    {
        const string vietnameseText = "Phiếu đăng ký làm hàng — Công ty ABC — Nguyễn Văn A";
        const string html =
            "<html><head><style>p{margin:0;font-family:'Times New Roman';font-size:12pt;}</style></head>" +
            "<body><p>" + vietnameseText + "</p></body></html>";

        byte[] pdf = await RenderNoBundledFontFaceAsync(html);

        pdf.Should().NotBeEmpty(because: "render must succeed and produce a non-empty PDF");
        Encoding.Latin1.GetString(pdf, 0, Math.Min(pdf.Length, 8))
            .Should().StartWith("%PDF-", because: "output must start with the PDF magic bytes");

        // The writer emits ToUnicode as plain bfchar pairs. Glyph names in the
        // compressed font program cannot prove that text extraction works.
        string pdfText = Encoding.Latin1.GetString(pdf);
        foreach (char c in vietnameseText.Where(c => c > 127).Distinct())
        {
            pdfText.Should().MatchRegex($@"(?m)^<(?!0000)[0-9A-F]{{4}}> <{(int)c:X4}>\r?$",
                because: $"the embedded font must map U+{(int)c:X4} to a nonzero glyph");
        }
    }

    private static async Task<byte[]> RenderNoBundledFontFaceAsync(string html)
    {
        // Use a font resolver that returns null for all requests — forces bundled-only path.
        // The NullFontResolver causes FontPipeline to skip @font-face resolution entirely,
        // so only bundled Liberation fonts are available.
        var services = new ServiceCollection();
        services.AddSingleton<IFontResolver>(NullFontResolver.Instance);
        services.AddTestDoubles(PdfServiceTestHarness.ValidConfig());
        services.AddPdf(PdfServiceTestHarness.ValidConfig());
        using ServiceProvider provider = services.BuildServiceProvider();
        var svc = provider.GetRequiredService<IMPdfService>();
        (byte[] bytes, _) = await svc.RenderToBytesAsync(html, new PdfRenderOptions());
        return bytes;
    }

    /// <summary>
    /// Font resolver that returns null for every request.
    /// Forces FontPipeline to skip @font-face resolution so only bundled Liberation fonts
    /// are registered — exercising the bundled-only render path.
    /// </summary>
    private sealed class NullFontResolver : IFontResolver
    {
        public static readonly NullFontResolver Instance = new();
        public ValueTask<ReadOnlyMemory<byte>?> ResolveAsync(FontRequest request, CancellationToken cancellationToken = default)
            => new((ReadOnlyMemory<byte>?)null);
    }

    private static byte[] LoadTestFontBytes()
    {
        using Stream? stream = typeof(VietnameseDiacriticTests).Assembly
            .GetManifestResourceStream("Muonroi.Pdf.Tests.TestResources.TestFont.ttf");
        if (stream is null)
            throw new InvalidOperationException("TestFont.ttf embedded resource not found");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}
