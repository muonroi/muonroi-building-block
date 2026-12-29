namespace Muonroi.Pdf.Internal.Font;

/// <summary>
/// Collects, per CSS font family, the shaped codepoints the writer will emit for every
/// positioned text element (see <see cref="FontTextShaping"/>), with occurrence counts for
/// missing-glyph diagnostics. Astral characters collect as one codepoint.
/// </summary>
internal sealed class GlyphCollector
{
    internal IReadOnlyDictionary<string, IReadOnlySet<int>> Collect(
        PositionedPageList pageList,
        TrueTypeFontCollection? fontCollection = null) =>
        CollectWithCounts(pageList, fontCollection).ToDictionary(
            kvp => kvp.Key,
            kvp => (IReadOnlySet<int>)new HashSet<int>(kvp.Value.Keys),
            StringComparer.Ordinal);

    internal IReadOnlyDictionary<string, IReadOnlyDictionary<int, int>> CollectWithCounts(
        PositionedPageList pageList,
        TrueTypeFontCollection? fontCollection = null)
    {
        _ = fontCollection;
        var result = new Dictionary<string, Dictionary<int, int>>(StringComparer.Ordinal);
        // The same box/word repeats across pages (headers, fixed boxes, table header rows);
        // shaping is pure, so memoize it for the duration of one collection pass.
        var shapedCache = new Dictionary<(InlineBox Box, string? RenderedText), string>();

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

                if (!result.TryGetValue(family, out Dictionary<int, int>? counts))
                    result[family] = counts = new Dictionary<int, int>();

                // We do NOT gate on fontCollection.TryGet(inlineBox.FontFamily) here:
                // FontCollection indexes fonts by their internal TTF name-table value, which
                // is unrelated to the CSS @font-face family name. Attempting a lookup by CSS
                // family name always misses and produces an empty codepoint set, which in turn
                // causes the subsetter to produce an empty cp→newGid map → blank PDF output.
                // The subsetter itself determines which codepoints it can map; codepoints with
                // no glyph in the font simply get no entry in the map (they are emitted as
                // .notdef / 0x0000), so over-collecting here is harmless.
                // Shaping is the identity for pure-LTR text (BidiReorderer fast-path),
                // so the memo cache only earns its entries when RTL shaping actually
                // transforms the text; caching every unique table cell was pure overhead.
                string shaped;
                if (!BidiReorderer.ContainsRtl(renderText.AsSpan()))
                {
                    shaped = renderText;
                }
                else
                {
                    var cacheKey = (inlineBox, element.RenderedText);
                    if (!shapedCache.TryGetValue(cacheKey, out string? cachedShaped))
                        shapedCache[cacheKey] = cachedShaped = FontTextShaping.Shape(element, inlineBox);
                    shaped = cachedShaped;
                }

                foreach (System.Text.Rune rune in shaped.EnumerateRunes())
                {
                    int codepoint = rune.Value;
                    counts[codepoint] = counts.TryGetValue(codepoint, out int n) ? n + 1 : 1;
                }

                // Word segments carry no inter-word spaces (the writer positions each word),
                // but keep U+0020 in the subset when the source run contains spaces: full-text
                // fallback elements, form-field appearances and text extraction rely on it,
                // and it preserves the previously collected set.
                if (inlineBox.Text is { } source && source.Contains(' ') && !counts.ContainsKey(' '))
                    counts[' '] = 1;
            }
        }

        return result.ToDictionary(
            kvp => kvp.Key,
            kvp => (IReadOnlyDictionary<int, int>)kvp.Value,
            StringComparer.Ordinal);
    }
}
