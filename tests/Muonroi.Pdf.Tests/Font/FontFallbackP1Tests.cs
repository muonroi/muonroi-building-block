namespace Muonroi.Pdf.Tests.Font;

using FontStyle = Muonroi.Pdf.Abstractions.FontStyle;

/// <summary>
/// P1 font fallback architecture: CSS font-family stack parsing, coverage-based itemization
/// in inline layout, <see cref="IFontFallbackProvider"/> faces (per-call + DI), and
/// <c>@font-face unicode-range</c> restrictions.
/// </summary>
[Collection(PdfRenderCollection.Name)]
public sealed class FontFallbackP1Tests
{
    private const int Zhong = 0x4E2D; // 中
    private const int Wen = 0x6587;   // 文

    // ── Stack parsing ────────────────────────────────────────────────────────

    [Fact]
    public void FontFamilyStack_Parse_QuotedCommasAndDuplicates()
    {
        FontFamilyStack.Parse("'Custom, Sans', \"Times New Roman\", serif, SERIF")
            .Should().Equal("Custom, Sans", "Times New Roman", "serif");
        FontFamilyStack.Parse("  Liberation   Sans ,Arial,sans-serif ")
            .Should().Equal("Liberation Sans", "Arial", "sans-serif");
        FontFamilyStack.Parse("").Should().BeEmpty();
        FontFamilyStack.Parse(null).Should().BeEmpty();
    }

    [Theory]
    [InlineData("U+4E2D", 0x4E2D, 0x4E2D)]
    [InlineData("U+0600-06FF", 0x0600, 0x06FF)]
    [InlineData("u+4??", 0x0400, 0x04FF)]
    [InlineData("U+1F600-1F64F", 0x1F600, 0x1F64F)]
    public void UnicodeRange_TryParse_Forms(string text, int start, int end)
    {
        UnicodeRange.TryParse(text, out UnicodeRange range).Should().BeTrue();
        range.Start.Should().Be(start);
        range.End.Should().Be(end);
        range.Contains(start).Should().BeTrue();
        range.Contains(end + 1).Should().BeFalse();
    }

    [Theory]
    [InlineData("U+XYZ")]
    [InlineData("U+06FF-0600")]
    [InlineData("U+D800")]
    [InlineData("")]
    [InlineData(null)]
    public void UnicodeRange_TryParse_Invalid(string? text) =>
        UnicodeRange.TryParse(text, out _).Should().BeFalse();

    // ── Itemization (inline layout) ──────────────────────────────────────────

    [Fact]
    public async Task InlineLayout_MixedLatinCjk_SplitsRunsGluedWithResolvedWidths()
    {
        // Stack head Liberation Sans has no CJK; the provider face covers 中/文 at
        // 1000/1000em advance, so at 10pt each CJK run is exactly 10pt wide.
        var provider = new StaticFallbackProvider(new FontFallbackFace(
            "Synthetic CJK", FontWeight.Normal, FontStyle.Normal,
            BuildSyntheticFont((Zhong, 1000), (Wen, 1000), (' ', 250))));
        TrueTypeTextMetrics metrics = await MetricsAsync(provider: provider);

        var box = new InlineBox
        {
            Text = "A中B 文",
            FontFamilies = ["Liberation Sans"],
            FontSize = 10f,
        };
        var output = new List<PositionedElement>();
        new InlineLayoutEngine().Layout([box], Context(metrics), output, pageIndex: 0);

        output.Select(e => e.RenderedText).Should().Equal("A", "中", "B", "文");
        output.Select(e => e.FontFamily).Should().Equal(
            "Liberation Sans", "Synthetic CJK", "Liberation Sans", "Synthetic CJK");
        output[1].Position.Width.Should().BeApproximately(10f, 0.001f);
        // Glued sub-runs of one word: no space inserted between A/中/B.
        output[1].Position.X.Should().BeApproximately(output[0].Position.Right, 0.001f);
        output[2].Position.X.Should().BeApproximately(output[1].Position.Right, 0.001f);
        // The real inter-word space still separates 文.
        output[3].Position.X.Should().BeGreaterThan(output[2].Position.Right);
    }

    [Fact]
    public async Task InlineLayout_Justify_DoesNotStretchInsideWord()
    {
        var provider = new StaticFallbackProvider(new FontFallbackFace(
            "Synthetic CJK", FontWeight.Normal, FontStyle.Normal,
            BuildSyntheticFont((Zhong, 1000))));
        TrueTypeTextMetrics metrics = await MetricsAsync(provider: provider);

        var box = new InlineBox
        {
            Text = "A中 B",
            FontFamilies = ["Liberation Sans"],
            FontSize = 10f,
        };
        var output = new List<PositionedElement>();
        var context = Context(metrics, availableWidth: 200f);
        context.TextAlign = "justify";
        // A forced break makes the justified line a non-last line.
        new InlineLayoutEngine().Layout([box, new LineBreakBox()], context, output, pageIndex: 0);

        output.Select(e => e.RenderedText).Should().Equal("A", "中", "B");
        output[1].Position.X.Should().BeApproximately(output[0].Position.Right, 0.001f,
            because: "justify stretches only the real space, never inside a word");
        output[2].Position.X.Should().BeGreaterThan(output[1].Position.Right + 20f,
            because: "the inter-word gap absorbs the justification slack");
    }

    [Fact]
    public async Task Resolve_StackOrderRespected_ThenProviderOrder()
    {
        // Both stack families cover 'A' (different advances); only Second covers 中.
        var decls = new List<FontFaceDeclaration>
        {
            new("First", FontWeight.Normal, FontStyle.Normal),
            new("Second", FontWeight.Normal, FontStyle.Normal),
        };
        var resolver = new MapFontResolver(new Dictionary<string, byte[]>
        {
            ["First"] = BuildSyntheticFont(('A', 500)),
            ["Second"] = BuildSyntheticFont(('A', 900), (Zhong, 1000)),
        });
        TrueTypeTextMetrics metrics = await MetricsAsync(decls, resolver);

        metrics.TryResolveFontFamily(["First", "Second"], "FirstSecond", 'A',
            false, false, out string a).Should().BeTrue();
        a.Should().Be("First", because: "the first covering stack family wins");
        metrics.TryResolveFontFamily(["Second", "First"], "SecondFirst", 'A',
            false, false, out string a2).Should().BeTrue();
        a2.Should().Be("Second");
        metrics.TryResolveFontFamily(["First", "Second"], "FirstSecond", Zhong,
            false, false, out string zh).Should().BeTrue();
        zh.Should().Be("Second", because: "First has no glyph for 中");

        // Provider order: two fallback faces cover 中, the earlier provider wins.
        var p1 = new StaticFallbackProvider(new FontFallbackFace(
            "Provider One", FontWeight.Normal, FontStyle.Normal, BuildSyntheticFont((Zhong, 1000))));
        var p2 = new StaticFallbackProvider(new FontFallbackFace(
            "Provider Two", FontWeight.Normal, FontStyle.Normal, BuildSyntheticFont((Zhong, 1000))));
        TrueTypeTextMetrics withProviders = await MetricsAsync(providers: [p1, p2]);
        withProviders.TryResolveFontFamily(["Liberation Sans"], "Liberation Sans", Zhong,
            false, false, out string zh2).Should().BeTrue();
        zh2.Should().Be("Provider One");
    }

    // ── unicode-range ────────────────────────────────────────────────────────

    [Fact]
    public async Task Resolve_FontFaceUnicodeRange_RestrictsCandidacy()
    {
        // First's cmap covers 中, but its unicode-range admits only Latin, so 中 must
        // fall through to Second.
        var decls = new List<FontFaceDeclaration>
        {
            new("First", FontWeight.Normal, FontStyle.Normal, [new UnicodeRange(0x0000, 0x00FF)]),
            new("Second", FontWeight.Normal, FontStyle.Normal),
        };
        var resolver = new MapFontResolver(new Dictionary<string, byte[]>
        {
            ["First"] = BuildSyntheticFont(('A', 500), (Zhong, 1000)),
            ["Second"] = BuildSyntheticFont((Zhong, 1000)),
        });
        TrueTypeTextMetrics metrics = await MetricsAsync(decls, resolver);

        metrics.TryResolveFontFamily(["First", "Second"], "FirstSecond", Zhong,
            false, false, out string zh).Should().BeTrue();
        zh.Should().Be("Second");
        metrics.TryResolveFontFamily(["First", "Second"], "FirstSecond", 'A',
            false, false, out string a).Should().BeTrue();
        a.Should().Be("First", because: "'A' is inside First's unicode-range");
    }

    [Fact]
    public async Task Render_FallbackFaceRangesExcludeCjk_ReportsMissingGlyph()
    {
        var provider = new StaticFallbackProvider(new FontFallbackFace(
            "Synthetic CJK", FontWeight.Normal, FontStyle.Normal,
            BuildSyntheticFont((Zhong, 1000)),
            Ranges: [new UnicodeRange(0x0000, 0x00FF)]));
        var options = new PdfRenderOptions { FontFallbackProvider = provider };

        (_, PdfRenderResult result) = await RenderAsync(
            "<html><body><p style=\"font-family:'Liberation Sans'\">A中</p></body></html>", options);

        result.Diagnostics.Should().ContainSingle(d =>
            d.RuleId == "font.missing-glyph" && d.Message.Contains("U+4E2D"));
    }

    [Fact]
    public async Task Render_FontFaceUnicodeRangeInCss_IsHonored()
    {
        // @font-face First is restricted to Latin in CSS; the resolver returns a font that
        // covers 中 for both families, but itemization must skip First for 中 and the
        // render must still succeed via Second with no missing-glyph warning.
        string html = "<html><head><style>" +
            "@font-face{font-family:'First';src:url(a.ttf);unicode-range:U+0000-00FF}" +
            "@font-face{font-family:'Second';src:url(b.ttf)}" +
            "p{font-family:'First','Second'}</style></head>" +
            "<body><p>A中</p></body></html>";
        var options = new PdfRenderOptions
        {
            FontResolver = new MapFontResolver(new Dictionary<string, byte[]>
            {
                ["First"] = BuildSyntheticFont(('A', 500), (Zhong, 1000), (' ', 250)),
                ["Second"] = BuildSyntheticFont((Zhong, 1000), (' ', 250)),
            }),
        };

        (_, PdfRenderResult result) = await RenderAsync(html, options);

        result.Diagnostics.Should().BeEmpty();
    }

    // ── End-to-end renders ───────────────────────────────────────────────────

    [Fact]
    public async Task Render_MixedLatinCjkWithFallbackProvider_NoMissingGlyph()
    {
        var provider = new StaticFallbackProvider(new FontFallbackFace(
            "Synthetic CJK", FontWeight.Normal, FontStyle.Normal,
            BuildSyntheticFont((Zhong, 1000), (Wen, 1000), (' ', 250))));
        var options = new PdfRenderOptions { FontFallbackProvider = provider };

        (byte[] pdf, PdfRenderResult result) = await RenderAsync(
            "<html><body><p style=\"font-family:'Liberation Sans',sans-serif\">Hello 中文 world</p></body></html>",
            options);

        result.Diagnostics.Should().BeEmpty();
        string pdfText = Encoding.Latin1.GetString(pdf);
        pdfText.Should().Contain("<4E2D>", because: "the fallback subset's ToUnicode maps 中");
        pdfText.Should().Contain("<6587>", because: "the fallback subset's ToUnicode maps 文");
    }

    [Fact]
    public async Task Render_ArabicWithNotoNaskhFallback_EmbeddedAndShaped()
    {
        var options = new PdfRenderOptions { FontFallbackProvider = NaskhProvider() };

        (byte[] pdf, PdfRenderResult result) = await RenderAsync(
            "<html><body><p style=\"font-family:'Liberation Sans',sans-serif\">Hello مرحبا سلام</p></body></html>",
            options);

        result.Diagnostics.Should().BeEmpty(
            because: "Arabic resolves to the Naskh fallback, which has the presentation forms");
        string pdfText = Encoding.Latin1.GetString(pdf);
        pdfText.Should().Contain("Naskh", because: "the used fallback face is embedded");
        pdfText.Should().MatchRegex(@"(?m)^<[0-9A-F]{4}> <0627>\r?$",
            because: "shaped alef extracts as logical U+0627 via ToUnicode");
    }

    [Fact]
    public async Task Render_UnusedFallbackFace_NotEmbedded()
    {
        var options = new PdfRenderOptions { FontFallbackProvider = NaskhProvider() };

        (byte[] pdf, PdfRenderResult result) = await RenderAsync(
            "<html><body><p style=\"font-family:'Liberation Sans'\">Plain Latin only</p></body></html>",
            options);

        result.Diagnostics.Should().BeEmpty();
        Encoding.Latin1.GetString(pdf).Should().NotContain("Naskh",
            because: "a fallback face no text resolves to is never subset or embedded");
    }

    [Fact]
    public async Task Render_VietnameseWithStackAndFallback_NoRegression()
    {
        var options = new PdfRenderOptions { FontFallbackProvider = NaskhProvider() };

        (byte[] pdf, PdfRenderResult result) = await RenderAsync(
            "<html><body><p style=\"font-family:'Liberation Sans',Arial,sans-serif\">" +
            "Phiếu đăng ký — Tiếng Việt có dấu, đồng</p></body></html>",
            options);

        result.Diagnostics.Should().BeEmpty();
        Encoding.Latin1.GetString(pdf).Should().NotContain("Naskh");
    }

    [Fact]
    public async Task Render_DiRegisteredProviders_MergeInOrder()
    {
        var services = new ServiceCollection();
        services.AddTestDoubles(PdfServiceTestHarness.ValidConfig());
        services.AddPdfFontFallbackProvider(new StaticFallbackProvider(
            new FontFallbackFace("Synthetic CJK", FontWeight.Normal, FontStyle.Normal,
                BuildSyntheticFont((Zhong, 1000), (' ', 250)))));
        services.AddPdfFontFallbackProvider(NaskhProvider());
        services.AddPdf(PdfServiceTestHarness.ValidConfig());
        using var provider = services.BuildServiceProvider();
        var svc = provider.GetRequiredService<IMPdfService>();

        (_, PdfRenderResult result) = await svc.RenderToBytesAsync(
            "<html><body><p style=\"font-family:'Liberation Sans'\">中 مرحبا</p></body></html>",
            new PdfRenderOptions());

        result.Diagnostics.Should().BeEmpty(
            because: "both DI providers contribute fallback faces");
    }

    [Fact]
    public async Task Render_NativeFontStylesWithFallback_BindsPerSegment()
    {
        var options = new PdfRenderOptions
        {
            FontFallbackProvider = NaskhProvider(),
            PreferNativeFontStyles = true,
        };

        (byte[] pdf, PdfRenderResult result) = await RenderAsync(
            "<html><body><p style=\"font-family:'Liberation Sans'\"><b>Bold مرحبا</b> plain</p></body></html>",
            options);

        result.Diagnostics.Should().BeEmpty();
        Encoding.Latin1.GetString(pdf).Should().Contain("Naskh");
    }

    [Fact]
    public async Task Render_TableNowrapBreakAllAndHeader_FallbackEverywhere()
    {
        var provider = new StaticFallbackProvider(new FontFallbackFace(
            "Synthetic CJK", FontWeight.Normal, FontStyle.Normal,
            BuildSyntheticFont((Zhong, 1000), (Wen, 1000), (' ', 250))));
        var options = new PdfRenderOptions
        {
            FontFallbackProvider = provider,
            Header = new PdfHeaderFooter { CenterHtml = "<span>中文 header</span>" },
        };
        string html = "<html><body style=\"font-family:'Liberation Sans'\">" +
            "<table><tr><td>中文 cell</td><td>Latin</td></tr></table>" +
            "<p style=\"white-space:nowrap\">nowrap 中文 text</p>" +
            "<p style=\"width:30px;word-break:break-all\">A中中中中B</p>" +
            "</body></html>";

        (_, PdfRenderResult result) = await RenderAsync(html, options);

        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task RenderMultiPage_FallbackGlyphInLaterFragment_Embedded()
    {
        using var provider = PdfServiceTestHarness.BuildProvider();
        var svc = provider.GetRequiredService<IMPdfService>();
        using var stream = new MemoryStream();
        var options = new PdfRenderOptions
        {
            FontFallbackProvider = new StaticFallbackProvider(new FontFallbackFace(
                "Synthetic CJK", FontWeight.Normal, FontStyle.Normal,
                BuildSyntheticFont((Zhong, 1000), (' ', 250)))),
        };

        PdfRenderResult result = await svc.RenderMultiPageAsync(
            [
                "<html><body><p style=\"font-family:'Liberation Sans'\">Latin</p></body></html>",
                "<html><body><p style=\"font-family:'Liberation Sans'\">中</p></body></html>",
            ], stream, options);

        result.Diagnostics.Should().BeEmpty();
        Encoding.Latin1.GetString(stream.ToArray()).Should().Contain("<4E2D>");
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static StaticFallbackProvider NaskhProvider() => new(new FontFallbackFace(
        "Noto Naskh Arabic", FontWeight.Normal, FontStyle.Normal, LoadNaskhBytes(),
        Ranges: [new UnicodeRange(0x0600, 0x06FF), new UnicodeRange(0xFE70, 0xFEFF)]));

    private static byte[] LoadNaskhBytes()
    {
        using Stream stream = typeof(FontFallbackP1Tests).Assembly
            .GetManifestResourceStream("Muonroi.Pdf.Tests.TestResources.NotoNaskhArabic-Regular.ttf")
            ?? throw new InvalidOperationException("NotoNaskhArabic-Regular.ttf embedded resource not found");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static async Task<(byte[] Pdf, PdfRenderResult Result)> RenderAsync(
        string html, PdfRenderOptions options)
    {
        using var provider = PdfServiceTestHarness.BuildProvider();
        var svc = provider.GetRequiredService<IMPdfService>();
        return await svc.RenderToBytesAsync(html, options);
    }

    private static LayoutContext Context(ITextMetrics metrics, float availableWidth = 400f) => new()
    {
        PageWidth = 595f,
        PageHeight = 842f,
        AvailableWidth = availableWidth,
        CurrentY = 0f,
        TextMetrics = metrics,
    };

    private static async Task<TrueTypeTextMetrics> MetricsAsync(
        List<FontFaceDeclaration>? decls = null,
        IFontResolver? resolver = null,
        IFontFallbackProvider? provider = null,
        IReadOnlyList<IFontFallbackProvider>? providers = null)
    {
        var doc = new FakeStyledDocument(new FakeStyledNode("html"),
            fontFaces: decls ?? new List<FontFaceDeclaration>());
        IReadOnlyList<IFontFallbackProvider>? all = providers
            ?? (provider is null ? null : [provider]);
        (TrueTypeTextMetrics metrics, _, _) = await new FontPipeline().ResolveAsync(
            doc, resolver ?? new MapFontResolver(new Dictionary<string, byte[]>()),
            new PdfConfigs.PdfLimits(), CancellationToken.None, all);
        return metrics;
    }

    private sealed class StaticFallbackProvider(params FontFallbackFace[] faces) : IFontFallbackProvider
    {
        public IReadOnlyList<FontFallbackFace> GetFallbackFaces() => faces;
    }

    private sealed class MapFontResolver(IReadOnlyDictionary<string, byte[]> fonts) : IFontResolver
    {
        public ValueTask<ReadOnlyMemory<byte>?> ResolveAsync(
            FontRequest request, CancellationToken cancellationToken = default) =>
            new(fonts.TryGetValue(request.Family, out byte[]? bytes)
                ? new ReadOnlyMemory<byte>(bytes)
                : null);
    }

    /// <summary>
    /// Minimal TrueType font (empty outlines, format-12 cmap) mapping each given codepoint
    /// to its own glyph with the given advance (unitsPerEm = 1000).
    /// </summary>
    private static byte[] BuildSyntheticFont(params (int Codepoint, int Advance)[] glyphs)
    {
        int glyphCount = glyphs.Length + 1; // + .notdef

        byte[] head = new byte[54];
        BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(18), 1000);
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(50), 1);

        byte[] hhea = new byte[36];
        BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(4), 800);
        BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(6), -200);
        BinaryPrimitives.WriteUInt16BigEndian(hhea.AsSpan(34), (ushort)glyphCount);

        byte[] maxp = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(maxp, 0x00010000u);
        BinaryPrimitives.WriteUInt16BigEndian(maxp.AsSpan(4), (ushort)glyphCount);

        byte[] hmtx = new byte[glyphCount * 4];
        BinaryPrimitives.WriteUInt16BigEndian(hmtx, 500); // .notdef
        for (int i = 0; i < glyphs.Length; i++)
            BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan((i + 1) * 4), (ushort)glyphs[i].Advance);

        byte[] loca = new byte[(glyphCount + 1) * 4];
        byte[] post = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(post, 0x00030000u);

        var tables = new List<(string Tag, byte[] Data)>
        {
            ("cmap", BuildCmap12(glyphs)),
            ("glyf", []),
            ("head", head),
            ("hhea", hhea),
            ("hmtx", hmtx),
            ("loca", loca),
            ("maxp", maxp),
            ("post", post),
        };

        int headerSize = 12 + tables.Count * 16;
        int total = headerSize + tables.Sum(t => (t.Data.Length + 3) & ~3);
        byte[] sfnt = new byte[total];
        BinaryPrimitives.WriteUInt32BigEndian(sfnt, 0x00010000u);
        BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(4), (ushort)tables.Count);

        int pos = headerSize;
        for (int i = 0; i < tables.Count; i++)
        {
            (string tag, byte[] data) = tables[i];
            int rec = 12 + i * 16;
            Encoding.ASCII.GetBytes(tag, sfnt.AsSpan(rec, 4));
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(rec + 8), (uint)pos);
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(rec + 12), (uint)data.Length);
            data.CopyTo(sfnt.AsSpan(pos));
            pos += (data.Length + 3) & ~3;
        }
        return sfnt;
    }

    private static byte[] BuildCmap12((int Codepoint, int Advance)[] glyphs)
    {
        var sorted = glyphs
            .Select((g, i) => (g.Codepoint, Gid: i + 1))
            .OrderBy(g => g.Codepoint)
            .ToArray();

        var fmt12 = new MemoryStream();
        void W16(ushort v) { fmt12.WriteByte((byte)(v >> 8)); fmt12.WriteByte((byte)v); }
        void W32(uint v)
        {
            fmt12.WriteByte((byte)(v >> 24)); fmt12.WriteByte((byte)(v >> 16));
            fmt12.WriteByte((byte)(v >> 8)); fmt12.WriteByte((byte)v);
        }

        W16(12); W16(0);
        W32((uint)(16 + sorted.Length * 12));
        W32(0);
        W32((uint)sorted.Length);
        foreach ((int cp, int gid) in sorted)
        {
            W32((uint)cp); W32((uint)cp); W32((uint)gid);
        }

        var cmap = new MemoryStream();
        void C16(ushort v) { cmap.WriteByte((byte)(v >> 8)); cmap.WriteByte((byte)v); }
        void C32(uint v)
        {
            cmap.WriteByte((byte)(v >> 24)); cmap.WriteByte((byte)(v >> 16));
            cmap.WriteByte((byte)(v >> 8)); cmap.WriteByte((byte)v);
        }
        C16(0); C16(1);
        C16(3); C16(10); C32(12);
        cmap.Write(fmt12.ToArray());
        return cmap.ToArray();
    }
}
