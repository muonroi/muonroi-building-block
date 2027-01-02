namespace Muonroi.Pdf.Internal.Font;

/// <summary>
/// Pure-managed TrueType/OpenType font face metrics reader (zero third-party dependencies).
/// Reads <c>head</c>, <c>hhea</c>, <c>hmtx</c>, <c>OS/2</c>, <c>cmap</c>, <c>name</c>, and optional <c>kern</c> tables
/// directly from SFNT font bytes for exact glyph advance width, kerning, and vertical metrics calculation.
/// Thread-safe and immutable after construction.
/// </summary>
internal sealed class TrueTypeFontFace
{
    private readonly ReadOnlyMemory<byte> _fontBytes;
    private readonly ushort[] _advanceWidths;
    private readonly CmapFormat4? _cmap4;
    private readonly CmapFormat12? _cmap12;
    private readonly IReadOnlyDictionary<string, (int Offset, int Length)> _tables;
    private readonly Lazy<OpenTypeShaper> _shaper;

    internal ReadOnlyMemory<byte> Bytes => _fontBytes;
    internal string FamilyName { get; }
    internal bool IsBold { get; }
    internal bool IsItalic { get; }
    internal ushort UnitsPerEm { get; }
    internal short Ascender { get; }
    internal short Descender { get; }
    internal short LineGap { get; }
    internal int LineHeight => Ascender - Descender + LineGap;
    internal TrueTypeKerningTable? Kerning { get; }

    /// <summary>Glyph count from <c>maxp</c> (0 when the table is absent).</summary>
    internal int NumGlyphs { get; }

    /// <summary>True for CBDT/CBLC color-bitmap fonts (Noto Color Emoji): glyphs are
    /// PNG bitmaps, there is no <c>glyf</c> outline table to subset/embed as a font.</summary>
    internal bool IsColorBitmapFont =>
        _tables.ContainsKey("CBDT") && _tables.ContainsKey("CBLC");

    /// <summary>True when the font carries COLR/CPAL color glyph layers. COLR layers
    /// are not rendered as color yet; such fonts fall back to their monochrome
    /// outlines (or to the monochrome emoji package when registered).</summary>
    internal bool HasColrLayers => _tables.ContainsKey("COLR");

    /// <summary>Lazily parsed GSUB/GPOS/GDEF shaping engine for this face.</summary>
    internal OpenTypeShaper Shaper => _shaper.Value;

    internal bool TryGetTable(string tag, out int offset, out int length)
    {
        if (_tables.TryGetValue(tag, out (int Offset, int Length) table))
        {
            offset = table.Offset;
            length = table.Length;
            return true;
        }
        offset = -1;
        length = 0;
        return false;
    }

    /// <summary>Horizontal advance of a glyph id in font units. Glyphs beyond the
    /// <c>hmtx</c> long-metric count share the last advance, per spec.</summary>
    internal int AdvanceFUnits(ushort gid)
    {
        if (_advanceWidths.Length == 0)
            return UnitsPerEm;
        return gid < _advanceWidths.Length ? _advanceWidths[gid] : _advanceWidths[^1];
    }

    private TrueTypeFontFace(
        ReadOnlyMemory<byte> fontBytes,
        string familyName,
        bool isBold,
        bool isItalic,
        ushort unitsPerEm,
        short ascender,
        short descender,
        short lineGap,
        ushort[] advanceWidths,
        CmapFormat4? cmap4,
        CmapFormat12? cmap12,
        TrueTypeKerningTable? kerning,
        IReadOnlyDictionary<string, (int Offset, int Length)> tables,
        int numGlyphs)
    {
        _fontBytes = fontBytes;
        FamilyName = familyName;
        IsBold = isBold;
        IsItalic = isItalic;
        UnitsPerEm = unitsPerEm > 0 ? unitsPerEm : (ushort)1000;
        Ascender = ascender;
        Descender = descender;
        LineGap = lineGap;
        _advanceWidths = advanceWidths;
        _cmap4 = cmap4;
        _cmap12 = cmap12;
        Kerning = kerning;
        _tables = tables;
        NumGlyphs = numGlyphs;
        _shaper = new Lazy<OpenTypeShaper>(() => new OpenTypeShaper(this),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    internal static TrueTypeFontFace? TryParse(ReadOnlyMemory<byte> fontBytes)
    {
        ReadOnlySpan<byte> span = fontBytes.Span;
        if (span.Length < 12)
            return null;

        ushort numTables = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(4, 2));
        if (numTables == 0 || 12 + numTables * 16 > span.Length)
            return null;

        int headOff = -1, headLen = 0;
        int hheaOff = -1, hheaLen = 0;
        int hmtxOff = -1, hmtxLen = 0;
        int os2Off = -1, os2Len = 0;
        int cmapOff = -1, cmapLen = 0;
        int nameOff = -1, nameLen = 0;
        int kernOff = -1, kernLen = 0;
        var tables = new Dictionary<string, (int, int)>(StringComparer.Ordinal);

        for (int i = 0; i < numTables; i++)
        {
            int rec = 12 + i * 16;
            uint offset = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(rec + 8, 4));
            uint length = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(rec + 12, 4));
            if (offset > (uint)span.Length || offset + length > (uint)span.Length)
                continue;

            ReadOnlySpan<byte> tag = span.Slice(rec, 4);
            tables[Encoding.ASCII.GetString(tag)] = ((int)offset, (int)length);
            if (tag.SequenceEqual("head"u8)) { headOff = (int)offset; headLen = (int)length; }
            else if (tag.SequenceEqual("hhea"u8)) { hheaOff = (int)offset; hheaLen = (int)length; }
            else if (tag.SequenceEqual("hmtx"u8)) { hmtxOff = (int)offset; hmtxLen = (int)length; }
            else if (tag.SequenceEqual("OS/2"u8)) { os2Off = (int)offset; os2Len = (int)length; }
            else if (tag.SequenceEqual("cmap"u8)) { cmapOff = (int)offset; cmapLen = (int)length; }
            else if (tag.SequenceEqual("name"u8)) { nameOff = (int)offset; nameLen = (int)length; }
            else if (tag.SequenceEqual("kern"u8)) { kernOff = (int)offset; kernLen = (int)length; }
        }

        if (headOff < 0 || headLen < 46 || hheaOff < 0 || hheaLen < 36)
            return null;

        ushort unitsPerEm = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(headOff + 18, 2));
        if (unitsPerEm == 0) unitsPerEm = 1000;
        ushort macStyle = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(headOff + 44, 2));

        short hheaAscender = BinaryPrimitives.ReadInt16BigEndian(span.Slice(hheaOff + 4, 2));
        short hheaDescender = BinaryPrimitives.ReadInt16BigEndian(span.Slice(hheaOff + 6, 2));
        short hheaLineGap = BinaryPrimitives.ReadInt16BigEndian(span.Slice(hheaOff + 8, 2));
        ushort numberOfHMetrics = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(hheaOff + 34, 2));

        bool isBold = (macStyle & 0x0001) != 0;
        bool isItalic = (macStyle & 0x0002) != 0;

        short ascender = hheaAscender;
        short descender = hheaDescender;
        short lineGap = hheaLineGap;

        if (os2Off >= 0 && os2Len >= 78)
        {
            ushort fsSelection = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(os2Off + 62, 2));
            isBold = (fsSelection & 0x0020) != 0 || isBold;
            isItalic = (fsSelection & 0x0001) != 0 || isItalic;

            bool useTypoMetrics = (fsSelection & 0x0080) != 0;
            short sTypoAscender = BinaryPrimitives.ReadInt16BigEndian(span.Slice(os2Off + 68, 2));
            short sTypoDescender = BinaryPrimitives.ReadInt16BigEndian(span.Slice(os2Off + 70, 2));
            short sTypoLineGap = BinaryPrimitives.ReadInt16BigEndian(span.Slice(os2Off + 72, 2));
            ushort usWinAscent = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(os2Off + 74, 2));
            ushort usWinDescent = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(os2Off + 76, 2));

            if (useTypoMetrics)
            {
                ascender = sTypoAscender;
                descender = sTypoDescender;
                lineGap = sTypoLineGap;
            }
            else if (ascender == 0 && descender == 0)
            {
                ascender = (short)usWinAscent;
                descender = (short)-usWinDescent;
                lineGap = 0;
            }
        }

        ushort[] advanceWidths = ParseHmtx(span, hmtxOff, hmtxLen, numberOfHMetrics, unitsPerEm);
        (CmapFormat4? cmap4, CmapFormat12? cmap12) = ParseCmap(span, cmapOff, cmapLen);
        string familyName = ParseFamilyName(span, nameOff, nameLen);
        TrueTypeKerningTable? kerning = kernOff >= 0
            ? TrueTypeKerningTable.TryParse(span, kernOff, kernLen)
            : null;

        int numGlyphs = tables.TryGetValue("maxp", out (int Offset, int Length) maxp)
            && maxp.Length >= 6
            ? BinaryPrimitives.ReadUInt16BigEndian(span.Slice(maxp.Offset + 4, 2))
            : 0;

        return new TrueTypeFontFace(
            fontBytes, familyName, isBold, isItalic,
            unitsPerEm, ascender, descender, lineGap,
            advanceWidths, cmap4, cmap12, kerning, tables, numGlyphs);
    }

    internal float GetKerningPt(ushort leftGid, ushort rightGid, float fontSizePt) =>
        Kerning is not null && UnitsPerEm > 0
            ? (Kerning.GetAdjustmentFUnits(leftGid, rightGid) * fontSizePt) / UnitsPerEm
            : 0f;

    internal float GetCharAdvanceWidth(int codepoint, float fontSize)
    {
        ushort gid = MapCodepointToGid(codepoint);
        ushort rawAdvance = _advanceWidths.Length == 0
            ? UnitsPerEm
            : (gid < _advanceWidths.Length ? _advanceWidths[gid] : _advanceWidths[^1]);
        return ((float)rawAdvance * fontSize) / UnitsPerEm;
    }

    internal ushort MapCodepointToGid(int codepoint) =>
        TryMapCodepointToGid(codepoint, out ushort gid) ? gid : (ushort)0;

    /// <summary>
    /// Maps a Unicode codepoint (BMP or astral) to a glyph id. A format 4 (BMP) miss falls
    /// through to format 12: fonts that carry both subtables sometimes map a BMP codepoint
    /// only in format 12 (e.g. newer Arabic/CJK coverage), and format 4 alone must not hide it.
    /// Returns <see langword="false"/> (gid 0, <c>.notdef</c>) when no subtable maps the codepoint.
    /// </summary>
    internal bool TryMapCodepointToGid(int codepoint, out ushort gid)
    {
        gid = 0;
        if (codepoint < 0 || codepoint > 0x10FFFF)
            return false;

        if (codepoint <= 0xFFFF && _cmap4 is not null)
        {
            gid = _cmap4.Lookup(_fontBytes.Span, (ushort)codepoint);
            if (gid != 0)
                return true;
        }

        if (_cmap12 is not null)
        {
            gid = _cmap12.Lookup((uint)codepoint);
            if (gid != 0)
                return true;
        }

        gid = 0;
        return false;
    }

    /// <summary>True when the font maps <paramref name="codepoint"/> to a real glyph (not <c>.notdef</c>).</summary>
    internal bool HasGlyph(int codepoint) => TryMapCodepointToGid(codepoint, out _);

    private static ushort[] ParseHmtx(
        ReadOnlySpan<byte> span, int hmtxOff, int hmtxLen, ushort numberOfHMetrics, ushort unitsPerEm)
    {
        if (hmtxOff < 0 || numberOfHMetrics == 0)
            return [unitsPerEm];

        int count = Math.Min((int)numberOfHMetrics, hmtxLen / 4);
        if (count <= 0)
            return [unitsPerEm];

        var advances = new ushort[count];
        for (int i = 0; i < count; i++)
            advances[i] = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(hmtxOff + i * 4, 2));
        return advances;
    }

    private static (CmapFormat4? Fmt4, CmapFormat12? Fmt12) ParseCmap(
        ReadOnlySpan<byte> span, int cmapOff, int cmapLen)
    {
        if (cmapOff < 0 || cmapLen < 4)
            return (null, null);

        ushort numSubtables = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(cmapOff + 2, 2));
        int fmt4Off = -1;
        bool fmt4WinBmp = false;
        int fmt12Off = -1;

        for (int i = 0; i < numSubtables; i++)
        {
            int rec = cmapOff + 4 + i * 8;
            if (rec + 8 > span.Length) break;

            ushort platformId = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(rec, 2));
            ushort encodingId = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(rec + 2, 2));
            uint subtableRel = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(rec + 4, 4));
            if (subtableRel > (uint)cmapLen) continue;

            int subOff = cmapOff + (int)subtableRel;
            if (subOff + 2 > span.Length) continue;

            ushort fmt = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(subOff, 2));
            if (fmt == 4 && (!fmt4WinBmp || (platformId == 3 && encodingId == 1)))
            {
                fmt4Off = subOff;
                if (platformId == 3 && encodingId == 1)
                    fmt4WinBmp = true;
            }
            else if (fmt == 12 && fmt12Off < 0)
            {
                fmt12Off = subOff;
            }
        }

        CmapFormat4? cmap4 = fmt4Off >= 0 ? CmapFormat4.TryParse(span, fmt4Off) : null;
        CmapFormat12? cmap12 = fmt12Off >= 0 ? CmapFormat12.TryParse(span, fmt12Off) : null;
        return (cmap4, cmap12);
    }

    private static string ParseFamilyName(ReadOnlySpan<byte> span, int nameOff, int nameLen)
    {
        if (nameOff < 0 || nameLen < 6)
            return string.Empty;

        ushort count = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(nameOff + 2, 2));
        ushort stringOffset = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(nameOff + 4, 2));
        int storageBase = nameOff + stringOffset;

        string? macFallback = null;
        string? unicodeFallback = null;

        for (int i = 0; i < count; i++)
        {
            int rec = nameOff + 6 + i * 12;
            if (rec + 12 > span.Length) break;

            ushort platformId = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(rec, 2));
            ushort encodingId = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(rec + 2, 2));
            ushort nameId = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(rec + 6, 2));
            if (nameId != 1) continue; // NameID 1 = Font Family name

            ushort strLen = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(rec + 8, 2));
            ushort strOff = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(rec + 10, 2));
            int abs = storageBase + strOff;
            if (abs < 0 || abs + strLen > span.Length) continue;

            if (platformId == 3 && encodingId == 1)
                return Encoding.BigEndianUnicode.GetString(span.Slice(abs, strLen));
            if (platformId == 0 && unicodeFallback is null)
                unicodeFallback = Encoding.BigEndianUnicode.GetString(span.Slice(abs, strLen));
            if (platformId == 1 && encodingId == 0 && macFallback is null)
                macFallback = Encoding.Latin1.GetString(span.Slice(abs, strLen));
        }

        return unicodeFallback ?? macFallback ?? string.Empty;
    }

    private sealed class CmapFormat4
    {
        private readonly ushort[] _startCodes;
        private readonly ushort[] _endCodes;
        private readonly short[] _idDeltas;
        private readonly ushort[] _idRangeOffsets;
        private readonly int _idRangeOffsetBase;

        private CmapFormat4(
            ushort[] startCodes,
            ushort[] endCodes,
            short[] idDeltas,
            ushort[] idRangeOffsets,
            int idRangeOffsetBase)
        {
            _startCodes = startCodes;
            _endCodes = endCodes;
            _idDeltas = idDeltas;
            _idRangeOffsets = idRangeOffsets;
            _idRangeOffsetBase = idRangeOffsetBase;
        }

        internal static CmapFormat4? TryParse(ReadOnlySpan<byte> span, int offset)
        {
            if (offset + 14 > span.Length) return null;
            int segCountX2 = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(offset + 6, 2));
            int segCount = segCountX2 / 2;
            if (segCount <= 0) return null;

            int endOff = offset + 14;
            int startOff = endOff + segCountX2 + 2;
            int deltaOff = startOff + segCountX2;
            int rangeOff = deltaOff + segCountX2;
            if (rangeOff + segCountX2 > span.Length) return null;

            var startCodes = new ushort[segCount];
            var endCodes = new ushort[segCount];
            var idDeltas = new short[segCount];
            var idRangeOffsets = new ushort[segCount];

            for (int i = 0; i < segCount; i++)
            {
                endCodes[i] = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(endOff + i * 2, 2));
                startCodes[i] = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(startOff + i * 2, 2));
                idDeltas[i] = BinaryPrimitives.ReadInt16BigEndian(span.Slice(deltaOff + i * 2, 2));
                idRangeOffsets[i] = BinaryPrimitives.ReadUInt16BigEndian(span.Slice(rangeOff + i * 2, 2));
            }

            return new CmapFormat4(startCodes, endCodes, idDeltas, idRangeOffsets, rangeOff);
        }

        internal ushort Lookup(ReadOnlySpan<byte> fontSpan, ushort c)
        {
            int lo = 0;
            int hi = _endCodes.Length - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (c > _endCodes[mid])
                    lo = mid + 1;
                else if (c < _startCodes[mid])
                    hi = mid - 1;
                else
                {
                    ushort rangeOff = _idRangeOffsets[mid];
                    if (rangeOff == 0)
                        return (ushort)((c + _idDeltas[mid]) & 0xFFFF);

                    int glyphIdxPos = _idRangeOffsetBase + mid * 2 + rangeOff + (c - _startCodes[mid]) * 2;
                    if (glyphIdxPos + 2 > fontSpan.Length)
                        return 0;

                    ushort rawGid = BinaryPrimitives.ReadUInt16BigEndian(fontSpan.Slice(glyphIdxPos, 2));
                    return rawGid == 0 ? (ushort)0 : (ushort)((rawGid + _idDeltas[mid]) & 0xFFFF);
                }
            }
            return 0;
        }
    }

    private sealed class CmapFormat12
    {
        private readonly (uint Start, uint End, uint StartGlyph)[] _groups;

        private CmapFormat12((uint Start, uint End, uint StartGlyph)[] groups) => _groups = groups;

        internal static CmapFormat12? TryParse(ReadOnlySpan<byte> span, int offset)
        {
            if (offset + 16 > span.Length) return null;
            uint numGroups = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(offset + 12, 4));
            if (numGroups == 0 || offset + 16L + numGroups * 12L > span.Length) return null;

            var groups = new (uint, uint, uint)[numGroups];
            for (int i = 0; i < numGroups; i++)
            {
                int g = offset + 16 + i * 12;
                uint start = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(g, 4));
                uint end = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(g + 4, 4));
                uint startGlyph = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(g + 8, 4));
                groups[i] = (start, end, startGlyph);
            }
            return new CmapFormat12(groups);
        }

        internal ushort Lookup(uint cp)
        {
            int lo = 0;
            int hi = _groups.Length - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                var (start, end, startGlyph) = _groups[mid];
                if (cp > end) lo = mid + 1;
                else if (cp < start) hi = mid - 1;
                else
                {
                    uint gid = startGlyph + (cp - start);
                    return gid <= 0xFFFF ? (ushort)gid : (ushort)0;
                }
            }
            return 0;
        }
    }
}
