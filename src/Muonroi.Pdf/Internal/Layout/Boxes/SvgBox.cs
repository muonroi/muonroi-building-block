namespace Muonroi.Pdf.Internal.Layout.Boxes;

/// <summary>Base record for parsed inline SVG vector primitives.</summary>
internal abstract record SvgPrimitive(
    string? Fill,
    string? Stroke,
    float StrokeWidth,
    float Opacity);

internal sealed record SvgRectPrimitive(
    float X, float Y, float Width, float Height, float Rx, float Ry,
    string? Fill, string? Stroke, float StrokeWidth, float Opacity)
    : SvgPrimitive(Fill, Stroke, StrokeWidth, Opacity);

internal sealed record SvgCirclePrimitive(
    float Cx, float Cy, float R,
    string? Fill, string? Stroke, float StrokeWidth, float Opacity)
    : SvgPrimitive(Fill, Stroke, StrokeWidth, Opacity);

internal sealed record SvgEllipsePrimitive(
    float Cx, float Cy, float Rx, float Ry,
    string? Fill, string? Stroke, float StrokeWidth, float Opacity)
    : SvgPrimitive(Fill, Stroke, StrokeWidth, Opacity);

internal sealed record SvgLinePrimitive(
    float X1, float Y1, float X2, float Y2,
    string? Stroke, float StrokeWidth, float Opacity)
    : SvgPrimitive("none", Stroke, StrokeWidth, Opacity);

internal sealed record SvgPolyPrimitive(
    IReadOnlyList<(float X, float Y)> Points, bool Closed,
    string? Fill, string? Stroke, float StrokeWidth, float Opacity)
    : SvgPrimitive(Fill, Stroke, StrokeWidth, Opacity);

internal sealed record SvgPathPrimitive(
    string PathData,
    string? Fill, string? Stroke, float StrokeWidth, float Opacity)
    : SvgPrimitive(Fill, Stroke, StrokeWidth, Opacity);

/// <summary>
/// Layout box representing an inline <c>&lt;svg&gt;</c> element, rendered directly as crisp
/// vector PDF path operators by <c>SvgPdfEmitter</c> (zero rasterization, zero dependencies).
/// </summary>
internal sealed class SvgBox : BoxNode
{
    public float ViewBoxX { get; set; }
    public float ViewBoxY { get; set; }
    public float ViewBoxWidth { get; set; }
    public float ViewBoxHeight { get; set; }
    public float IntrinsicWidthPt { get; set; }
    public float IntrinsicHeightPt { get; set; }

    /// <summary>
    /// Stretch to the containing block content width (height follows the intrinsic ratio).
    /// Set for <c>&lt;mr-barcode&gt;</c> symbols with a symbolic CSS width (e.g. <c>width:100%</c>);
    /// plain inline SVG keeps its intrinsic size.
    /// </summary>
    public bool StretchToContainer { get; set; }
    public List<SvgPrimitive> Primitives { get; } = new();

    internal static SvgBox Parse(IStyledNode svgNode)
    {
        var box = new SvgBox { Source = svgNode };

        float vbX = 0f, vbY = 0f, vbW = 0f, vbH = 0f;
        string? viewBox = svgNode.GetAttribute("viewBox");
        if (!string.IsNullOrWhiteSpace(viewBox))
        {
            float[] nums = ParseNumberList(viewBox);
            if (nums.Length >= 4 && nums[2] > 0f && nums[3] > 0f)
            {
                vbX = nums[0];
                vbY = nums[1];
                vbW = nums[2];
                vbH = nums[3];
            }
        }

        float attrW = ParseSvgLengthPt(svgNode.GetAttribute("width"));
        float attrH = ParseSvgLengthPt(svgNode.GetAttribute("height"));

        if (vbW <= 0f) vbW = attrW > 0f ? attrW / Units.PxToPt : 300f;
        if (vbH <= 0f) vbH = attrH > 0f ? attrH / Units.PxToPt : 150f;

        box.ViewBoxX = vbX;
        box.ViewBoxY = vbY;
        box.ViewBoxWidth = vbW;
        box.ViewBoxHeight = vbH;

        box.IntrinsicWidthPt = attrW > 0f ? attrW : vbW * Units.PxToPt;
        box.IntrinsicHeightPt = attrH > 0f ? attrH : vbH * Units.PxToPt;

        string? rootFill = svgNode.GetAttribute("fill") ?? "black";
        string? rootStroke = svgNode.GetAttribute("stroke");
        float rootStrokeW = ParseFloat(svgNode.GetAttribute("stroke-width"), 1f);

        CollectPrimitives(svgNode, box.Primitives, rootFill, rootStroke, rootStrokeW, 1f);
        return box;
    }

    private static void CollectPrimitives(
        IStyledNode parent,
        List<SvgPrimitive> dest,
        string? inheritedFill,
        string? inheritedStroke,
        float inheritedStrokeW,
        float inheritedOpacity)
    {
        foreach (IStyledNode child in parent.Children)
        {
            if (!child.IsElement) continue;

            string tag = child.LocalName.ToLowerInvariant();
            string? fill = child.GetAttribute("fill") ?? child.Style.GetValue("fill") ?? inheritedFill;
            string? stroke = child.GetAttribute("stroke") ?? child.Style.GetValue("stroke") ?? inheritedStroke;
            float strokeW = ParseFloat(child.GetAttribute("stroke-width") ?? child.Style.GetValue("stroke-width"), inheritedStrokeW);
            float opacity = Math.Clamp(ParseFloat(child.GetAttribute("opacity") ?? child.Style.GetValue("opacity"), 1f), 0f, 1f) * inheritedOpacity;

            switch (tag)
            {
                case "g":
                    CollectPrimitives(child, dest, fill, stroke, strokeW, opacity);
                    break;

                case "rect":
                {
                    float x = ParseFloat(child.GetAttribute("x"), 0f);
                    float y = ParseFloat(child.GetAttribute("y"), 0f);
                    float w = ParseFloat(child.GetAttribute("width"), 0f);
                    float h = ParseFloat(child.GetAttribute("height"), 0f);
                    float rx = ParseFloat(child.GetAttribute("rx"), 0f);
                    float ry = ParseFloat(child.GetAttribute("ry"), rx);
                    if (w > 0f && h > 0f)
                        dest.Add(new SvgRectPrimitive(x, y, w, h, rx, ry, fill, stroke, strokeW, opacity));
                    break;
                }

                case "circle":
                {
                    float cx = ParseFloat(child.GetAttribute("cx"), 0f);
                    float cy = ParseFloat(child.GetAttribute("cy"), 0f);
                    float r = ParseFloat(child.GetAttribute("r"), 0f);
                    if (r > 0f)
                        dest.Add(new SvgCirclePrimitive(cx, cy, r, fill, stroke, strokeW, opacity));
                    break;
                }

                case "ellipse":
                {
                    float cx = ParseFloat(child.GetAttribute("cx"), 0f);
                    float cy = ParseFloat(child.GetAttribute("cy"), 0f);
                    float rx = ParseFloat(child.GetAttribute("rx"), 0f);
                    float ry = ParseFloat(child.GetAttribute("ry"), 0f);
                    if (rx > 0f && ry > 0f)
                        dest.Add(new SvgEllipsePrimitive(cx, cy, rx, ry, fill, stroke, strokeW, opacity));
                    break;
                }

                case "line":
                {
                    float x1 = ParseFloat(child.GetAttribute("x1"), 0f);
                    float y1 = ParseFloat(child.GetAttribute("y1"), 0f);
                    float x2 = ParseFloat(child.GetAttribute("x2"), 0f);
                    float y2 = ParseFloat(child.GetAttribute("y2"), 0f);
                    dest.Add(new SvgLinePrimitive(x1, y1, x2, y2, stroke ?? "black", strokeW, opacity));
                    break;
                }

                case "polyline":
                case "polygon":
                {
                    float[] nums = ParseNumberList(child.GetAttribute("points") ?? string.Empty);
                    var pts = new List<(float X, float Y)>(nums.Length / 2);
                    for (int i = 0; i + 1 < nums.Length; i += 2)
                        pts.Add((nums[i], nums[i + 1]));
                    if (pts.Count >= 2)
                        dest.Add(new SvgPolyPrimitive(pts, tag == "polygon", fill, stroke, strokeW, opacity));
                    break;
                }

                case "path":
                {
                    string? d = child.GetAttribute("d");
                    if (!string.IsNullOrWhiteSpace(d))
                        dest.Add(new SvgPathPrimitive(d, fill, stroke, strokeW, opacity));
                    break;
                }
            }
        }
    }

    private static float ParseSvgLengthPt(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0f;
        string s = raw.Trim().ToLowerInvariant();
        if (s.EndsWith("pt") && float.TryParse(s[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out float pt))
            return pt;
        if (s.EndsWith("mm") && float.TryParse(s[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out float mm))
            return mm * (float)Units.MmToPt;
        if (s.EndsWith("cm") && float.TryParse(s[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out float cm))
            return cm * 10f * (float)Units.MmToPt;
        if (s.EndsWith("px") && float.TryParse(s[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out float px))
            return px * Units.PxToPt;
        if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float bare))
            return bare * Units.PxToPt;
        return 0f;
    }

    private static float ParseFloat(string? raw, float fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        string s = raw.Trim();
        if (s.EndsWith("px", StringComparison.OrdinalIgnoreCase)) s = s[..^2];
        return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : fallback;
    }

    private static float[] ParseNumberList(string s)
    {
        string[] parts = s.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var list = new List<float>(parts.Length);
        foreach (string p in parts)
        {
            if (float.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out float v))
                list.Add(v);
        }
        return list.ToArray();
    }
}
