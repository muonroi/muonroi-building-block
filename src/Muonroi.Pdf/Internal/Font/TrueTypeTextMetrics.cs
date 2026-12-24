namespace Muonroi.Pdf.Internal.Font;

/// <summary>
/// Pure-managed TrueType text metrics replacing <c>SixLaborsTextMetrics</c> (zero third-party deps).
/// Memoizes per-render character widths and vertical metrics using direct TrueType table reads.
/// </summary>
internal sealed class TrueTypeTextMetrics : ITextMetrics
{
    private readonly TrueTypeFontCollection _collection;
    private readonly Dictionary<(string Family, float Size, bool Bold, bool Italic, char Ch), float> _charWidthCache = new();
    private readonly Dictionary<(string Family, float Size), VerticalMetrics> _verticalCache = new();

    private readonly record struct VerticalMetrics(float LineHeight, float Ascender, float Descender);

    internal TrueTypeTextMetrics(TrueTypeFontCollection collection) => _collection = collection;

    public float GetCharWidth(char c, string fontFamily, float fontSize, bool bold, bool italic)
    {
        (string, float, bool, bool, char) key = (fontFamily, fontSize, bold, italic, c);
        if (_charWidthCache.TryGetValue(key, out float cached))
            return cached;

        float width;
        if (_collection.TryGet(fontFamily, out TrueTypeFontCollection.StyleFamily? family) &&
            family.Resolve(bold, italic) is { } face)
        {
            width = face.GetCharAdvanceWidth(c, fontSize);
        }
        else
        {
            width = fontSize * 0.6f;
        }

        _charWidthCache[key] = width;
        return width;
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
