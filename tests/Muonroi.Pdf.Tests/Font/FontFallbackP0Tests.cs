namespace Muonroi.Pdf.Tests.Font;

/// <summary>
/// P0 font correctness: shaped (Arabic presentation-form) glyph collection, Rune/astral
/// codepoints end to end, cmap format 12 subsetting, and authoritative always-on
/// <c>font.missing-glyph</c> diagnostics with opt-in <see cref="PdfRenderOptions.ThrowOnMissingGlyphs"/>.
/// </summary>
[Collection(PdfRenderCollection.Name)]
public sealed class FontFallbackP0Tests
{
    // ── Shaped collection ────────────────────────────────────────────────────

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<int, int>> Collect(
        params (string Text, string? RenderedText)[] elements)
    {
        var page = new PositionedPage();
        foreach ((string text, string? rendered) in elements)
        {
            page.Elements.Add(new PositionedElement
            {
                Source = new InlineBox { Text = text, FontFamily = "serif", FontSize = 12f },
                RenderedText = rendered,
                Position = new Rect(0, 0, 100, 20),
                PageIndex = 0
            });
        }
        var pageList = new PositionedPageList();
        pageList.Pages.Add(page);
        return new GlyphCollector().CollectWithCounts(pageList);
    }

    [Fact]
    public void Collector_Arabic_CollectsShapedPresentationFormsNotLogicalCodepoints()
    {
        // Writer shapes per word: مرحبا -> FE8E FE92 FEA3 FEAE FEE3 (visual order),
        // سلام -> FEE1 FEFC(lam-alef) FEB3. The subset must contain those forms.
        var counts = Collect(("مرحبا سلام", "مرحبا"), ("مرحبا سلام", "سلام"))["serif"];

        foreach (int form in new[] { 0xFE8E, 0xFE92, 0xFEA3, 0xFEAE, 0xFEE3, 0xFEE1, 0xFEFC, 0xFEB3 })
            counts.Should().ContainKey(form, because: $"U+{form:X4} is what the writer emits");
        foreach (int logical in new[] { 0x0645, 0x0631, 0x062D, 0x0628, 0x0627, 0x0633, 0x0644 })
            counts.Should().NotContainKey(logical, because: $"logical U+{logical:X4} is never emitted shaped");
    }

    [Fact]
    public void Collector_AstralCharacter_IsOneCodepointWithOccurrenceCount()
    {
        var counts = Collect(("a\U0001F680\U0001F680b", "a\U0001F680\U0001F680b"))["serif"];

        counts.Should().Contain(0x1F680, 2);
        counts.Keys.Should().NotContain(cp => cp >= 0xD800 && cp <= 0xDFFF,
            because: "surrogate halves are not codepoints");
    }

    [Fact]
    public void BidiReverseMap_PresentationFormsAndLamAlef_ReturnLogicalCodepoints()
    {
        BidiReorderer.TryGetLogicalCodepoints(0xFE8E, out var alef).Should().BeTrue();
        alef.Should().Equal(0x0627);
        BidiReorderer.TryGetLogicalCodepoints(0xFEFC, out var lamAlef).Should().BeTrue();
        lamAlef.Should().Equal(0x0644, 0x0627);
        BidiReorderer.TryGetLogicalCodepoints('A', out _).Should().BeFalse();
    }

    // ── cmap format 12 (synthetic font: no repo font carries fmt12 yet) ─────

    [Fact]
    public void TrueTypeFontFace_Fmt4Miss_FallsThroughToFmt12_AndMapsAstral()
    {
        TrueTypeFontFace face = TrueTypeFontFace.TryParse(BuildSyntheticFont())!;

        face.HasGlyph('A').Should().BeTrue(because: "mapped in both subtables");
        face.HasGlyph(0x4E2D).Should().BeTrue(because: "BMP codepoint mapped only in format 12");
        face.TryMapCodepointToGid(0x1F680, out ushort gid).Should().BeTrue();
        gid.Should().Be(2);
        face.HasGlyph('B').Should().BeFalse();
        face.HasGlyph(0x10FFFF).Should().BeFalse();
    }

    [Fact]
    public void Subsetter_AstralCodepoint_EmitsFmt12CmapAndCpToNewGid()
    {
        FontSubsetResult result = new TrueTypeFontSubsetter().Subset(
            BuildSyntheticFont(), new HashSet<int> { 'A', 0x4E2D, 0x1F680, 'B' });

        result.CpToNewGid.Keys.Should().BeEquivalentTo(new[] { (int)'A', 0x4E2D, 0x1F680 },
            because: "unmapped 'B' gets no entry (it is the missing-glyph diagnostic's job)");

        // The subset's own cmap must round-trip through the face parser (fmt4 + fmt12).
        TrueTypeFontFace subsetFace = TrueTypeFontFace.TryParse(result.SubsetBytes)!;
        subsetFace.HasGlyph('A').Should().BeTrue();
        subsetFace.HasGlyph(0x4E2D).Should().BeTrue();
        subsetFace.HasGlyph(0x1F680).Should().BeTrue(because: "astral survives subsetting via format 12");
        subsetFace.HasGlyph('B').Should().BeFalse();
    }

    [Fact]
    public async Task Render_AstralAndArabic_ToUnicodeMapsSurrogatePairAndLogicalCodepoints()
    {
        string html = "<html><head><style>" +
            "@font-face{font-family:'Synthetic';src:url('synthetic.ttf')}" +
            "p{font-family:'Synthetic'}</style></head>" +
            "<body><p>A\U0001F680</p><p>مرحبا سلام</p></body></html>";
        var options = new PdfRenderOptions { FontResolver = new SyntheticFontResolver() };

        (byte[] pdf, _) = await RenderAsync(html, options);
        string pdfText = Encoding.Latin1.GetString(pdf);

        pdfText.Should().MatchRegex(@"(?m)^<[0-9A-F]{4}> <D83DDE80>\r?$",
            because: "U+1F680 ToUnicode value is its UTF-16BE surrogate pair");
        pdfText.Should().MatchRegex(@"(?m)^<[0-9A-F]{4}> <0627>\r?$",
            because: "shaped U+FE8E extracts as logical U+0627");
        pdfText.Should().MatchRegex(@"(?m)^<[0-9A-F]{4}> <06440627>\r?$",
            because: "lam-alef ligature U+FEFC extracts as U+0644 U+0627");
    }

    // ── Missing-glyph diagnostics ────────────────────────────────────────────

    [Fact]
    public async Task Render_CjkAndEmojiWithLiberation_WarnsDedupedWithCounts_AlwaysOn()
    {
        const string html = "<html><body><p>中文中文 \U0001F680\U0001F680</p></body></html>";

        // No EnablePrintDiagnostics: font.missing-glyph is always-on.
        (_, PdfRenderResult result) = await RenderAsync(html, new PdfRenderOptions());

        var misses = result.Diagnostics.Where(d => d.RuleId == "font.missing-glyph").ToArray();
        misses.Should().HaveCount(3, because: "deduped by (family, codepoint): 中, 文, 🚀");
        misses.Should().OnlyContain(d => d.Severity == PolicySeverity.Warning);
        misses.Should().ContainSingle(d => d.Message.Contains("U+4E2D") && d.Message.Contains("2 occurrences"));
        misses.Should().ContainSingle(d => d.Message.Contains("U+6587") && d.Message.Contains("2 occurrences"));
        misses.Should().ContainSingle(d => d.Message.Contains("U+1F680") && d.Message.Contains("2 occurrences"),
            because: "astral codepoint reported once, never as surrogate halves");
        misses.Should().NotContain(d => d.Message.Contains("U+D83D") || d.Message.Contains("U+DE80"));
        result.Diagnostics.Should().NotContain(d => d.RuleId == "print.missing-glyph");
    }

    [Fact]
    public async Task Render_PrintDiagnosticsEnabled_DoesNotDoubleReportMissingGlyph()
    {
        const string html = "<html><body><p>Absent\u0378</p></body></html>";
        var options = new PdfRenderOptions { EnablePrintDiagnostics = true };

        (_, PdfRenderResult result) = await RenderAsync(html, options);

        result.Diagnostics.Should().ContainSingle(d =>
            d.RuleId == "font.missing-glyph" && d.Message.Contains("U+0378"));
        result.Diagnostics.Should().NotContain(d => d.RuleId == "print.missing-glyph");
    }

    [Fact]
    public async Task Render_Vietnamese_NoMissingGlyphWarnings()
    {
        const string html = "<html><body><p>Phiếu đăng ký — Tiếng Việt có dấu, đồng</p></body></html>";

        (_, PdfRenderResult result) = await RenderAsync(html, new PdfRenderOptions());

        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task Render_ThrowOnMissingGlyphs_ThrowsListingFirstMisses()
    {
        const string html = "<html><body><p>中文</p></body></html>";
        var options = new PdfRenderOptions { ThrowOnMissingGlyphs = true };

        Func<Task> act = () => RenderAsync(html, options);

        PdfFormatException ex = (await act.Should().ThrowAsync<PdfFormatException>()).Which;
        ex.RuleId.Should().Be("FONT-MISSING-GLYPH");
        ex.Message.Should().Contain("U+4E2D").And.Contain("U+6587");

        // Covered text renders normally with the option on.
        (_, PdfRenderResult ok) = await RenderAsync(
            "<html><body><p>Phiếu đăng ký</p></body></html>", options);
        ok.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task RenderMultiPage_MissingGlyphUnion_DedupesAcrossFragmentsSummingCounts()
    {
        using var provider = PdfServiceTestHarness.BuildProvider();
        var svc = provider.GetRequiredService<IMPdfService>();
        using var stream = new MemoryStream();
        const string fragment = "<html><body><p>中</p></body></html>";

        PdfRenderResult result = await svc.RenderMultiPageAsync(
            [fragment, fragment, fragment], stream, new PdfRenderOptions());

        result.Diagnostics.Should().ContainSingle(d =>
            d.RuleId == "font.missing-glyph" &&
            d.Message.Contains("U+4E2D") &&
            d.Message.Contains("3 occurrences"));
    }

    [Fact]
    public void MissingGlyphDiagnostics_CapsListedEntriesWithSummary()
    {
        var misses = Enumerable.Range(0, 60)
            .Select(i => new MissingGlyph("serif", 0x4E00 + i, 1))
            .ToArray();

        IReadOnlyList<PolicyViolation> violations = MissingGlyphDiagnostics.ToViolations(misses);

        violations.Should().HaveCount(MissingGlyphDiagnostics.MaxListed + 1);
        violations[^1].Message.Should().Contain("10 more missing glyphs");
        violations.Should().OnlyContain(d =>
            d.RuleId == "font.missing-glyph" && d.Severity == PolicySeverity.Warning);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static async Task<(byte[] Pdf, PdfRenderResult Result)> RenderAsync(
        string html, PdfRenderOptions options)
    {
        using var provider = PdfServiceTestHarness.BuildProvider();
        var svc = provider.GetRequiredService<IMPdfService>();
        return await svc.RenderToBytesAsync(html, options);
    }

    private sealed class SyntheticFontResolver : IFontResolver
    {
        public ValueTask<ReadOnlyMemory<byte>?> ResolveAsync(
            FontRequest request, CancellationToken cancellationToken = default) =>
            new(BuildSyntheticFont());
    }

    /// <summary>
    /// Minimal TrueType font (empty glyph outlines, real cmap): gid1='A' (fmt4+fmt12),
    /// gid2=U+1F680 (fmt12 only), gid3=U+4E2D (fmt12 only, BMP fall-through case),
    /// gid4=U+FE8E and gid5=U+FEFC Arabic presentation forms (fmt12 only).
    /// </summary>
    private static byte[] BuildSyntheticFont()
    {
        const int glyphCount = 6;

        byte[] head = new byte[54];
        BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(18), 1000); // unitsPerEm
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(50), 1); // indexToLocFormat = long

        byte[] hhea = new byte[36];
        BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(4), 800);
        BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(6), -200);
        BinaryPrimitives.WriteUInt16BigEndian(hhea.AsSpan(34), glyphCount);

        byte[] maxp = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(maxp, 0x00010000u);
        BinaryPrimitives.WriteUInt16BigEndian(maxp.AsSpan(4), glyphCount);

        byte[] hmtx = new byte[glyphCount * 4];
        for (int i = 0; i < glyphCount; i++)
            BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(i * 4), 500);

        byte[] loca = new byte[(glyphCount + 1) * 4]; // all glyphs empty
        byte[] glyf = [];
        byte[] post = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(post, 0x00030000u);

        var tables = new List<(string Tag, byte[] Data)>
        {
            ("cmap", BuildSyntheticCmap()),
            ("glyf", glyf),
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

    private static byte[] BuildSyntheticCmap()
    {
        // Format 4: 'A' -> gid1, terminator. Format 12: full mapping incl. astral.
        var fmt4 = new MemoryStream();
        void W16(MemoryStream ms, ushort v)
        {
            ms.WriteByte((byte)(v >> 8));
            ms.WriteByte((byte)(v & 0xFF));
        }
        void W32(MemoryStream ms, uint v)
        {
            ms.WriteByte((byte)(v >> 24));
            ms.WriteByte((byte)(v >> 16));
            ms.WriteByte((byte)(v >> 8));
            ms.WriteByte((byte)(v & 0xFF));
        }

        const int segCount = 2;
        W16(fmt4, 4);
        W16(fmt4, (ushort)(14 + segCount * 8 + 2));
        W16(fmt4, 0);
        W16(fmt4, segCount * 2);
        W16(fmt4, 4); // searchRange
        W16(fmt4, 1); // entrySelector
        W16(fmt4, 0); // rangeShift
        W16(fmt4, 'A'); W16(fmt4, 0xFFFF); // endCodes
        W16(fmt4, 0); // reservedPad
        W16(fmt4, 'A'); W16(fmt4, 0xFFFF); // startCodes
        W16(fmt4, unchecked((ushort)(short)(1 - 'A'))); W16(fmt4, 1); // idDeltas
        W16(fmt4, 0); W16(fmt4, 0); // idRangeOffsets

        (uint Start, uint End, uint Gid)[] groups =
        [
            ('A', 'A', 1),
            (0x4E2D, 0x4E2D, 3),
            (0xFE8E, 0xFE8E, 4),
            (0xFEFC, 0xFEFC, 5),
            (0x1F680, 0x1F680, 2),
        ];
        var fmt12 = new MemoryStream();
        W16(fmt12, 12);
        W16(fmt12, 0);
        W32(fmt12, (uint)(16 + groups.Length * 12));
        W32(fmt12, 0);
        W32(fmt12, (uint)groups.Length);
        foreach ((uint start, uint end, uint gid) in groups)
        {
            W32(fmt12, start);
            W32(fmt12, end);
            W32(fmt12, gid);
        }

        byte[] fmt4Bytes = fmt4.ToArray();
        var cmap = new MemoryStream();
        W16(cmap, 0);
        W16(cmap, 2);
        int fmt4Offset = 4 + 2 * 8;
        int fmt12Offset = fmt4Offset + ((fmt4Bytes.Length + 3) & ~3);
        W16(cmap, 3); W16(cmap, 1); W32(cmap, (uint)fmt4Offset);
        W16(cmap, 3); W16(cmap, 10); W32(cmap, (uint)fmt12Offset);
        cmap.Write(fmt4Bytes);
        while (cmap.Length < fmt12Offset)
            cmap.WriteByte(0);
        cmap.Write(fmt12.ToArray());
        return cmap.ToArray();
    }
}
