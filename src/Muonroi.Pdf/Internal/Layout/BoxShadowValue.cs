namespace Muonroi.Pdf.Internal.Layout;

/// <summary>
/// Parsed CSS <c>box-shadow</c> layer with lengths converted to PDF points (pt).
/// </summary>
internal sealed record BoxShadowLayer(
    float OffsetXPt,
    float OffsetYPt,
    float BlurRadiusPt,
    float SpreadRadiusPt,
    string Color,
    bool Inset);

/// <summary>
/// Parses CSS <c>box-shadow</c> property values into one or more immutable <see cref="BoxShadowLayer"/>
/// records. Handles comma-separated multi-shadows without splitting inside <c>rgb(...)</c> / <c>rgba(...)</c>,
/// optional <c>inset</c>, 2–4 length tokens (<c>px</c>, <c>pt</c>, <c>mm</c>, <c>cm</c>, <c>in</c>, <c>0</c>),
/// and color tokens in any CSS-valid position.
/// </summary>
internal static class BoxShadowParser
{
    private const string DefaultColor = "rgba(0,0,0,0.25)";

    /// <summary>
    /// Parses a CSS <c>box-shadow</c> declaration value into an ordered list of shadow layers.
    /// Returns an empty list for <see langword="null"/>, empty, whitespace, or <c>none</c>.
    /// </summary>
    internal static IReadOnlyList<BoxShadowLayer> Parse(string? cssValue)
    {
        if (string.IsNullOrWhiteSpace(cssValue))
            return Array.Empty<BoxShadowLayer>();

        ReadOnlySpan<char> trimmed = cssValue.AsSpan().Trim();
        if (trimmed.Equals("none", StringComparison.OrdinalIgnoreCase))
            return Array.Empty<BoxShadowLayer>();

        List<string> segments = SplitTopLevelCommas(trimmed);
        if (segments.Count == 0)
            return Array.Empty<BoxShadowLayer>();

        var layers = new List<BoxShadowLayer>(segments.Count);
        foreach (string segment in segments)
        {
            BoxShadowLayer? layer = ParseSingleLayer(segment);
            if (layer is not null)
                layers.Add(layer);
        }

        return layers.Count > 0 ? layers : Array.Empty<BoxShadowLayer>();
    }

    private static List<string> SplitTopLevelCommas(ReadOnlySpan<char> value)
    {
        var result = new List<string>();
        int parenDepth = 0;
        int start = 0;

        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '(')
            {
                parenDepth++;
            }
            else if (c == ')')
            {
                if (parenDepth > 0)
                    parenDepth--;
            }
            else if (c == ',' && parenDepth == 0)
            {
                ReadOnlySpan<char> part = value.Slice(start, i - start).Trim();
                if (!part.IsEmpty)
                    result.Add(part.ToString());
                start = i + 1;
            }
        }

        if (start < value.Length)
        {
            ReadOnlySpan<char> tail = value.Slice(start).Trim();
            if (!tail.IsEmpty)
                result.Add(tail.ToString());
        }

        return result;
    }

    private static List<string> TokenizeLayer(string segment)
    {
        var tokens = new List<string>();
        int parenDepth = 0;
        int tokenStart = -1;

        for (int i = 0; i < segment.Length; i++)
        {
            char c = segment[i];
            if (c == '(')
            {
                if (tokenStart < 0)
                    tokenStart = i;
                parenDepth++;
            }
            else if (c == ')')
            {
                if (parenDepth > 0)
                    parenDepth--;
            }
            else if (char.IsWhiteSpace(c) && parenDepth == 0)
            {
                if (tokenStart >= 0)
                {
                    tokens.Add(segment.Substring(tokenStart, i - tokenStart));
                    tokenStart = -1;
                }
            }
            else if (tokenStart < 0)
            {
                tokenStart = i;
            }
        }

        if (tokenStart >= 0)
            tokens.Add(segment.Substring(tokenStart));

        return tokens;
    }

    private static BoxShadowLayer? ParseSingleLayer(string segment)
    {
        List<string> tokens = TokenizeLayer(segment);
        if (tokens.Count < 2)
            return null;

        bool inset = false;
        string? color = null;
        Span<float> lengths = stackalloc float[4];
        int lengthCount = 0;

        foreach (string token in tokens)
        {
            if (token.Equals("inset", StringComparison.OrdinalIgnoreCase))
            {
                if (inset)
                    return null; // Duplicate inset keyword is invalid CSS.
                inset = true;
            }
            else if (TryParseLengthPt(token.AsSpan(), out float lengthPt))
            {
                if (lengthCount >= 4)
                    return null; // At most 4 lengths allowed in CSS box-shadow.
                lengths[lengthCount++] = lengthPt;
            }
            else
            {
                if (color is not null)
                    return null; // Duplicate or unrecognized extra token.
                color = token;
            }
        }

        if (lengthCount < 2)
            return null;

        float offsetX = lengths[0];
        float offsetY = lengths[1];
        float blur = lengthCount >= 3 ? lengths[2] : 0f;
        float spread = lengthCount >= 4 ? lengths[3] : 0f;

        // Per CSS Backgrounds and Borders Level 3, negative blur-radius is invalid.
        if (blur < 0f)
            return null;

        return new BoxShadowLayer(offsetX, offsetY, blur, spread, color ?? DefaultColor, inset);
    }

    private static bool TryParseLengthPt(ReadOnlySpan<char> token, out float pt)
    {
        pt = 0f;
        if (token.IsEmpty)
            return false;

        // Fast-reject tokens that clearly start a color or keyword (#hex, rgb(...), named color).
        char first = token[0];
        if (first is not (>= '0' and <= '9' or '+' or '-' or '.'))
            return false;

        const NumberStyles numStyle = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;

        if (token.EndsWith("px", StringComparison.OrdinalIgnoreCase))
        {
            if (float.TryParse(token[..^2], numStyle, CultureInfo.InvariantCulture, out float v))
            {
                pt = v * Units.PxToPt;
                return true;
            }
            return false;
        }

        if (token.EndsWith("pt", StringComparison.OrdinalIgnoreCase))
        {
            if (float.TryParse(token[..^2], numStyle, CultureInfo.InvariantCulture, out float v))
            {
                pt = v;
                return true;
            }
            return false;
        }

        if (token.EndsWith("mm", StringComparison.OrdinalIgnoreCase))
        {
            if (float.TryParse(token[..^2], numStyle, CultureInfo.InvariantCulture, out float v))
            {
                pt = v * Units.MmToPt;
                return true;
            }
            return false;
        }

        if (token.EndsWith("cm", StringComparison.OrdinalIgnoreCase))
        {
            if (float.TryParse(token[..^2], numStyle, CultureInfo.InvariantCulture, out float v))
            {
                pt = v * Units.CmToPt;
                return true;
            }
            return false;
        }

        if (token.EndsWith("in", StringComparison.OrdinalIgnoreCase))
        {
            if (float.TryParse(token[..^2], numStyle, CultureInfo.InvariantCulture, out float v))
            {
                pt = v * Units.InToPt;
                return true;
            }
            return false;
        }

        // Unitless zero ("0", "+0", "-0", "0.0") is valid CSS length.
        if (float.TryParse(token, numStyle, CultureInfo.InvariantCulture, out float unitless) && unitless == 0f)
        {
            pt = 0f;
            return true;
        }

        return false;
    }
}
