namespace Muonroi.Pdf.Tests.Font;

public sealed class TrueTypeFontSubsetterTests
{
    private static ReadOnlyMemory<byte> GetTestFontBytes()
    {
        using Stream? stream = typeof(TrueTypeFontSubsetterTests).Assembly
            .GetManifestResourceStream("Muonroi.Pdf.Tests.TestResources.TestFont.ttf")
            ?? throw new InvalidOperationException("TestFont.ttf embedded resource not found");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    [Fact]
    public void CffOtf_ThrowsPdfFormatException_FONT_OTF_CFF()
    {
        // CFF-OTF sfntVersion = 0x4F54544F ('OTTO') — must throw, not pass through
        byte[] cffBytes = [0x4F, 0x54, 0x54, 0x4F, 0x00, 0x05, 0x00, 0x20, 0x00, 0x10, 0x00, 0x10];

        var subsetter = new TrueTypeFontSubsetter();
        Action act = () => subsetter.Subset(cffBytes, new HashSet<int> { 65, 66 });

        act.Should().Throw<PdfFormatException>()
            .Which.RuleId.Should().Be("FONT-OTF-CFF");
    }

    [Fact]
    public void UnrecognizedFormat_ThrowsPdfException()
    {
        byte[] unknownBytes = [0x00, 0x02, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];

        var subsetter = new TrueTypeFontSubsetter();
        Action act = () => subsetter.Subset(unknownBytes, new HashSet<int> { 65 });

        act.Should().Throw<PdfFormatException>()
            .Which.RuleId.Should().Be("FONT-FORMAT");
    }

    [Fact]
    public void TtfSubset_SmallerThanOriginal()
    {
        ReadOnlyMemory<byte> original = GetTestFontBytes();
        var asciiCodepoints = Enumerable.Range(65, 26).Concat(Enumerable.Range(97, 26)).ToHashSet();

        var subsetter = new TrueTypeFontSubsetter();
        FontSubsetResult result = subsetter.Subset(original, asciiCodepoints);
        ReadOnlyMemory<byte> subset = result.SubsetBytes;

        subset.Length.Should().BeLessThan(original.Length,
            because: "subsetting to ASCII only should reduce font size significantly");

        // TTF magic: 0x00010000
        subset.Span[0].Should().Be(0x00);
        subset.Span[1].Should().Be(0x01);
        subset.Span[2].Should().Be(0x00);
        subset.Span[3].Should().Be(0x00);
    }

    [Fact]
    public void TtfSubset_ValidTableDirectory()
    {
        ReadOnlyMemory<byte> original = GetTestFontBytes();
        var codepoints = new HashSet<int> { 65, 66, 67, 68, 69 };

        var subsetter = new TrueTypeFontSubsetter();
        FontSubsetResult result = subsetter.Subset(original, codepoints);
        ReadOnlyMemory<byte> subset = result.SubsetBytes;

        uint sfntVersion = BinaryPrimitives.ReadUInt32BigEndian(subset.Span);
        sfntVersion.Should().Be(0x00010000u, because: "output must have TTF sfntVersion");

        ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(subset.Span.Slice(4, 2));
        numTables.Should().BeGreaterThan(0).And.BeLessThanOrEqualTo(50);
    }

    private static Memory<byte> Table(byte[] font, string tag)
    {
        int count = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4));
        for (int i = 0; i < count; i++)
        {
            var record = font.AsSpan(12 + i * 16, 16);
            if (Encoding.ASCII.GetString(record[..4]) == tag)
                return font.AsMemory(BinaryPrimitives.ReadInt32BigEndian(record[8..]),
                    BinaryPrimitives.ReadInt32BigEndian(record[12..]));
        }
        return Memory<byte>.Empty;
    }

    [Fact]
    public void MaxpNumGlyphs_UpdatedInSubset()
    {
        var result = new TrueTypeFontSubsetter().Subset(GetTestFontBytes(), new HashSet<int> { 'A', 'B', 'C' });
        var maxp = Table(result.SubsetBytes.ToArray(), "maxp");
        BinaryPrimitives.ReadUInt16BigEndian(maxp.Span[4..]).Should().Be(4);
    }

    [Fact]
    public void Subset_HorizontalMetricsMatchSubsetGlyphCount()
    {
        var result = new TrueTypeFontSubsetter().Subset(GetTestFontBytes(), new HashSet<int> { 'A', 'B', 0x1EC7 });
        byte[] subset = result.SubsetBytes.ToArray();
        int metrics = BinaryPrimitives.ReadUInt16BigEndian(Table(subset, "hhea").Span[34..]);
        metrics.Should().Be(result.SortedGids.Count);
        Table(subset, "hmtx").Length.Should().Be(metrics * 4);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65535)]
    public void Subset_InvalidMetricCountReportsFontFormat(int count)
    {
        byte[] font = GetTestFontBytes().ToArray();
        BinaryPrimitives.WriteUInt16BigEndian(Table(font, "hhea").Span[34..], (ushort)count);
        Action subset = () => new TrueTypeFontSubsetter().Subset(font, new HashSet<int> { 'A' });
        subset.Should().Throw<PdfFormatException>().Which.RuleId.Should().Be("FONT-FORMAT");
    }

    [Fact]
    public void Subset_SharedAdvanceRetainsEachGlyphBearing()
    {
        byte[] font = GetTestFontBytes().ToArray();
        // One full metric followed by a signed left-side bearing for each remaining glyph.
        BinaryPrimitives.WriteUInt16BigEndian(Table(font, "hhea").Span[34..], 1);
        var metrics = Table(font, "hmtx").Span;
        BinaryPrimitives.WriteUInt16BigEndian(metrics, 650);
        BinaryPrimitives.WriteInt16BigEndian(metrics[2..], 6);
        metrics[4..].Fill(0xff);
        var result = new TrueTypeFontSubsetter().Subset(font, new HashSet<int> { 'A' });
        var subset = Table(result.SubsetBytes.ToArray(), "hmtx").Span;
        BinaryPrimitives.ReadUInt16BigEndian(subset[4..]).Should().Be(650);
        BinaryPrimitives.ReadInt16BigEndian(subset[6..]).Should().Be(-1);
    }

    [Fact]
    public async Task Subset_DropsOriginalGlyphNamesAndKerningPairs()
    {
        var resolver = new Muonroi.Pdf.Fonts.Liberation.LiberationFontResolver();
        var original = await resolver.ResolveAsync(new FontRequest("Arial"));
        byte[] font = original.GetValueOrDefault().ToArray();
        Table(font, "kern").Length.Should().BePositive();
        var result = new TrueTypeFontSubsetter().Subset(font, new HashSet<int> { 'A', 'V' });
        byte[] subset = result.SubsetBytes.ToArray();
        var post = Table(subset, "post");
        post.Length.Should().Be(32);
        BinaryPrimitives.ReadUInt32BigEndian(post.Span).Should().Be(0x00030000u);
        post.Span[4..].SequenceEqual(Table(font, "post").Span[4..32]).Should().BeTrue();
        Table(subset, "kern").IsEmpty.Should().BeTrue();
    }

    [Fact]
    public void BuildSubsetFont_PopulatesOldToNewGid()
    {
        ReadOnlyMemory<byte> original = GetTestFontBytes();
        var codepoints = new HashSet<int> { (int)'A', (int)'B', (int)'C', (int)'a', (int)'b' };

        var subsetter = new TrueTypeFontSubsetter();
        FontSubsetResult result = subsetter.Subset(original, codepoints);

        result.OldToNewGid.Should().NotBeEmpty(because: "known codepoints must map to GIDs");

        // Every new GID value must be in range [0, SortedGids.Count)
        foreach ((ushort oldGid, ushort newGid) in result.OldToNewGid)
        {
            newGid.Should().BeLessThan((ushort)result.SortedGids.Count,
                because: "new GID must be a valid index into the subset glyph table");
        }
    }

    [Fact]
    public void BuildSubsetFont_SortedGidsAreAscending()
    {
        ReadOnlyMemory<byte> original = GetTestFontBytes();
        var codepoints = new HashSet<int> { (int)'H', (int)'e', (int)'l', (int)'o', (int)'!' };

        var subsetter = new TrueTypeFontSubsetter();
        FontSubsetResult result = subsetter.Subset(original, codepoints);

        result.SortedGids.Should().NotBeEmpty(because: "at least .notdef should be in the subset");

        for (int i = 1; i < result.SortedGids.Count; i++)
        {
            result.SortedGids[i].Should().BeGreaterThan(result.SortedGids[i - 1],
                because: $"SortedGids[{i}] ({result.SortedGids[i]}) must be strictly greater than SortedGids[{i - 1}] ({result.SortedGids[i - 1]})");
        }
    }

    [Fact]
    public void BuildSubsetFont_SubsetBytesUnchanged()
    {
        // Confirm the FontSubsetResult refactor did not corrupt SubsetBytes
        ReadOnlyMemory<byte> original = GetTestFontBytes();
        var codepoints = new HashSet<int> { (int)'X', (int)'Y', (int)'Z' };

        var subsetter = new TrueTypeFontSubsetter();
        FontSubsetResult result = subsetter.Subset(original, codepoints);

        // TrueType magic bytes: 0x00 0x01 0x00 0x00
        result.SubsetBytes.Length.Should().BeGreaterThan(0);
        result.SubsetBytes.Span[0].Should().Be(0x00);
        result.SubsetBytes.Span[1].Should().Be(0x01);
        result.SubsetBytes.Span[2].Should().Be(0x00);
        result.SubsetBytes.Span[3].Should().Be(0x00);
    }
}
