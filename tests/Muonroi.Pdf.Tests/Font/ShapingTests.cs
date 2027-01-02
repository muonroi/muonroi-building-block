namespace Muonroi.Pdf.Tests.Font;

using Muonroi.Pdf.Fonts.NotoArabic;
using Muonroi.Pdf.Fonts.NotoColorEmoji;
using Muonroi.Pdf.Fonts.NotoEmoji;
using Muonroi.Pdf.Fonts.NotoSansJP;
using Muonroi.Pdf.Fonts.NotoSansKR;
using Muonroi.Pdf.Manipulation;
using FontStyle = Muonroi.Pdf.Abstractions.FontStyle;

/// <summary>
/// Complex-text shaping (GSUB/GPOS subset), CBDT color emoji, and the
/// NotoSansJP / NotoSansKR / NotoColorEmoji font packages. Glyph-id
/// expectations are cross-checked against HarfBuzz (hb-shape) on the same
/// vendored font bytes; Devanagari/Thai faces are test fixtures (OFL-1.1,
/// see TestResources/NotoSansDevanagariThai-LICENSE.txt) because no shipped
/// Devanagari/Thai package exists yet.
/// </summary>
[Collection(PdfRenderCollection.Name)]
public sealed class ShapingTests
{
    private static byte[] ResourceBytes(string name)
    {
        using Stream stream = typeof(ShapingTests).Assembly
            .GetManifestResourceStream($"Muonroi.Pdf.Tests.TestResources.{name}")!;
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static TrueTypeFontFace Face(byte[] bytes) =>
        TrueTypeFontFace.TryParse(bytes)!;

    private static TrueTypeFontFace ProviderFace(IFontFallbackProvider provider) =>
        Face(provider.GetFallbackFaces()[0].Bytes.ToArray());

    private static List<ShapedGlyphItem> Visible(ShapedRun run) =>
        run.Glyphs.Where(g => !g.Hidden).ToList();

    // Raw PDF text plus every FlateDecode stream inflated, for content asserts
    // that must see through compressed object/content streams.
    private static string InflateStreams(byte[] pdf)
    {
        var sb = new StringBuilder(Encoding.Latin1.GetString(pdf));
        for (int i = 0; i + 6 < pdf.Length; i++)
        {
            if (pdf[i] != (byte)'s' || Encoding.Latin1.GetString(pdf, i, 6) != "stream")
                continue;
            int start = i + 6;
            if (start < pdf.Length && pdf[start] == (byte)'\r') start++;
            if (start < pdf.Length && pdf[start] == (byte)'\n') start++;
            int end = pdf.AsSpan(start).IndexOf("endstream"u8);
            if (end < 0) break;
            try
            {
                using var input = new MemoryStream(pdf, start, end);
                using var zlib = new ZLibStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                zlib.CopyTo(output);
                sb.Append(Encoding.Latin1.GetString(output.ToArray()));
            }
            catch (InvalidDataException)
            {
                // Not a zlib stream (image data, font file): skip.
            }
            i = start + end;
        }
        return sb.ToString();
    }

    private sealed class StaticProvider(params FontFallbackFace[] faces)
        : IFontFallbackProvider
    {
        public IReadOnlyList<FontFallbackFace> GetFallbackFaces() => faces;
    }

    private static IFontFallbackProvider DevanagariThaiProvider() => new StaticProvider(
        new FontFallbackFace("Noto Sans Devanagari", FontWeight.Normal, FontStyle.Normal,
            ResourceBytes("NotoSansDevanagari-Regular.ttf"),
            [new UnicodeRange(0x0900, 0x097F)]),
        new FontFallbackFace("Noto Sans Thai", FontWeight.Normal, FontStyle.Normal,
            ResourceBytes("NotoSansThai-Regular.ttf"),
            [new UnicodeRange(0x0E00, 0x0E7F)]));

    private static async Task<(byte[] Pdf, PdfRenderResult Result, string Text)> Render(
        string bodyHtml, params IFontFallbackProvider[] providers)
    {
        var svc = MPdf.Create(fontFallbackProviders: providers);
        string html = "<html><body style=\"font-family:'Liberation Sans',sans-serif\">" +
                      bodyHtml + "</body></html>";
        (byte[] pdf, PdfRenderResult result) =
            await svc.RenderToBytesAsync(html, new PdfRenderOptions());
        IReadOnlyList<string> pages = await PdfManipulator.ExtractTextAsync(pdf);
        return (pdf, result, string.Join("\n", pages));
    }

    // ── Devanagari: conjuncts, reph, i-matra ────────────────────────────────

    [Fact]
    public void Devanagari_Kshatriya_ConjunctsAndIMatraVariant()
    {
        TrueTypeFontFace face = Face(ResourceBytes("NotoSansDevanagari-Regular.ttf"));
        ShapedRun run = ComplexTextShaper.Shape(face, "क्षत्रिय", baseRtl: false);
        // HarfBuzz: ksha ligature, i-matra variant .04, tra conjunct, ya.
        Visible(run).Select(g => (int)g.Gid).Should().Equal(90, 541, 303, 81);
        Visible(run)[0].Cluster.Should().Equal(0x0915, 0x094D, 0x0937);
        Visible(run)[1].Cluster.Should().Equal(0x093F);
    }

    [Fact]
    public void Devanagari_Karma_RephMovesToSyllableEnd()
    {
        TrueTypeFontFace face = Face(ResourceBytes("NotoSansDevanagari-Regular.ttf"));
        ShapedRun run = ComplexTextShaper.Shape(face, "कर्म", baseRtl: false);
        List<ShapedGlyphItem> glyphs = Visible(run);
        glyphs.Should().HaveCount(3);
        glyphs[^1].Gid.Should().Be(502); // reph, drawn last over ma
        glyphs[^1].Cluster.Should().Equal(0x0930, 0x094D);
    }

    [Fact]
    public void Devanagari_ZwjHalfForm_ZwnjExplicitHalant()
    {
        TrueTypeFontFace face = Face(ResourceBytes("NotoSansDevanagari-Regular.ttf"));
        ShapedRun zwj = ComplexTextShaper.Shape(face, "क्\u200Dष", baseRtl: false);
        Visible(zwj)[0].Advance.Should().Be(550); // half-ka (HarfBuzz)
        Visible(zwj)[0].Cluster.Should().Contain(0x200D);
        ShapedRun zwnj = ComplexTextShaper.Shape(face, "क्\u200Cष", baseRtl: false);
        Visible(zwnj)[0].Advance.Should().Be(768); // full ka, explicit virama follows
    }

    // ── Thai: sara-am decomposition, small tone mark ────────────────────────

    [Fact]
    public void Thai_Nam_SaraAmDecomposesToneBetweenComponents()
    {
        TrueTypeFontFace face = Face(ResourceBytes("NotoSansThai-Regular.ttf"));
        ShapedRun run = ComplexTextShaper.Shape(face, "น้ำ", baseRtl: false);
        // HarfBuzz: na, nikhahit, tone.small (x-offset -29), sara-aa.
        Visible(run).Select(g => (int)g.Gid).Should().Equal(63, 59, 49, 78);
        Visible(run)[2].XOffset.Should().Be(-29);
    }

    [Fact]
    public void Thai_KuayTiao_SecondToneUsesSmallVariant()
    {
        TrueTypeFontFace face = Face(ResourceBytes("NotoSansThai-Regular.ttf"));
        ShapedRun run = ComplexTextShaper.Shape(face, "ก๋วยเตี๋ยว", baseRtl: false);
        Visible(run).Select(g => (int)g.Gid).Should().Contain(41); // tone .small
    }

    // ── Arabic: contextual forms, lam-alef, decomposition ───────────────────

    [Fact]
    public void Arabic_Marhaba_ContextualFormsAndDotDecomposition()
    {
        TrueTypeFontFace face = ProviderFace(new NotoArabicFontFallbackProvider());
        ShapedRun run = ComplexTextShaper.Shape(face, "مرحبا", baseRtl: true);
        List<ShapedGlyphItem> glyphs = Visible(run);
        // Logical order retained; visual X decreases (RTL).
        glyphs[0].Cluster.Should().Contain(0x0645); // meem first logically
        glyphs[0].VisualDrawX.Should().BeGreaterThan(glyphs[^1].VisualDrawX);
        // Beh decomposes to dotless base + dot mark with an empty cluster.
        glyphs.Should().Contain(g => g.Cluster.Length == 0);
    }

    [Fact]
    public void Arabic_LamAlef_RligForms()
    {
        TrueTypeFontFace face = ProviderFace(new NotoArabicFontFallbackProvider());
        ShapedRun run = ComplexTextShaper.Shape(face, "لا", baseRtl: true);
        // rlig lam.init + alef.fina forms (HarfBuzz advances 218/300).
        Visible(run).Select(g => g.Advance).Should().Equal(218, 300);
        Visible(run)[0].Cluster.Should().Equal(0x0644);
        Visible(run)[1].Cluster.Should().Equal(0x0627);
    }

    // ── Emoji sequences ─────────────────────────────────────────────────────

    [Theory]
    [InlineData("👨‍👩‍👧‍👦", 2120)] // family ZWJ
    [InlineData("👩‍💻", 2413)]     // woman technologist
    [InlineData("🇻🇳", 1780)]       // flag VN
    [InlineData("1️⃣", 1485)]       // keycap 1
    [InlineData("👍🏽", 2066)]       // thumb + skin tone
    [InlineData("❤️", 168)]        // heart + VS16
    public void ColorEmoji_SequencesShapeToSingleGlyph(string text, int expectedGid)
    {
        TrueTypeFontFace face = ProviderFace(new NotoColorEmojiFontFallbackProvider());
        face.IsColorBitmapFont.Should().BeTrue();
        ShapedRun run = ComplexTextShaper.Shape(face, text, baseRtl: false);
        List<ShapedGlyphItem> glyphs = Visible(run);
        glyphs.Should().HaveCount(1);
        glyphs[0].Gid.Should().Be((ushort)expectedGid);
        glyphs[0].Cluster.Length.Should().BeGreaterThan(1);
    }

    [Fact]
    public void MonochromeEmoji_ZwjFamilyShapesToSingleGlyph()
    {
        TrueTypeFontFace face = ProviderFace(new NotoEmojiFontFallbackProvider());
        ShapedRun run = ComplexTextShaper.Shape(face, "👨‍👩‍👧‍👦", baseRtl: false);
        Visible(run).Should().HaveCount(1);
        Visible(run)[0].Gid.Should().Be(1484);
    }

    [Fact]
    public void Cbdt_ExtractsPngForFamilyGlyph()
    {
        TrueTypeFontFace face = ProviderFace(new NotoColorEmojiFontFallbackProvider());
        var images = CbdtColorGlyphs.Extract(face, [2120]);
        images.Should().ContainKey(2120);
        images[2120].PngBytes[0].Should().Be(0x89); // PNG magic
        images[2120].WidthPx.Should().BeGreaterThan(0);
    }

    // ── Hangul jamo composition ─────────────────────────────────────────────

    [Fact]
    public void Hangul_JamoComposeAtSameOrigin()
    {
        TrueTypeFontFace face = ProviderFace(new NotoSansKrFontFallbackProvider());
        ShapedRun run = ComplexTextShaper.Shape(face, "각", baseRtl: false);
        run.TotalAdvanceFUnits.Should().Be(920); // one syllable advance
    }

    // ── Font packages ───────────────────────────────────────────────────────

    [Fact]
    public void JpProvider_LoadsFacesAndClaimsKanaOnly()
    {
        var provider = new NotoSansJpFontFallbackProvider();
        IReadOnlyList<FontFallbackFace> faces = provider.GetFallbackFaces();
        faces.Should().HaveCount(2);
        faces[0].Bytes.Length.Should().Be(5_703_608);
        faces[1].Bytes.Length.Should().Be(5_698_616);
        NotoSansJpFontFallbackProvider.UnicodeRanges.Any(r => r.Contains(0x3042))
            .Should().BeTrue();
        NotoSansJpFontFallbackProvider.UnicodeRanges.Any(r => r.Contains(0x30A2))
            .Should().BeTrue();
        NotoSansJpFontFallbackProvider.UnicodeRanges.Any(r => r.Contains(0x4E2D))
            .Should().BeFalse(); // kanji not claimed
    }

    [Fact]
    public void KrProvider_LoadsFacesAndClaimsHangul()
    {
        var provider = new NotoSansKrFontFallbackProvider();
        IReadOnlyList<FontFallbackFace> faces = provider.GetFallbackFaces();
        faces.Should().HaveCount(2);
        faces[0].Bytes.Length.Should().Be(6_170_740);
        faces[1].Bytes.Length.Should().Be(6_168_800);
        NotoSansKrFontFallbackProvider.UnicodeRanges.Any(r => r.Contains(0xD55C))
            .Should().BeTrue();
        NotoSansKrFontFallbackProvider.UnicodeRanges.Any(r => r.Contains(0x1100))
            .Should().BeTrue();
    }

    [Fact]
    public void ColorEmojiProvider_SingleCbdtFace()
    {
        var provider = new NotoColorEmojiFontFallbackProvider();
        IReadOnlyList<FontFallbackFace> faces = provider.GetFallbackFaces();
        faces.Should().HaveCount(1);
        faces[0].Bytes.Length.Should().Be(11_260_748);
        faces[0].Weight.Should().Be(FontWeight.Normal);
    }

    // ── End-to-end renders ──────────────────────────────────────────────────

    [Fact]
    public async Task Render_MultilingualSheet_LogicalExtractionNoMissingGlyphs()
    {
        (_, PdfRenderResult result, string text) = await Render(
            "<p dir=\"rtl\">مرحبا بالعالم</p>" +
            "<p>क्षत्रिय किंचित् कर्म दिल्ली</p>" +
            "<p>ก๋วยเตี๋ยว น้ำ สวัสดี</p>" +
            "<p>こんにちは カタカナ</p>" +
            "<p>한국어 안녕하세요</p>" +
            "<p>👨‍👩‍👧‍👦 👩‍💻 🇻🇳 1️⃣ 👍🏽 ❤️</p>",
            new NotoArabicFontFallbackProvider(),
            new NotoColorEmojiFontFallbackProvider(),
            new NotoSansJpFontFallbackProvider(),
            new NotoSansKrFontFallbackProvider(),
            DevanagariThaiProvider());

        result.Diagnostics.Should().BeEmpty();
        text.Should().Contain("مرحبا بالعالم");
        text.Should().Contain("क्षत्रिय किंचित् कर्म दिल्ली");
        text.Should().Contain("ก๋วยเตี๋ยว น้ำ สวัสดี");
        text.Should().Contain("こんにちは カタカナ");
        text.Should().Contain("한국어 안녕하세요");
        text.Should().Contain("👨‍👩‍👧‍👦 👩‍💻 🇻🇳 1️⃣ 👍🏽 ❤️");
    }

    [Fact]
    public async Task Render_ColorEmoji_EmbedsImageXObjectWithActualText()
    {
        (byte[] pdf, PdfRenderResult result, string text) = await Render(
            "<p>family 👨‍👩‍👧‍👦 done</p>",
            new NotoColorEmojiFontFallbackProvider());

        result.Diagnostics.Should().BeEmpty();
        string inflated = InflateStreams(pdf);
        inflated.Should().Contain("/Subtype /Image");
        inflated.Should().Contain("/ActualText");
        text.Should().Contain("👨‍👩‍👧‍👦");
    }

    [Fact]
    public async Task Render_MonochromeEmojiFallback_ZwjSequenceExtracts()
    {
        (_, PdfRenderResult result, string text) = await Render(
            "<p>👨‍👩‍👧‍👦 👩‍💻</p>",
            new NotoEmojiFontFallbackProvider());

        result.Diagnostics.Should().BeEmpty();
        text.Should().Contain("👨‍👩‍👧‍👦");
        text.Should().Contain("👩‍💻");
    }

    [Fact]
    public async Task Render_MixedLine_ReadingOrderPreserved()
    {
        (_, PdfRenderResult result, string text) = await Render(
            "<p>Hello مرحبا क्षत्रिय น้ำ こんにちは 한국어</p>",
            new NotoArabicFontFallbackProvider(),
            new NotoSansJpFontFallbackProvider(),
            new NotoSansKrFontFallbackProvider(),
            DevanagariThaiProvider());

        result.Diagnostics.Should().BeEmpty();
        text.Should().Contain("Hello مرحبا क्षत्रिय น้ำ こんにちは 한국어");
    }
}
