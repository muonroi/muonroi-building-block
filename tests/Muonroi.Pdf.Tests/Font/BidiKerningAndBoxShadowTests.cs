namespace Muonroi.Pdf.Tests.Font;

public sealed class BidiKerningAndBoxShadowTests
{
    // ── BidiReorderer ─────────────────────────────────────────────────────────

    [Fact]
    public void BidiReorderer_AsciiFastPath_ReturnsSameReference()
    {
        string input = "Invoice #2026-04: $1,234.56 (Net 30)";

        BidiReorderer.ContainsRtl(input.AsSpan()).Should().BeFalse();
        string output = BidiReorderer.ReorderForVisualDisplay(input);

        ReferenceEquals(input, output).Should().BeTrue(
            "pure LTR text with baseRtl=false must take the zero-allocation fast path");
    }

    [Theory]
    [InlineData("Hello World", false)]
    [InlineData("Tiếng Việt có dấu 123", false)]
    [InlineData("שלום", true)]          // Hebrew
    [InlineData("مرحبا", true)]         // Arabic
    [InlineData("\u0710", true)]        // Syriac Alaph
    [InlineData("\u0780", true)]        // Thaana Haa
    [InlineData("\uFE8E", true)]        // Arabic Presentation Form-B
    [InlineData("abc\u200Fdef", true)]  // RLM
    public void BidiReorderer_ContainsRtl_DetectsExpectedScripts(string text, bool expected)
    {
        BidiReorderer.ContainsRtl(text.AsSpan()).Should().Be(expected);
    }

    [Fact]
    public void BidiReorderer_HebrewWords_ReversedVisually()
    {
        BidiReorderer.ReorderForVisualDisplay("שלום").Should().Be("םולש");
        BidiReorderer.ReorderForVisualDisplay("שלום עולם").Should().Be("םלוע םולש");
    }

    [Fact]
    public void BidiReorderer_EmbeddedNumbersInRtl_StayLeftToRight()
    {
        BidiReorderer.ReorderForVisualDisplay("שלום 123 עולם").Should().Be("םלוע 123 םולש");
        BidiReorderer.ReorderForVisualDisplay("שלום 123.45", baseRtl: true).Should().Be("123.45 םולש");
    }

    [Fact]
    public void BidiReorderer_EmbeddedLtrWordInRtl_StaysLeftToRight()
    {
        BidiReorderer.ReorderForVisualDisplay("שלום Hello עולם", baseRtl: true)
            .Should().Be("םלוע Hello םולש");
    }

    [Fact]
    public void BidiReorderer_MirroredBracketsInRtl_FaceCorrectDirection()
    {
        BidiReorderer.ReorderForVisualDisplay("שלום (עולם)").Should().Be("(םלוע) םולש");
        BidiReorderer.ReorderForVisualDisplay("[שלום]", baseRtl: true).Should().Be("[םולש]");
        BidiReorderer.ReorderForVisualDisplay("שלום (123)", baseRtl: true).Should().Be("(123) םולש");
    }

    [Fact]
    public void BidiReorderer_ArabicContextualJoining_ShapesAndReorders()
    {
        // "مرحبا" (Meem-Reh-Hah-Beh-Alef):
        // Logical shaped: Initial Meem (\uFEE3), Final Reh (\uFEAE), Initial Hah (\uFEA3),
        //                 Medial Beh (\uFE92), Final Alef (\uFE8E).
        // Visually reversed: \uFE8E\uFE92\uFEA3\uFEAE\uFEE3
        string visual = BidiReorderer.ReorderForVisualDisplay("مرحبا");

        visual.Should().Be("\uFE8E\uFE92\uFEA3\uFEAE\uFEE3");
        visual.All(c => c is >= '\uFE70' and <= '\uFEFC').Should().BeTrue();
    }

    [Fact]
    public void BidiReorderer_ArabicLamAlefLigatureAndNumbers_WorkTogether()
    {
        // "سلام" -> Initial Seen (\uFEB3), Final Lam-Alef ligature (\uFEFC), Isolated Meem (\uFEE1)
        BidiReorderer.ReorderForVisualDisplay("سلام").Should().Be("\uFEE1\uFEFC\uFEB3");

        // Embedded European numbers stay LTR alongside shaped Arabic.
        BidiReorderer.ReorderForVisualDisplay("مرحبا 2026")
            .Should().Be("2026 \uFE8E\uFE92\uFEA3\uFEAE\uFEE3");
    }

    // ── TrueTypeKerningTable + TrueTypeFontFace.GetKerningPt ──────────────────

    [Fact]
    public void TrueTypeKerningTable_MicrosoftFormat0_ParsesAndLooksUpPairs()
    {
        byte[] kern = BuildMicrosoftFormat0Kern(
            (36, 57, -80),  // e.g. 'A' + 'V'
            (55, 79, -45),  // e.g. 'T' + 'o'
            (58, 68, 12));  // positive adjustment

        TrueTypeKerningTable? table = TrueTypeKerningTable.TryParse(kern, 0, kern.Length);

        table.Should().NotBeNull();
        table!.PairCount.Should().Be(3);
        table.GetAdjustmentFUnits(36, 57).Should().Be(-80);
        table.GetAdjustmentFUnits(55, 79).Should().Be(-45);
        table.GetAdjustmentFUnits(58, 68).Should().Be(12);
        table.GetAdjustmentFUnits(1, 2).Should().Be(0);
    }

    [Fact]
    public void TrueTypeKerningTable_AppleVersion1Format0_ParsesPairs()
    {
        byte[] kern = BuildAppleFormat0Kern((10, 20, -64), (30, 40, -16));

        TrueTypeKerningTable? table = TrueTypeKerningTable.TryParse(kern, 0, kern.Length);

        table.Should().NotBeNull();
        table!.PairCount.Should().Be(2);
        table.GetAdjustmentFUnits(10, 20).Should().Be(-64);
        table.GetAdjustmentFUnits(30, 40).Should().Be(-16);
    }

    [Fact]
    public void TrueTypeKerningTable_InvalidOrTruncatedData_ReturnsNull()
    {
        TrueTypeKerningTable.TryParse(Array.Empty<byte>(), 0, 0).Should().BeNull();
        TrueTypeKerningTable.TryParse(new byte[3], 0, 3).Should().BeNull();
        TrueTypeKerningTable.TryParse(new byte[] { 0xFF, 0xFF, 0x00, 0x01 }, 0, 4).Should().BeNull();
    }

    [Fact]
    public void TrueTypeFontFace_ParsesKernTable_AndComputesKerningPt()
    {
        byte[] kern = BuildMicrosoftFormat0Kern((36, 57, -100));
        byte[] sfntWithKern = BuildMinimalSfnt(unitsPerEm: 1000, kernTable: kern);

        TrueTypeFontFace? face = TrueTypeFontFace.TryParse(sfntWithKern);

        face.Should().NotBeNull();
        face!.Kerning.Should().NotBeNull();
        face.GetKerningPt(36, 57, fontSizePt: 20f).Should().BeApproximately(-2.0f, 0.0001f);
        face.GetKerningPt(36, 99, fontSizePt: 20f).Should().Be(0f);

        // Font without kern table must parse cleanly with null Kerning and 0 kerning adjustment.
        byte[] sfntWithoutKern = BuildMinimalSfnt(unitsPerEm: 1000, kernTable: null);
        TrueTypeFontFace? noKernFace = TrueTypeFontFace.TryParse(sfntWithoutKern);

        noKernFace.Should().NotBeNull();
        noKernFace!.Kerning.Should().BeNull();
        noKernFace.GetKerningPt(36, 57, fontSizePt: 20f).Should().Be(0f);
    }

    // ── BoxShadowParser ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("none")]
    [InlineData("  NONE  ")]
    public void BoxShadowParser_NoneOrEmpty_ReturnsEmpty(string? css)
    {
        BoxShadowParser.Parse(css).Should().BeEmpty();
    }

    [Fact]
    public void BoxShadowParser_SingleShadow_ConvertsPxAndUsesDefaultColor()
    {
        IReadOnlyList<BoxShadowLayer> layers = BoxShadowParser.Parse("4px 8px");

        layers.Should().HaveCount(1);
        BoxShadowLayer layer = layers[0];
        layer.OffsetXPt.Should().BeApproximately(3f, 0.001f);
        layer.OffsetYPt.Should().BeApproximately(6f, 0.001f);
        layer.BlurRadiusPt.Should().Be(0f);
        layer.SpreadRadiusPt.Should().Be(0f);
        layer.Color.Should().Be("rgba(0,0,0,0.25)");
        layer.Inset.Should().BeFalse();
    }

    [Fact]
    public void BoxShadowParser_MultiShadowWithRgbaAndInset_ParsesAllLayers()
    {
        string css = "inset 2pt 4pt 6pt 1pt rgba(10, 20, 30, 0.5), 0 4px 12px -2px #112233";

        IReadOnlyList<BoxShadowLayer> layers = BoxShadowParser.Parse(css);

        layers.Should().HaveCount(2);

        BoxShadowLayer first = layers[0];
        first.Inset.Should().BeTrue();
        first.OffsetXPt.Should().BeApproximately(2f, 0.001f);
        first.OffsetYPt.Should().BeApproximately(4f, 0.001f);
        first.BlurRadiusPt.Should().BeApproximately(6f, 0.001f);
        first.SpreadRadiusPt.Should().BeApproximately(1f, 0.001f);
        first.Color.Should().Be("rgba(10, 20, 30, 0.5)");

        BoxShadowLayer second = layers[1];
        second.Inset.Should().BeFalse();
        second.OffsetXPt.Should().Be(0f);
        second.OffsetYPt.Should().BeApproximately(3f, 0.001f);
        second.BlurRadiusPt.Should().BeApproximately(9f, 0.001f);
        second.SpreadRadiusPt.Should().BeApproximately(-1.5f, 0.001f);
        second.Color.Should().Be("#112233");
    }

    [Fact]
    public void BoxShadowParser_ColorFirstAndPhysicalUnits_ParsedAccurately()
    {
        IReadOnlyList<BoxShadowLayer> layers = BoxShadowParser.Parse("rgba(255, 0, 0, 0.4) 1in 10mm 1cm inset");

        layers.Should().HaveCount(1);
        BoxShadowLayer layer = layers[0];
        layer.Inset.Should().BeTrue();
        layer.Color.Should().Be("rgba(255, 0, 0, 0.4)");
        layer.OffsetXPt.Should().BeApproximately(72f, 0.01f);
        layer.OffsetYPt.Should().BeApproximately(28.34646f, 0.01f);
        layer.BlurRadiusPt.Should().BeApproximately(28.34646f, 0.01f);
        layer.SpreadRadiusPt.Should().Be(0f);
    }

    [Fact]
    public void BoxShadowParser_NegativeBlurRadius_IsRejected()
    {
        BoxShadowParser.Parse("2px 2px -4px #000").Should().BeEmpty();
    }

    // ── Synthetic TrueType builders ───────────────────────────────────────────

    private static byte[] BuildMicrosoftFormat0Kern(params (ushort Left, ushort Right, short Value)[] pairs)
    {
        int subLength = 6 + 8 + pairs.Length * 6;
        byte[] buf = new byte[4 + subLength];

        // Header: version=0, nTables=1
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(0, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), 1);

        // Subtable header: version=0, length=subLength, coverage=0x0001 (format 0, horizontal)
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), 0);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(6, 2), (ushort)subLength);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8, 2), 0x0001);

        // Format 0 body
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), (ushort)pairs.Length);
        for (int i = 0; i < pairs.Length; i++)
        {
            int off = 18 + i * 6;
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(off, 2), pairs[i].Left);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(off + 2, 2), pairs[i].Right);
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(off + 4, 2), pairs[i].Value);
        }

        return buf;
    }

    private static byte[] BuildAppleFormat0Kern(params (ushort Left, ushort Right, short Value)[] pairs)
    {
        int subLength = 8 + 8 + pairs.Length * 6;
        byte[] buf = new byte[8 + subLength];

        // Apple v1.0 header: uint32 version=0x00010000, uint32 nTables=1
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), 1u);

        // Apple subtable header: uint32 length, uint16 coverage=0x0000 (format 0, horizontal), uint16 tupleIndex=0
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), (uint)subLength);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(12, 2), 0x0000);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(14, 2), 0);

        // Format 0 body
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(16, 2), (ushort)pairs.Length);
        for (int i = 0; i < pairs.Length; i++)
        {
            int off = 24 + i * 6;
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(off, 2), pairs[i].Left);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(off + 2, 2), pairs[i].Right);
            BinaryPrimitives.WriteInt16BigEndian(buf.AsSpan(off + 4, 2), pairs[i].Value);
        }

        return buf;
    }

    private static byte[] BuildMinimalSfnt(ushort unitsPerEm, byte[]? kernTable)
    {
        byte[] head = new byte[54];
        BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(18, 2), unitsPerEm);

        byte[] hhea = new byte[36];
        BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(4, 2), 800);
        BinaryPrimitives.WriteInt16BigEndian(hhea.AsSpan(6, 2), -200);
        BinaryPrimitives.WriteUInt16BigEndian(hhea.AsSpan(34, 2), 1); // numberOfHMetrics

        byte[] hmtx = new byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(hmtx.AsSpan(0, 2), 500);

        var tables = new List<(string Tag, byte[] Data)>
        {
            ("head", head),
            ("hhea", hhea),
            ("hmtx", hmtx)
        };
        if (kernTable is not null)
            tables.Add(("kern", kernTable));

        int headerSize = 12 + tables.Count * 16;
        int totalSize = headerSize + tables.Sum(t => t.Data.Length);
        byte[] sfnt = new byte[totalSize];

        BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(0, 4), 0x00010000u);
        BinaryPrimitives.WriteUInt16BigEndian(sfnt.AsSpan(4, 2), (ushort)tables.Count);

        int dataPos = headerSize;
        for (int i = 0; i < tables.Count; i++)
        {
            var (tag, data) = tables[i];
            int rec = 12 + i * 16;
            Encoding.ASCII.GetBytes(tag, sfnt.AsSpan(rec, 4));
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(rec + 8, 4), (uint)dataPos);
            BinaryPrimitives.WriteUInt32BigEndian(sfnt.AsSpan(rec + 12, 4), (uint)data.Length);
            data.CopyTo(sfnt.AsSpan(dataPos));
            dataPos += data.Length;
        }

        return sfnt;
    }
}
