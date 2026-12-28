namespace Muonroi.Pdf.Tests.Font;

using Muonroi.Pdf.Fonts.NotoArabic;
using Muonroi.Pdf.Fonts.NotoEmoji;
using FontStyle = Muonroi.Pdf.Abstractions.FontStyle;

/// <summary>
/// Optional font packages <c>Muonroi.Pdf.Fonts.NotoArabic</c> and
/// <c>Muonroi.Pdf.Fonts.NotoEmoji</c>: embedded-resource loading, DI registration, and an
/// end-to-end repro render mixing Arabic, emoji, Vietnamese, and (uncovered) CJK.
/// </summary>
[Collection(PdfRenderCollection.Name)]
public sealed class NotoFontPackagesTests
{
    // ── Package resource loading ─────────────────────────────────────────────

    [Fact]
    public void ArabicProvider_LoadsEmbeddedRegularAndBoldFaces()
    {
        var provider = new NotoArabicFontFallbackProvider();

        IReadOnlyList<FontFallbackFace> faces = provider.GetFallbackFaces();

        faces.Should().HaveCount(2);
        faces.Select(f => f.Family).Should().AllBe(NotoArabicFontFallbackProvider.FamilyName);
        faces.Select(f => f.Weight).Should().Equal(FontWeight.Normal, FontWeight.Bold);
        faces.Should().OnlyContain(f => f.Style == FontStyle.Normal);
        // Exact vendored sizes (see package README provenance + SHA-256).
        faces[0].Bytes.Length.Should().Be(291_980);
        faces[1].Bytes.Length.Should().Be(325_232);
        foreach (FontFallbackFace face in faces)
        {
            // TrueType sfnt magic 0x00010000 (glyf outlines, not CFF/OTTO, not a TTC).
            face.Bytes.Span[..4].ToArray().Should().Equal(0x00, 0x01, 0x00, 0x00);
            face.Ranges.Should().NotBeNull();
            face.Ranges!.Any(r => r.Contains(0x0645)).Should().BeTrue("Arabic meem is claimed");
            face.Ranges!.Any(r => r.Contains(0xFE8D)).Should().BeTrue("presentation forms are claimed");
            face.Ranges!.Any(r => r.Contains(0x4E2D)).Should().BeFalse("CJK is not claimed");
            face.Ranges!.Any(r => r.Contains(0x1F600)).Should().BeFalse("emoji is not claimed");
        }
        // Cached: repeated calls return the same face list / byte arrays.
        provider.GetFallbackFaces().Should().BeSameAs(faces);
    }

    [Fact]
    public void EmojiProvider_LoadsEmbeddedRegularAndBoldFaces()
    {
        var provider = new NotoEmojiFontFallbackProvider();

        IReadOnlyList<FontFallbackFace> faces = provider.GetFallbackFaces();

        faces.Should().HaveCount(2);
        faces.Select(f => f.Family).Should().AllBe(NotoEmojiFontFallbackProvider.FamilyName);
        faces.Select(f => f.Weight).Should().Equal(FontWeight.Normal, FontWeight.Bold);
        faces.Should().OnlyContain(f => f.Style == FontStyle.Normal);
        // Exact vendored sizes (see package README provenance + SHA-256).
        faces[0].Bytes.Length.Should().Be(885_544);
        faces[1].Bytes.Length.Should().Be(884_120);
        foreach (FontFallbackFace face in faces)
        {
            face.Bytes.Span[..4].ToArray().Should().Equal(0x00, 0x01, 0x00, 0x00);
            face.Ranges.Should().NotBeNull();
            face.Ranges!.Any(r => r.Contains(0x1F600)).Should().BeTrue("astral emoticons are claimed");
            face.Ranges!.Any(r => r.Contains(0x2764)).Should().BeTrue("heavy black heart is claimed");
            face.Ranges!.Any(r => r.Contains(0x2B50)).Should().BeTrue("star is claimed");
            face.Ranges!.Any(r => r.Contains(0x0030)).Should().BeFalse("keycap digit bases stay in the document font");
            face.Ranges!.Any(r => r.Contains(0x0645)).Should().BeFalse("Arabic is not claimed");
            face.Ranges!.Any(r => r.Contains(0x4E2D)).Should().BeFalse("CJK is not claimed");
        }
        provider.GetFallbackFaces().Should().BeSameAs(faces);
    }

    // ── End-to-end repro ─────────────────────────────────────────────────────

    [Fact]
    public async Task Render_ArabicEmojiVietnameseWithBothPackages_OnlyCjkWarns()
    {
        var services = new ServiceCollection();
        services.AddTestDoubles(PdfServiceTestHarness.ValidConfig());
        services.AddNotoArabicFonts();
        services.AddNotoEmojiFonts();
        services.AddPdf(PdfServiceTestHarness.ValidConfig());
        using var provider = services.BuildServiceProvider();

        // Both packages register as fallback providers; neither replaces the other
        // (nor the IFontResolver, which AddPdf/AddTestDoubles still supply).
        provider.GetServices<IFontFallbackProvider>()
            .Select(p => p.GetType())
            .Should().Equal(
                typeof(NotoArabicFontFallbackProvider),
                typeof(NotoEmojiFontFallbackProvider));

        var svc = provider.GetRequiredService<IMPdfService>();
        string html = "<html><body style=\"font-family:'Liberation Sans',sans-serif\">" +
            "<p>Phiếu đăng ký — Tiếng Việt có dấu, đồng</p>" +
            "<p>Hello مرحبا سلام 😀 ❤️ ⭐</p>" +
            "<p><b>Bold مرحبا 😀</b></p>" +
            "<p>中文</p>" +
            "</body></html>";

        (byte[] pdf, PdfRenderResult result) = await svc.RenderToBytesAsync(
            html, new PdfRenderOptions());

        // No missing-glyph diagnostics for Arabic, emoji, or Vietnamese; CJK has no
        // installed package yet, so exactly its two codepoints warn.
        result.Diagnostics.Should().HaveCount(2);
        result.Diagnostics.Should().OnlyContain(d => d.RuleId == "font.missing-glyph");
        result.Diagnostics.Select(d => d.Message).Should().Contain(m => m.Contains("U+4E2D"));
        result.Diagnostics.Select(d => d.Message).Should().Contain(m => m.Contains("U+6587"));

        string pdfText = Encoding.Latin1.GetString(pdf);
        pdfText.Should().Contain("Naskh", because: "the used Arabic fallback face is embedded");
        pdfText.Should().Contain("Emoji", because: "the used emoji fallback face is embedded");
        // Shaped Arabic extracts as logical codepoints via ToUnicode.
        pdfText.Should().MatchRegex(@"(?m)^<[0-9A-F]{4}> <0627>\r?$",
            because: "shaped alef extracts as logical U+0627");
        pdfText.Should().MatchRegex(@"(?m)^<[0-9A-F]{4}> <0645>\r?$",
            because: "shaped meem extracts as logical U+0645");
        // Astral emoji extracts as its UTF-16 surrogate pair via ToUnicode.
        pdfText.Should().MatchRegex(@"(?m)^<[0-9A-F]{4}> <D83DDE00>\r?$",
            because: "U+1F600 extracts as surrogate pair D83D DE00");
    }

    [Fact]
    public async Task Render_PerCallProviders_ComposeViaOptionsAndDi()
    {
        // Per-call provider (Arabic) merges ahead of DI providers (emoji).
        var services = new ServiceCollection();
        services.AddTestDoubles(PdfServiceTestHarness.ValidConfig());
        services.AddNotoEmojiFonts();
        services.AddPdf(PdfServiceTestHarness.ValidConfig());
        using var provider = services.BuildServiceProvider();
        var svc = provider.GetRequiredService<IMPdfService>();

        (_, PdfRenderResult result) = await svc.RenderToBytesAsync(
            "<html><body><p style=\"font-family:'Liberation Sans'\">مرحبا 😀</p></body></html>",
            new PdfRenderOptions { FontFallbackProvider = new NotoArabicFontFallbackProvider() });

        result.Diagnostics.Should().BeEmpty();
    }
}
