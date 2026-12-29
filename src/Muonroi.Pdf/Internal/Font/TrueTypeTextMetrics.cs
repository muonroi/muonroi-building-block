namespace Muonroi.Pdf.Internal.Font;

/// <summary>
/// Pure-managed TrueType text metrics replacing <c>SixLaborsTextMetrics</c> (zero third-party deps).
/// Memoizes per-render character widths and vertical metrics using direct TrueType table reads.
/// Also owns font fallback itemization (<see cref="ITextMetrics.TryResolveFontFamily"/>): the
/// collection supplies per-family glyph coverage, the fallback families are the provider faces
/// consulted after the CSS stack in order, and the range restrictions carry
/// <c>unicode-range</c> limits per family.
/// </summary>
internal sealed class TrueTypeTextMetrics(
    TrueTypeFontCollection collection,
    IReadOnlyList<string>? fallbackFamilies = null,
    IReadOnlyDictionary<string, IReadOnlyList<UnicodeRange>>? rangeRestrictions = null) : ITextMetrics
{
    private readonly TrueTypeFontCollection _collection = collection;
    private readonly IReadOnlyList<string> _fallbackFamilies = fallbackFamilies ?? Array.Empty<string>();
    private readonly IReadOnlyDictionary<string, IReadOnlyList<UnicodeRange>> _rangeRestrictions =
        rangeRestrictions ?? new Dictionary<string, IReadOnlyList<UnicodeRange>>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Family, float Size, bool Bold, bool Italic, int Codepoint), float> _charWidthCache = new();
    private readonly Dictionary<(string Family, float Size), VerticalMetrics> _verticalCache = new();
    private readonly Dictionary<(string StackKey, int Codepoint, bool Bold, bool Italic), string> _resolveCache = new();
    private readonly Dictionary<(string StackKey, string Family, float Size, bool Bold, bool Italic, string Word), float> _wordWidthCache = new();

    private readonly record struct VerticalMetrics(float LineHeight, float Ascender, float Descender);

    public float GetCharWidth(char c, string fontFamily, float fontSize, bool bold, bool italic) =>
        GetCodepointWidth(c, fontFamily, fontSize, bold, italic);

    public float GetCodepointWidth(int codepoint, string fontFamily, float fontSize, bool bold, bool italic)
    {
        (string, float, bool, bool, int) key = (fontFamily, fontSize, bold, italic, codepoint);
        if (_charWidthCache.TryGetValue(key, out float cached))
            return cached;

        float width;
        if (_collection.TryGet(fontFamily, out TrueTypeFontCollection.StyleFamily? family) &&
            family.Resolve(bold, italic) is { } face)
        {
            width = face.GetCharAdvanceWidth(codepoint, fontSize);
        }
        else
        {
            width = fontSize * 0.6f;
        }

        _charWidthCache[key] = width;
        return width;
    }

    public bool TryResolveFontFamily(IReadOnlyList<string> families, string stackKey, int codepoint,
        bool bold, bool italic, out string resolvedFamily)
    {
        var key = (stackKey, codepoint, bold, italic);
        if (_resolveCache.TryGetValue(key, out string? cached))
        {
            resolvedFamily = cached;
            return true;
        }

        resolvedFamily = families.Count > 0 ? families[0] : "serif";
        bool found = false;
        foreach (string family in families)
        {
            if (Covers(family, codepoint, bold, italic))
            {
                resolvedFamily = family;
                found = true;
                break;
            }
        }

        if (!found)
        {
            foreach (string family in _fallbackFamilies)
            {
                // Already tried as part of the stack (stack order wins over provider order).
                bool inStack = false;
                foreach (string stackFamily in families)
                {
                    if (string.Equals(stackFamily, family, StringComparison.OrdinalIgnoreCase))
                    {
                        inStack = true;
                        break;
                    }
                }
                if (!inStack && Covers(family, codepoint, bold, italic))
                {
                    resolvedFamily = family;
                    break;
                }
            }
        }

        _resolveCache[key] = resolvedFamily;
        return true;
    }

    // A family covers a codepoint when its unicode-range (if any) admits the codepoint and
    // the variant face that would render it has a glyph. Arabic logical codepoints also
    // count as covered when the face carries a presentation form shaping can emit (and the
    // logical glyph alone counts too, per the either-form coverage rule).
    private bool Covers(string family, int codepoint, bool bold, bool italic)
    {
        if (_rangeRestrictions.TryGetValue(family, out IReadOnlyList<UnicodeRange>? ranges))
        {
            bool admitted = false;
            foreach (UnicodeRange range in ranges)
            {
                if (range.Contains(codepoint))
                {
                    admitted = true;
                    break;
                }
            }
            if (!admitted)
                return false;
        }

        if (!_collection.TryGet(family, out TrueTypeFontCollection.StyleFamily? styleFamily) ||
            styleFamily.Resolve(bold, italic) is not { } face)
            return false;

        if (face.HasGlyph(codepoint))
            return true;

        foreach (int form in BidiReorderer.PresentationForms(codepoint))
        {
            if (face.HasGlyph(form))
                return true;
        }
        return false;
    }

    public bool TryGetCachedWordWidth(string stackKey, string fontFamily, float fontSize,
        bool bold, bool italic, ReadOnlySpan<char> word, out float width)
    {
        width = 0f;
        return word.Length >= 4 && _wordWidthCache.TryGetValue(
            (stackKey, fontFamily, fontSize, bold, italic, word.ToString()), out width);
    }

    public void StoreCachedWordWidth(string stackKey, string fontFamily, float fontSize,
        bool bold, bool italic, ReadOnlySpan<char> word, float width)
    {
        if (word.Length >= 4)
            _wordWidthCache[(stackKey, fontFamily, fontSize, bold, italic, word.ToString())] = width;
    }

    public float GetLineHeight(string fontFamily, float fontSize)
        => GetVerticalMetrics(fontFamily, fontSize).LineHeight;

    public float GetAscender(string fontFamily, float fontSize)
        => GetVerticalMetrics(fontFamily, fontSize).Ascender;

    public float GetDescender(string fontFamily, float fontSize)
        => GetVerticalMetrics(fontFamily, fontSize).Descender;

    private VerticalMetrics GetVerticalMetrics(string fontFamily, float fontSize)
    {
        (string, float) key = (fontFamily, fontSize);
        if (_verticalCache.TryGetValue(key, out VerticalMetrics cached))
            return cached;

        VerticalMetrics result;
        if (!_collection.TryGet(fontFamily, out TrueTypeFontCollection.StyleFamily? family) ||
            family.Resolve(bold: false, italic: false) is not { } face)
        {
            result = new VerticalMetrics(fontSize * 1.2f, fontSize * 0.8f, fontSize * 0.2f);
        }
        else
        {
            float scale = fontSize / face.UnitsPerEm;
            result = new VerticalMetrics(
                face.LineHeight * scale,
                face.Ascender * scale,
                Math.Abs((float)face.Descender * scale));
        }

        _verticalCache[key] = result;
        return result;
    }
}
