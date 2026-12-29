namespace Muonroi.Pdf.Internal.Font;

/// <summary>
/// The single text transform shared by glyph collection and PDF writing, so the font subset
/// always contains exactly the glyphs the writer emits. The writer draws
/// <see cref="PositionedElement.RenderedText"/> (the per-word segment, already
/// text-transformed by inline layout) after BiDi visual reordering / Arabic presentation-form
/// shaping; collection must apply the identical shaping or shaped codepoints (e.g. U+FE8E)
/// are missing from the subset and render as <c>.notdef</c> even when the font has them.
/// </summary>
internal static class FontTextShaping
{
    /// <summary>Visual-order, shaped text for one positioned element — what the writer emits.</summary>
    internal static string Shape(PositionedElement element, InlineBox inline) =>
        // Each positioned run is shaped as its own bidi paragraph; the run direction
        // (dir/CSS direction, inherited) is the base direction, which is also what
        // unicode-bidi:isolate requires for the isolated segment.
        BidiReorderer.ReorderForVisualDisplay(RenderText(element, inline),
            baseRtl: inline.Direction == "rtl");

    /// <summary>
    /// The unshaped text an element renders: its per-word <see cref="PositionedElement.RenderedText"/>
    /// when present, otherwise the full inline text with CSS text-transform applied (matching
    /// inline layout, which transforms before word-splitting into RenderedText).
    /// </summary>
    internal static string RenderText(PositionedElement element, InlineBox inline) =>
        element.RenderedText ?? ApplyTextTransform(inline.Text ?? string.Empty, inline.TextTransform);

    internal static string ApplyTextTransform(string text, string? textTransform) =>
        textTransform switch
        {
            "uppercase" => text.ToUpperInvariant(),
            "lowercase" => text.ToLowerInvariant(),
            "capitalize" => Capitalize(text),
            _ => text,
        };

    // CSS capitalize: titlecase the first letter of each word; the rest is unchanged.
    private static string Capitalize(string text)
    {
        char[] chars = text.ToCharArray();
        bool wordStart = true;
        for (int i = 0; i < chars.Length; i++)
        {
            if (char.IsLetter(chars[i]))
            {
                if (wordStart) chars[i] = char.ToUpperInvariant(chars[i]);
                wordStart = false;
            }
            else if (!char.IsDigit(chars[i]) && chars[i] != '\'')
            {
                wordStart = true;
            }
        }
        return new string(chars);
    }

    /// <summary>
    /// Codepoints of <paramref name="text"/> as Unicode scalar values. Astral characters are a
    /// single codepoint (never two surrogate halves); unpaired surrogates surface as U+FFFD.
    /// </summary>
    internal static IEnumerable<int> Codepoints(string text)
    {
        foreach (Rune rune in text.EnumerateRunes())
            yield return rune.Value;
    }

    /// <summary>
    /// Codepoints that never produce a missing-glyph warning: whitespace and control/format
    /// characters (bidi controls, joiners, BOM) render invisibly or as spacing, so a font
    /// lacking a glyph for them is not a visible defect.
    /// </summary>
    internal static bool IsIgnorableForMissingGlyph(int codepoint) =>
        codepoint <= 0x20
        || codepoint is >= 0x7F and <= 0x9F
        || codepoint is 0x00A0 or 0x1680 or >= 0x2000 and <= 0x200F
        || codepoint is >= 0x2028 and <= 0x202E or 0x205F or 0x2060 or 0x3000 or 0xFEFF
        || codepoint is >= 0xFE00 and <= 0xFE0F or >= 0xE0020 and <= 0xE007F
        || codepoint is >= 0xE0100 and <= 0xE01EF;

    /// <summary>
    /// Glyph-level shaping for one positioned element in a resolved face: GSUB
    /// ligatures/contextual forms, Indic/Thai reordering, Arabic joining, GPOS
    /// mark attachment and kerning, BiDi visual positions. Returns null when the
    /// legacy codepoint path should handle the element (plain text, or Arabic in a
    /// presentation-form-only font). Glyph collection and the writer both call
    /// this so the subset contains exactly the glyphs emitted.
    /// </summary>
    internal static ShapedRun? ShapeGlyphs(PositionedElement element, InlineBox inline,
        TrueTypeFontFace face)
    {
        string text = RenderText(element, inline);
        if (text.Length == 0 || !ComplexTextShaper.ShouldShapeGlyphs(text, face))
            return null;
        return ComplexTextShaper.Shape(face, text, baseRtl: inline.Direction == "rtl");
    }
}
