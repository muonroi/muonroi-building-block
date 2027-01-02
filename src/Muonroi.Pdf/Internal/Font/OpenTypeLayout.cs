namespace Muonroi.Pdf.Internal.Font;

/// <summary>
/// Bounds-checked big-endian reads over raw sfnt bytes. Every OpenType structure in a
/// template-supplied font is untrusted input: reads outside the font return zero instead
/// of throwing, so a malformed GSUB/GPOS/GDEF table degrades to "no shaping" rather
/// than failing the render.
/// </summary>
internal static class SfntRead
{
    internal static ushort U16(ReadOnlySpan<byte> font, int offset) =>
        offset >= 0 && offset + 2 <= font.Length
            ? BinaryPrimitives.ReadUInt16BigEndian(font.Slice(offset, 2))
            : (ushort)0;

    internal static short I16(ReadOnlySpan<byte> font, int offset) => (short)U16(font, offset);

    internal static uint U32(ReadOnlySpan<byte> font, int offset) =>
        offset >= 0 && offset + 4 <= font.Length
            ? BinaryPrimitives.ReadUInt32BigEndian(font.Slice(offset, 4))
            : 0u;

    /// <summary>Offset16 field at <paramref name="fieldOffset"/>, relative to the
    /// start of its containing table (<paramref name="baseOffset"/>), per OpenType.</summary>
    internal static int Offset16(ReadOnlySpan<byte> font, int baseOffset, int fieldOffset)
    {
        ushort value = U16(font, fieldOffset);
        return value == 0 ? -1 : baseOffset + value;
    }

    internal static int Offset32(ReadOnlySpan<byte> font, int baseOffset, int fieldOffset)
    {
        uint value = U32(font, fieldOffset);
        return value == 0 || value > int.MaxValue ? -1 : baseOffset + (int)value;
    }

    internal static string Tag(ReadOnlySpan<byte> font, int offset) =>
        offset >= 0 && offset + 4 <= font.Length
            ? Encoding.ASCII.GetString(font.Slice(offset, 4))
            : string.Empty;
}

/// <summary>
/// OpenType coverage table (format 1 glyph list / format 2 ranges) with coverage-index
/// lookup. Stored as sorted ranges so large coverages (CJK, emoji) stay compact.
/// </summary>
internal sealed class OpenTypeCoverage
{
    private readonly (ushort Start, ushort End, int StartIndex)[] _ranges;

    private OpenTypeCoverage((ushort, ushort, int)[] ranges) => _ranges = ranges;

    internal static OpenTypeCoverage? TryParse(ReadOnlySpan<byte> font, int offset)
    {
        if (offset < 0)
            return null;
        ushort format = SfntRead.U16(font, offset);
        if (format == 1)
        {
            int count = SfntRead.U16(font, offset + 2);
            var ranges = new List<(ushort, ushort, int)>();
            for (int i = 0; i < count; i++)
            {
                ushort gid = SfntRead.U16(font, offset + 4 + i * 2);
                if (ranges.Count > 0 && ranges[^1].Item2 + 1 == gid)
                    ranges[^1] = (ranges[^1].Item1, gid, ranges[^1].Item3);
                else
                    ranges.Add((gid, gid, i));
            }
            return new OpenTypeCoverage(ranges.ToArray());
        }
        if (format == 2)
        {
            int count = SfntRead.U16(font, offset + 2);
            var ranges = new (ushort, ushort, int)[count];
            for (int i = 0; i < count; i++)
            {
                int rec = offset + 4 + i * 6;
                ranges[i] = (SfntRead.U16(font, rec), SfntRead.U16(font, rec + 2),
                    SfntRead.U16(font, rec + 4));
            }
            return new OpenTypeCoverage(ranges);
        }
        return null;
    }

    /// <summary>Coverage index of <paramref name="gid"/>, or -1 when not covered.</summary>
    internal int IndexOf(ushort gid)
    {
        int lo = 0, hi = _ranges.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            (ushort start, ushort end, int startIndex) = _ranges[mid];
            if (gid < start) hi = mid - 1;
            else if (gid > end) lo = mid + 1;
            else return startIndex + (gid - start);
        }
        return -1;
    }

    internal bool Covers(ushort gid) => IndexOf(gid) >= 0;
}

/// <summary>OpenType class definition table (format 1 / format 2).</summary>
internal sealed class OpenTypeClassDef
{
    private readonly (ushort Start, ushort End, ushort Class)[] _ranges;

    private OpenTypeClassDef((ushort, ushort, ushort)[] ranges) => _ranges = ranges;

    internal static OpenTypeClassDef? TryParse(ReadOnlySpan<byte> font, int offset)
    {
        if (offset < 0)
            return null;
        ushort format = SfntRead.U16(font, offset);
        if (format == 1)
        {
            ushort startGlyph = SfntRead.U16(font, offset + 2);
            int count = SfntRead.U16(font, offset + 4);
            var ranges = new List<(ushort, ushort, ushort)>();
            for (int i = 0; i < count; i++)
            {
                ushort cls = SfntRead.U16(font, offset + 6 + i * 2);
                ushort gid = (ushort)(startGlyph + i);
                if (ranges.Count > 0 && ranges[^1].Item3 == cls && ranges[^1].Item2 + 1 == gid)
                    ranges[^1] = (ranges[^1].Item1, gid, cls);
                else
                    ranges.Add((gid, gid, cls));
            }
            return new OpenTypeClassDef(ranges.ToArray());
        }
        if (format == 2)
        {
            int count = SfntRead.U16(font, offset + 2);
            var ranges = new (ushort, ushort, ushort)[count];
            for (int i = 0; i < count; i++)
            {
                int rec = offset + 4 + i * 6;
                ranges[i] = (SfntRead.U16(font, rec), SfntRead.U16(font, rec + 2),
                    SfntRead.U16(font, rec + 4));
            }
            return new OpenTypeClassDef(ranges);
        }
        return null;
    }

    internal ushort ClassOf(ushort gid)
    {
        int lo = 0, hi = _ranges.Length - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            (ushort start, ushort end, ushort cls) = _ranges[mid];
            if (gid < start) hi = mid - 1;
            else if (gid > end) lo = mid + 1;
            else return cls;
        }
        return 0;
    }
}

/// <summary>
/// Parsed GDEF table: glyph classes (1 base, 2 ligature, 3 mark, 4 component),
/// mark-attachment classes, and mark glyph sets used by lookup flags.
/// </summary>
internal sealed class OpenTypeGdef
{
    private readonly OpenTypeClassDef? _glyphClass;
    private readonly OpenTypeClassDef? _markAttachClass;
    private readonly OpenTypeCoverage[] _markGlyphSets;

    private OpenTypeGdef(OpenTypeClassDef? glyphClass, OpenTypeClassDef? markAttachClass,
        OpenTypeCoverage[] markGlyphSets)
    {
        _glyphClass = glyphClass;
        _markAttachClass = markAttachClass;
        _markGlyphSets = markGlyphSets;
    }

    internal static OpenTypeGdef? TryParse(ReadOnlySpan<byte> font, int offset)
    {
        if (offset < 0)
            return null;
        // GDEF header: version(4) glyphClassDef(2) attachList(2) ligCaretList(2)
        // markAttachClassDef(2) [markGlyphSetsDef(2) in 1.2+]
        OpenTypeClassDef? glyphClass =
            OpenTypeClassDef.TryParse(font, SfntRead.Offset16(font, offset, offset + 4));
        OpenTypeClassDef? markAttach =
            OpenTypeClassDef.TryParse(font, SfntRead.Offset16(font, offset, offset + 10));
        var sets = Array.Empty<OpenTypeCoverage>();
        ushort minor = SfntRead.U16(font, offset + 2);
        if (minor >= 2)
        {
            int setsOff = SfntRead.Offset16(font, offset, offset + 12);
            if (setsOff >= 0)
            {
                int count = SfntRead.U16(font, setsOff + 2);
                var list = new List<OpenTypeCoverage>(count);
                for (int i = 0; i < count; i++)
                {
                    OpenTypeCoverage? cov = OpenTypeCoverage.TryParse(
                        font, SfntRead.Offset32(font, setsOff, setsOff + 4 + i * 4));
                    if (cov is not null)
                        list.Add(cov);
                }
                sets = list.ToArray();
            }
        }
        return new OpenTypeGdef(glyphClass, markAttach, sets);
    }

    /// <summary>GDEF glyph class, or 0 when the font has no class for the glyph.</summary>
    internal ushort GlyphClass(ushort gid) => _glyphClass?.ClassOf(gid) ?? 0;

    internal ushort MarkAttachClass(ushort gid) => _markAttachClass?.ClassOf(gid) ?? 0;

    internal bool InMarkGlyphSet(int setIndex, ushort gid) =>
        setIndex >= 0 && setIndex < _markGlyphSets.Length && _markGlyphSets[setIndex].Covers(gid);
}

/// <summary>One GSUB/GPOS lookup: type, flags, and subtable offsets into the font.</summary>
internal sealed class OpenTypeLookup
{
    internal required ushort Type { get; init; }
    internal required ushort Flag { get; init; }
    internal required int[] SubtableOffsets { get; init; }
    internal required ushort MarkFilteringSet { get; init; }

    internal bool IgnoreBaseGlyphs => (Flag & 0x0002) != 0;
    internal bool IgnoreLigatures => (Flag & 0x0004) != 0;
    internal bool IgnoreMarks => (Flag & 0x0008) != 0;
    internal ushort MarkAttachmentClass => (ushort)(Flag >> 8);
}

/// <summary>
/// Parsed GSUB or GPOS table: script/feature/lookup lists. Feature-to-lookup resolution
/// is script-aware (e.g. Devanagari <c>dev2</c> vs <c>deva</c>, Arabic <c>arab</c>):
/// the caller passes script tags in priority order and the first script that declares
/// the feature wins, falling back to <c>DFLT</c> and then to any script declaring it.
/// </summary>
internal sealed class OpenTypeLayoutTable
{
    private readonly Dictionary<string, List<int>> _scriptFeatures = new(StringComparer.Ordinal);
    private readonly List<(string Tag, int[] Lookups)> _features = [];
    private readonly OpenTypeLookup[] _lookups;

    internal IReadOnlyList<OpenTypeLookup> Lookups => _lookups;

    private OpenTypeLayoutTable(OpenTypeLookup[] lookups) => _lookups = lookups;

    internal static OpenTypeLayoutTable? TryParse(ReadOnlySpan<byte> font, int offset)
    {
        if (offset < 0)
            return null;
        int scriptListOff = SfntRead.Offset16(font, offset, offset + 4);
        int featureListOff = SfntRead.Offset16(font, offset, offset + 6);
        int lookupListOff = SfntRead.Offset16(font, offset, offset + 8);
        if (lookupListOff < 0)
            return null;

        int lookupCount = SfntRead.U16(font, lookupListOff);
        var lookups = new OpenTypeLookup[lookupCount];
        for (int i = 0; i < lookupCount; i++)
        {
            int lookupOff = SfntRead.Offset16(font, lookupListOff, lookupListOff + 2 + i * 2);
            if (lookupOff < 0)
            {
                lookups[i] = new OpenTypeLookup
                {
                    Type = 0, Flag = 0, SubtableOffsets = [], MarkFilteringSet = 0xFFFF,
                };
                continue;
            }
            ushort type = SfntRead.U16(font, lookupOff);
            ushort flag = SfntRead.U16(font, lookupOff + 2);
            int subCount = SfntRead.U16(font, lookupOff + 4);
            var subs = new int[subCount];
            for (int s = 0; s < subCount; s++)
                subs[s] = SfntRead.Offset16(font, lookupOff, lookupOff + 6 + s * 2);
            ushort markFilteringSet = (flag & 0x0010) != 0
                ? SfntRead.U16(font, lookupOff + 6 + subCount * 2)
                : (ushort)0xFFFF;
            lookups[i] = new OpenTypeLookup
            {
                Type = type, Flag = flag, SubtableOffsets = subs,
                MarkFilteringSet = markFilteringSet,
            };
        }

        var table = new OpenTypeLayoutTable(lookups);

        if (featureListOff >= 0)
        {
            int featureCount = SfntRead.U16(font, featureListOff);
            for (int i = 0; i < featureCount; i++)
            {
                int rec = featureListOff + 2 + i * 6;
                string tag = SfntRead.Tag(font, rec);
                int featureOff = SfntRead.Offset16(font, featureListOff, rec + 4);
                if (featureOff < 0)
                {
                    table._features.Add((tag, []));
                    continue;
                }
                int count = SfntRead.U16(font, featureOff + 2);
                var indices = new int[count];
                for (int k = 0; k < count; k++)
                    indices[k] = SfntRead.U16(font, featureOff + 4 + k * 2);
                table._features.Add((tag, indices));
            }
        }

        if (scriptListOff >= 0)
        {
            int scriptCount = SfntRead.U16(font, scriptListOff);
            for (int i = 0; i < scriptCount; i++)
            {
                int rec = scriptListOff + 2 + i * 6;
                string tag = SfntRead.Tag(font, rec);
                int scriptOff = SfntRead.Offset16(font, scriptListOff, rec + 4);
                if (scriptOff < 0)
                    continue;
                // Default LangSys only: language-specific LangSys records carry
                // per-language feature variants (e.g. Devanagari pres/half per
                // language) and merging them applies conflicting lookups. Layout
                // has no language selection yet, so default-language shaping wins.
                var featureIndices = new List<int>();
                int defaultLangSys = SfntRead.Offset16(font, scriptOff, scriptOff);
                CollectLangSysFeatures(font, defaultLangSys, featureIndices);
                table._scriptFeatures[tag] = featureIndices;
            }
        }

        return table;
    }

    private static void CollectLangSysFeatures(ReadOnlySpan<byte> font, int langSysOff,
        List<int> into)
    {
        if (langSysOff < 0)
            return;
        // LangSys: lookupOrder(2) requiredFeatureIndex(2) featureIndexCount(2) indices[]
        ushort required = SfntRead.U16(font, langSysOff + 2);
        if (required != 0xFFFF && !into.Contains(required))
            into.Add(required);
        int count = SfntRead.U16(font, langSysOff + 4);
        for (int i = 0; i < count; i++)
        {
            int index = SfntRead.U16(font, langSysOff + 6 + i * 2);
            if (!into.Contains(index))
                into.Add(index);
        }
    }

    internal bool HasFeature(IReadOnlyList<string> scriptTags, string featureTag) =>
        GetFeatureLookups(scriptTags, featureTag).Length > 0;

    /// <summary>Lookup indices for a feature under the first matching script,
    /// falling back to the DFLT script. Language/script variants registered under
    /// other scripts are not merged in.</summary>
    internal int[] GetFeatureLookups(IReadOnlyList<string> scriptTags, string featureTag)
    {
        foreach (string script in scriptTags)
        {
            int[] lookups = LookupsForScript(script, featureTag);
            if (lookups.Length > 0)
                return lookups;
        }
        return LookupsForScript("DFLT", featureTag);
    }

    private int[] LookupsForScript(string script, string featureTag)
    {
        if (!_scriptFeatures.TryGetValue(script, out List<int>? featureIndices))
            return [];
        var lookups = new List<int>();
        foreach (int featureIndex in featureIndices)
        {
            if (featureIndex >= _features.Count || _features[featureIndex].Tag != featureTag)
                continue;
            foreach (int lookup in _features[featureIndex].Lookups)
            {
                if (!lookups.Contains(lookup))
                    lookups.Add(lookup);
            }
        }
        return lookups.ToArray();
    }
}
