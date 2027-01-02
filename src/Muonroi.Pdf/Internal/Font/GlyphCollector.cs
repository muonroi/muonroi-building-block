namespace Muonroi.Pdf.Internal.Font;

/// <summary>Shaped glyphs collected for one family: glyph ids to retain in the subset,
/// their logical codepoints for ToUnicode, and missing-glyph occurrence counts
/// (logical codepoints whose shaped glyph is .notdef).</summary>
internal sealed record ShapedGlyphCollection(
    IReadOnlySet<ushort> GlyphIds,
    IReadOnlyDictionary<ushort, int[]> GlyphLogical,
    IReadOnlyDictionary<int, int> MissingCounts);

/// <summary>Full glyph-collection result for subsetting and diagnostics.</summary>
internal sealed record GlyphCollectionResult(
    IReadOnlyDictionary<string, IReadOnlyDictionary<int, int>> Counts,
    IReadOnlyDictionary<string, IReadOnlySet<int>> UsedCodepoints,
    IReadOnlyDictionary<string, ShapedGlyphCollection> Shaped);

/// <summary>
/// Collects, per CSS font family, what the writer will emit for every positioned
/// text element: shaped glyph ids + logical clusters for complex text (see
/// <see cref="FontTextShaping.ShapeGlyphs"/>), shaped codepoints for the legacy
/// Arabic presentation-form path, and plain codepoints otherwise. Occurrence
/// counts feed missing-glyph diagnostics. Astral characters collect as one
/// codepoint.
/// </summary>
internal sealed class GlyphCollector
{
    internal IReadOnlyDictionary<string, IReadOnlySet<int>> Collect(
        PositionedPageList pageList,
        TrueTypeFontCollection? fontCollection = null) =>
        CollectAll(pageList, fontCollection).UsedCodepoints;

    internal IReadOnlyDictionary<string, IReadOnlyDictionary<int, int>> CollectWithCounts(
        PositionedPageList pageList,
        TrueTypeFontCollection? fontCollection = null) =>
        CollectAll(pageList, fontCollection).Counts;

    internal GlyphCollectionResult CollectAll(
        PositionedPageList pageList,
        TrueTypeFontCollection? fontCollection = null,
        IReadOnlyDictionary<string, Lazy<ReadOnlyMemory<byte>>>? fontBytesMap = null)
    {
        var counts = new Dictionary<string, Dictionary<int, int>>(StringComparer.Ordinal);
        var used = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        var shapedIds = new Dictionary<string, HashSet<ushort>>(StringComparer.Ordinal);
        var shapedLogical = new Dictionary<string, Dictionary<ushort, int[]>>(
            StringComparer.Ordinal);
        var shapedMissing = new Dictionary<string, Dictionary<int, int>>(
            StringComparer.Ordinal);
        var faceCache = new Dictionary<string, TrueTypeFontFace?>(StringComparer.Ordinal);

        // The face shaping must match the bytes that will be subset for the family:
        // fontBytesMap holds exactly those bytes (first registered face per family).
        // Without a bytes map (unit tests, native-style binding) resolve the variant
        // face from the collection per element.
        TrueTypeFontFace? FaceFor(string family, bool bold, bool italic)
        {
            if (fontBytesMap is not null)
            {
                if (faceCache.TryGetValue(family, out TrueTypeFontFace? cached))
                    return cached;
                TrueTypeFontFace? face = null;
                Lazy<ReadOnlyMemory<byte>>? bytes = null;
                if (fontBytesMap.TryGetValue(family, out Lazy<ReadOnlyMemory<byte>>? direct))
                    bytes = direct;
                else if (BundledFonts.CanonicalForAlias(family) is { } canonical &&
                         fontBytesMap.TryGetValue(canonical, out Lazy<ReadOnlyMemory<byte>>? aliasBytes))
                    bytes = aliasBytes;
                if (bytes is not null)
                    face = TrueTypeFontFace.TryParse(bytes.Value);
                faceCache[family] = face;
                return face;
            }
            return fontCollection is not null &&
                   fontCollection.TryGet(family, out TrueTypeFontCollection.StyleFamily? style)
                ? style.Resolve(bold, italic)
                : null;
        }

        foreach (PositionedPage page in pageList.Pages)
        {
            foreach (PositionedElement element in page.Elements)
            {
                if (element.Source is not InlineBox inlineBox)
                    continue;

                // Itemized segments collect under their resolved family, not the box's
                // first stack family, so each subset contains exactly its own glyphs.
                string family = element.ResolvedFontFamily(inlineBox);
                if (string.IsNullOrEmpty(family))
                    continue;

                string renderText = FontTextShaping.RenderText(element, inlineBox);
                if (renderText.Length == 0)
                    continue;

                if (!counts.TryGetValue(family, out Dictionary<int, int>? familyCounts))
                    counts[family] = familyCounts = new Dictionary<int, int>();
                if (!used.TryGetValue(family, out HashSet<int>? familyUsed))
                    used[family] = familyUsed = new HashSet<int>();

                TrueTypeFontFace? face = FaceFor(family,
                    element.Bold ?? inlineBox.Bold, element.Italic ?? inlineBox.Italic);
                ShapedRun? run = face is not null
                    ? FontTextShaping.ShapeGlyphs(element, inlineBox, face)
                    : null;

                if (run is not null && face is not null)
                {
                    if (!shapedIds.TryGetValue(family, out HashSet<ushort>? ids))
                        shapedIds[family] = ids = new HashSet<ushort>();
                    if (!shapedLogical.TryGetValue(family, out Dictionary<ushort, int[]>? logical))
                        shapedLogical[family] = logical = new Dictionary<ushort, int[]>();
                    if (!shapedMissing.TryGetValue(family, out Dictionary<int, int>? missing))
                        shapedMissing[family] = missing = new Dictionary<int, int>();

                    foreach (Rune rune in renderText.EnumerateRunes())
                        familyUsed.Add(rune.Value);

                    foreach (ShapedGlyphItem glyph in run.Glyphs)
                    {
                        ids.Add(glyph.Gid);
                        RecordLogical(face, logical, glyph);
                        if (glyph.Gid == 0 && !glyph.Hidden)
                        {
                            foreach (int cp in glyph.Cluster)
                            {
                                if (!FontTextShaping.IsIgnorableForMissingGlyph(cp))
                                    missing[cp] = missing.TryGetValue(cp, out int n) ? n + 1 : 1;
                            }
                        }
                    }
                }
                else
                {
                    // Legacy path: Arabic presentation-form shaping + BiDi reorder.
                    // Shaping is the identity for pure-LTR text (fast path).
                    string legacyShaped = BidiReorderer.ContainsRtl(renderText.AsSpan()) ||
                                    inlineBox.Direction == "rtl"
                        ? FontTextShaping.Shape(element, inlineBox)
                        : renderText;
                    foreach (Rune rune in legacyShaped.EnumerateRunes())
                    {
                        int codepoint = rune.Value;
                        familyCounts[codepoint] =
                            familyCounts.TryGetValue(codepoint, out int n) ? n + 1 : 1;
                        familyUsed.Add(codepoint);
                    }
                }

                // Word segments carry no inter-word spaces (the writer positions each
                // word), but keep U+0020 in the subset when the source run contains
                // spaces: full-text fallback elements, form-field appearances and
                // text extraction rely on it.
                if (inlineBox.Text is { } source && source.Contains(' '))
                {
                    familyUsed.Add(' ');
                    if (!familyCounts.ContainsKey(' '))
                        familyCounts[' '] = 1;
                }
            }
        }

        var shaped = new Dictionary<string, ShapedGlyphCollection>(StringComparer.Ordinal);
        foreach ((string family, HashSet<ushort> ids) in shapedIds)
        {
            shaped[family] = new ShapedGlyphCollection(
                ids,
                shapedLogical[family],
                shapedMissing[family]);
        }

        return new GlyphCollectionResult(
            counts.ToDictionary(kvp => kvp.Key,
                kvp => (IReadOnlyDictionary<int, int>)kvp.Value, StringComparer.Ordinal),
            used.ToDictionary(kvp => kvp.Key,
                kvp => (IReadOnlySet<int>)kvp.Value, StringComparer.Ordinal),
            shaped);
    }

    // ToUnicode is per glyph id, but one glyph can stand for different clusters in
    // different contexts (a decomposition dot vs the same glyph typed directly).
    // Prefer a non-empty cluster, then the canonical single-codepoint cluster the
    // cmap maps to this glyph, then the first seen.
    private static void RecordLogical(TrueTypeFontFace face,
        Dictionary<ushort, int[]> logical, ShapedGlyphItem glyph)
    {
        if (!logical.TryGetValue(glyph.Gid, out int[]? existing))
        {
            logical[glyph.Gid] = glyph.Cluster;
            return;
        }
        if (existing.Length == 0 && glyph.Cluster.Length > 0)
        {
            logical[glyph.Gid] = glyph.Cluster;
            return;
        }
        if (glyph.Cluster.Length == 1 && existing.Length != 1 &&
            face.MapCodepointToGid(glyph.Cluster[0]) == glyph.Gid)
            logical[glyph.Gid] = glyph.Cluster;
    }
}
