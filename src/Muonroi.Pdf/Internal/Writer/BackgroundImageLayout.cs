using Muonroi.Pdf.Internal.Layout;
using Muonroi.Pdf.Internal.Layout.Geometry;

namespace Muonroi.Pdf.Internal.Writer;

/// <summary>
/// Places a CSS background image inside its box (CSS Backgrounds 3 §3.6–3.9):
/// <c>background-size</c> (lengths, percentages, <c>auto</c>, <c>contain</c>, <c>cover</c>),
/// <c>background-position</c> (keywords, lengths, percentages, edge-offset form such as
/// <c>right 8px center</c>) and <c>background-repeat</c>. Coordinates are layout space (y down);
/// the area is the padding box (background-origin initial value).
/// </summary>
internal static class BackgroundImageLayout
{
    // Guard against pathological tiny tiles on a large box (e.g. a 1px pattern over a page).
    private const int MaxTiles = 4096;

    internal static IReadOnlyList<Rect> Tiles(Rect area, float naturalWidth, float naturalHeight,
        string? size, string? position, string? repeat)
    {
        if (area.Width <= 0f || area.Height <= 0f) return Array.Empty<Rect>();

        (float w, float h) = ResolveSize(area, naturalWidth, naturalHeight, size);
        if (w <= 0f || h <= 0f) return Array.Empty<Rect>();

        (float x, float y) = ResolvePosition(area, w, h, position);

        string rep = (repeat ?? "repeat").Trim().ToLowerInvariant();
        bool repeatX = rep is "repeat" or "repeat-x" or "repeat repeat" or "repeat no-repeat";
        bool repeatY = rep is "repeat" or "repeat-y" or "repeat repeat" or "no-repeat repeat";

        // Tiles start at the positioned image and extend in both directions to cover the area.
        float startX = repeatX ? x - MathF.Ceiling((x - area.X) / w) * w : x;
        float startY = repeatY ? y - MathF.Ceiling((y - area.Y) / h) * h : y;
        float endX = repeatX ? area.X + area.Width : x + w;
        float endY = repeatY ? area.Y + area.Height : y + h;

        long columns = repeatX ? (long)MathF.Ceiling((endX - startX - 0.001f) / w) : 1;
        long rows = repeatY ? (long)MathF.Ceiling((endY - startY - 0.001f) / h) : 1;
        if (columns * rows > MaxTiles)
        {
            // A tiny pattern (typically a 1x1 pixel) tiled over a large box: one stretched copy
            // paints the same uniform result without thousands of XObject draws.
            return new[] { area };
        }

        var tiles = new List<Rect>((int)(columns * rows));
        for (long r = 0; r < rows; r++)
            for (long c = 0; c < columns; c++)
                tiles.Add(new Rect(startX + c * w, startY + r * h, w, h));
        return tiles;
    }

    private static (float W, float H) ResolveSize(Rect area, float nw, float nh, string? size)
    {
        string s = (size ?? "auto").Trim().ToLowerInvariant();
        bool hasRatio = nw > 0f && nh > 0f;
        if (s is "cover" or "contain")
        {
            if (!hasRatio) return (area.Width, area.Height);
            float scale = s == "cover"
                ? MathF.Max(area.Width / nw, area.Height / nh)
                : MathF.Min(area.Width / nw, area.Height / nh);
            return (nw * scale, nh * scale);
        }

        string[] parts = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        float? w = Length(parts.Length > 0 ? parts[0] : "auto", area.Width);
        float? h = Length(parts.Length > 1 ? parts[1] : "auto", area.Height);

        return (w, h) switch
        {
            (null, null) => hasRatio ? (nw, nh) : (area.Width, area.Height),
            (null, float hv) => (hasRatio ? hv * nw / nh : area.Width, hv),
            (float wv, null) => (wv, hasRatio ? wv * nh / nw : area.Height),
            (float wv, float hv) => (wv, hv),
        };
    }

    // CSS Backgrounds 3 §3.6: 1–4 value <bg-position>. Each axis resolves to an edge
    // (start/end) plus an offset; a percentage p aligns p% of the image with p% of the area.
    private static (float X, float Y) ResolvePosition(Rect area, float w, float h, string? position)
    {
        string[] t = (position ?? "0% 0%").Trim().ToLowerInvariant()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        float freeX = area.Width - w;
        float freeY = area.Height - h;

        string? xEdge = null, yEdge = null;
        string? xVal = null, yVal = null;

        static bool IsX(string k) => k is "left" or "right";
        static bool IsY(string k) => k is "top" or "bottom";
        static bool IsKeyword(string k) => IsX(k) || IsY(k) || k == "center";

        if (t.Length >= 3)
        {
            // Edge-offset form: "right 8px center", "right 8px bottom 4px", "center top 10%".
            // Each keyword may carry an offset; left/right and top/bottom pick their axis and
            // "center" fills whichever axis is left over.
            var centers = 0;
            for (int i = 0; i < t.Length; i++)
            {
                string k = t[i];
                string? off = i + 1 < t.Length && !IsKeyword(t[i + 1]) ? t[++i] : null;
                if (IsX(k)) { xEdge = k; xVal = off; }
                else if (IsY(k)) { yEdge = k; yVal = off; }
                else if (k == "center") centers++;
            }
            if (centers > 0 && xEdge is null) { xEdge = "center"; centers--; }
            if (centers > 0 && yEdge is null) yEdge = "center";
        }
        else
        {
            string a = t.Length > 0 ? t[0] : "0%";
            string b = t.Length > 1 ? t[1] : "center";
            if (IsY(a) || (IsX(b) && a == "center"))
                (a, b) = (b, a); // "top left" / "center right" → x first
            if (IsKeyword(a)) xEdge = a; else xVal = a;
            if (IsKeyword(b)) yEdge = b; else yVal = b;
        }

        float x = area.X + Axis(xEdge, xVal, freeX, area.Width, "right");
        float y = area.Y + Axis(yEdge, yVal, freeY, area.Height, "bottom");
        return (x, y);
    }

    private static float Axis(string? edge, string? value, float free, float extent, string endEdge)
    {
        if (edge == "center") return free / 2f;
        float offset = 0f;
        if (value is not null)
            offset = value.EndsWith('%') ? Percent(value) * free : Length(value, extent) ?? 0f;
        return edge == endEdge ? free - offset : offset;
    }

    // Null means "auto"; percentages resolve against the given extent.
    private static float? Length(string token, float extent)
    {
        if (token == "auto") return null;
        if (token.EndsWith('%')) return Percent(token) * extent;
        return BoxTreeBuilder.ParseLengthPublic(token);
    }

    private static float Percent(string token) =>
        float.TryParse(token.AsSpan(0, token.Length - 1), NumberStyles.Float, CultureInfo.InvariantCulture, out float p)
            ? p / 100f
            : 0f;
}
