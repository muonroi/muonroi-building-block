namespace Muonroi.Pdf.Internal.Layout;

internal interface ITextMetrics
{
    float GetCharWidth(char c, string fontFamily, float fontSize, bool bold, bool italic);

    /// <summary>
    /// Advance width for a Unicode codepoint. Astral codepoints are one glyph; the default
    /// implementation measures them as U+FFFD, real font metrics override with the cmap lookup.
    /// </summary>
    float GetCodepointWidth(int codepoint, string fontFamily, float fontSize, bool bold, bool italic) =>
        GetCharWidth(codepoint <= 0xFFFF ? (char)codepoint : '\uFFFD', fontFamily, fontSize, bold, italic);

    /// <summary>
    /// Font fallback itemization: resolve one codepoint to the first family in
    /// <paramref name="families"/> (the element's CSS stack) whose face covers it, then to
    /// any registered fallback faces in provider order. Returns false when these metrics
    /// have no coverage information (estimated metrics), in which case the caller keeps the
    /// whole run in the first stack family. When true, <paramref name="resolvedFamily"/>
    /// is the covering family, or the first stack family when nothing covers the codepoint
    /// (it renders as .notdef and is reported by missing-glyph diagnostics under that name).
    /// </summary>
    /// <param name="families">Ordered CSS font-family stack.</param>
    /// <param name="stackKey">Cache key identifying <paramref name="families"/>.</param>
    /// <param name="codepoint">Unicode scalar value to resolve.</param>
    /// <param name="bold">Whether the run is bold (variant-aware coverage).</param>
    /// <param name="italic">Whether the run is italic (variant-aware coverage).</param>
    /// <param name="resolvedFamily">The family the codepoint renders in.</param>
    bool TryResolveFontFamily(IReadOnlyList<string> families, string stackKey, int codepoint,
        bool bold, bool italic, out string resolvedFamily)
    {
        resolvedFamily = families.Count > 0 ? families[0] : "serif";
        return false;
    }

    /// <summary>
    /// Advance width of a whole text run in one family, shaped when the text needs
    /// complex shaping (ligatures/conjuncts/emoji sequences measure as the single
    /// glyph they render as, not the sum of component codepoints).
    /// </summary>
    float MeasureTextWidth(string text, string fontFamily, float fontSize, bool bold, bool italic)
    {
        float width = 0f;
        foreach (Rune rune in text.EnumerateRunes())
            width += GetCodepointWidth(rune.Value, fontFamily, fontSize, bold, italic);
        return width;
    }

    /// <summary>
    /// Resolves an emoji sequence (ZWJ sequence, flag, keycap, skin-tone or VS16
    /// presentation) to one family as a whole: the first stack/fallback family
    /// whose face shapes it to a single glyph, else the first covering every
    /// codepoint. False when coverage is unknown or nothing qualifies.
    /// </summary>
    bool TryResolveSequenceFamily(IReadOnlyList<string> families, string stackKey,
        IReadOnlyList<int> codepoints, bool bold, bool italic, out string resolvedFamily)
    {
        resolvedFamily = families.Count > 0 ? families[0] : "serif";
        return false;
    }

    float GetLineHeight(string fontFamily, float fontSize);
    float GetAscender(string fontFamily, float fontSize);
    float GetDescender(string fontFamily, float fontSize);
}
