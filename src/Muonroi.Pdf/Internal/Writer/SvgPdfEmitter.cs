namespace Muonroi.Pdf.Internal.Writer;

/// <summary>
/// Emits crisp native vector PDF content-stream operators for an <see cref="SvgBox"/>
/// directly into the page content stream (zero rasterization, zero third-party deps).
/// </summary>
internal static class SvgPdfEmitter
{
    private const float BezierKappa = 0.55228475f;

    internal static void Emit(
        StringBuilder sb,
        SvgBox svg,
        Rect position,
        float pageHeightPt,
        Func<string?, (float R, float G, float B, float A)> colorParser)
    {
        if (svg.Primitives.Count == 0 || svg.ViewBoxWidth <= 0f || svg.ViewBoxHeight <= 0f)
            return;

        float pdfX = position.X;
        float pdfY = pageHeightPt - position.Y - position.Height;
        float w = position.Width;
        float h = position.Height;
        if (w <= 0f || h <= 0f)
            return;

        float sx = w / svg.ViewBoxWidth;
        float sy = h / svg.ViewBoxHeight;

        // CTM maps SVG (vbX, vbY) [top-left, Y-down] -> PDF (pdfX, pdfY + h) [top-left, Y-up].
        float tx = pdfX - svg.ViewBoxX * sx;
        float ty = pdfY + h + svg.ViewBoxY * sy;

        sb.AppendLine("q");
        // Clip to the SVG viewport rect
        sb.Append(F(pdfX)).Append(' ').Append(F(pdfY)).Append(' ')
          .Append(F(w)).Append(' ').Append(F(h)).AppendLine(" re W n");
        // Apply SVG coordinate transform (with Y-flip)
        sb.Append(F(sx)).Append(" 0 0 ").Append(F(-sy)).Append(' ')
          .Append(F(tx)).Append(' ').Append(F(ty)).AppendLine(" cm");

        foreach (SvgPrimitive prim in svg.Primitives)
        {
            bool hasFill = !string.IsNullOrWhiteSpace(prim.Fill)
                        && !prim.Fill.Equals("none", StringComparison.OrdinalIgnoreCase)
                        && !prim.Fill.Equals("transparent", StringComparison.OrdinalIgnoreCase);
            bool hasStroke = !string.IsNullOrWhiteSpace(prim.Stroke)
                          && !prim.Stroke.Equals("none", StringComparison.OrdinalIgnoreCase)
                          && !prim.Stroke.Equals("transparent", StringComparison.OrdinalIgnoreCase)
                          && prim.StrokeWidth > 0f;

            if (!hasFill && !hasStroke)
                continue;

            sb.AppendLine("q");
            if (hasFill)
            {
                var (r, g, b, _) = colorParser(prim.Fill);
                sb.Append(F(r)).Append(' ').Append(F(g)).Append(' ').Append(F(b)).AppendLine(" rg");
            }
            if (hasStroke)
            {
                var (r, g, b, _) = colorParser(prim.Stroke);
                sb.Append(F(r)).Append(' ').Append(F(g)).Append(' ').Append(F(b)).AppendLine(" RG");
                sb.Append(F(prim.StrokeWidth)).AppendLine(" w");
            }

            switch (prim)
            {
                case SvgRectPrimitive rect:
                    if (rect.Rx > 0f || rect.Ry > 0f)
                        AppendRoundedRect(sb, rect.X, rect.Y, rect.Width, rect.Height, rect.Rx, rect.Ry);
                    else
                        sb.Append(F(rect.X)).Append(' ').Append(F(rect.Y)).Append(' ')
                          .Append(F(rect.Width)).Append(' ').Append(F(rect.Height)).AppendLine(" re");
                    break;

                case SvgCirclePrimitive circle:
                    AppendEllipse(sb, circle.Cx, circle.Cy, circle.R, circle.R);
                    break;

                case SvgEllipsePrimitive ellipse:
                    AppendEllipse(sb, ellipse.Cx, ellipse.Cy, ellipse.Rx, ellipse.Ry);
                    break;

                case SvgLinePrimitive line:
                    sb.Append(F(line.X1)).Append(' ').Append(F(line.Y1)).Append(" m ")
                      .Append(F(line.X2)).Append(' ').Append(F(line.Y2)).AppendLine(" l");
                    break;

                case SvgPolyPrimitive poly:
                    for (int i = 0; i < poly.Points.Count; i++)
                    {
                        var (px, py) = poly.Points[i];
                        sb.Append(F(px)).Append(' ').Append(F(py)).AppendLine(i == 0 ? " m" : " l");
                    }
                    if (poly.Closed) sb.AppendLine("h");
                    break;

                case SvgPathPrimitive path:
                    EmitSvgPath(sb, path.PathData);
                    break;
            }

            sb.AppendLine((hasFill, hasStroke) switch
            {
                (true, true) => "B",
                (true, false) => "f",
                _ => "S"
            });
            sb.AppendLine("Q");
        }

        sb.AppendLine("Q");
    }

    internal static void AppendRoundedRect(StringBuilder sb, float x, float y, float w, float h, float rx, float ry)
    {
        float rX = MathF.Min(rx, w / 2f);
        float rY = MathF.Min(ry, h / 2f);
        float kx = rX * BezierKappa;
        float ky = rY * BezierKappa;

        float x0 = x, x1 = x + rX, x2 = x + w - rX, x3 = x + w;
        float y0 = y, y1 = y + rY, y2 = y + h - rY, y3 = y + h;

        sb.Append(F(x1)).Append(' ').Append(F(y0)).AppendLine(" m");
        sb.Append(F(x2)).Append(' ').Append(F(y0)).AppendLine(" l");
        sb.Append(F(x2 + kx)).Append(' ').Append(F(y0)).Append(' ')
          .Append(F(x3)).Append(' ').Append(F(y1 - ky)).Append(' ')
          .Append(F(x3)).Append(' ').Append(F(y1)).AppendLine(" c");
        sb.Append(F(x3)).Append(' ').Append(F(y2)).AppendLine(" l");
        sb.Append(F(x3)).Append(' ').Append(F(y2 + ky)).Append(' ')
          .Append(F(x2 + kx)).Append(' ').Append(F(y3)).Append(' ')
          .Append(F(x2)).Append(' ').Append(F(y3)).AppendLine(" c");
        sb.Append(F(x1)).Append(' ').Append(F(y3)).AppendLine(" l");
        sb.Append(F(x1 - kx)).Append(' ').Append(F(y3)).Append(' ')
          .Append(F(x0)).Append(' ').Append(F(y2 + ky)).Append(' ')
          .Append(F(x0)).Append(' ').Append(F(y2)).AppendLine(" c");
        sb.Append(F(x0)).Append(' ').Append(F(y1)).AppendLine(" l");
        sb.Append(F(x0)).Append(' ').Append(F(y1 - ky)).Append(' ')
          .Append(F(x1 - kx)).Append(' ').Append(F(y0)).Append(' ')
          .Append(F(x1)).Append(' ').Append(F(y0)).AppendLine(" c");
        sb.AppendLine("h");
    }

    private static void AppendEllipse(StringBuilder sb, float cx, float cy, float rx, float ry)
    {
        float kx = rx * BezierKappa;
        float ky = ry * BezierKappa;

        sb.Append(F(cx + rx)).Append(' ').Append(F(cy)).AppendLine(" m");
        sb.Append(F(cx + rx)).Append(' ').Append(F(cy + ky)).Append(' ')
          .Append(F(cx + kx)).Append(' ').Append(F(cy + ry)).Append(' ')
          .Append(F(cx)).Append(' ').Append(F(cy + ry)).AppendLine(" c");
        sb.Append(F(cx - kx)).Append(' ').Append(F(cy + ry)).Append(' ')
          .Append(F(cx - rx)).Append(' ').Append(F(cy + ky)).Append(' ')
          .Append(F(cx - rx)).Append(' ').Append(F(cy)).AppendLine(" c");
        sb.Append(F(cx - rx)).Append(' ').Append(F(cy - ky)).Append(' ')
          .Append(F(cx - kx)).Append(' ').Append(F(cy - ry)).Append(' ')
          .Append(F(cx)).Append(' ').Append(F(cy - ry)).AppendLine(" c");
        sb.Append(F(cx + kx)).Append(' ').Append(F(cy - ry)).Append(' ')
          .Append(F(cx + rx)).Append(' ').Append(F(cy - ky)).Append(' ')
          .Append(F(cx + rx)).Append(' ').Append(F(cy)).AppendLine(" c");
        sb.AppendLine("h");
    }

    private static void EmitSvgPath(StringBuilder sb, string d)
    {
        int i = 0;
        int len = d.Length;
        char cmd = '\0';
        float curX = 0f, curY = 0f;
        float startX = 0f, startY = 0f;
        float lastCtrlX = 0f, lastCtrlY = 0f;
        char lastCmd = '\0';

        while (i < len)
        {
            SkipPathSep(d, ref i);
            if (i >= len) break;

            if (char.IsLetter(d[i]))
            {
                cmd = d[i++];
                SkipPathSep(d, ref i);
            }

            switch (cmd)
            {
                case 'M':
                case 'm':
                {
                    if (!TryReadFloat(d, ref i, out float x) || !TryReadFloat(d, ref i, out float y)) return;
                    if (cmd == 'm') { x += curX; y += curY; }
                    curX = startX = x;
                    curY = startY = y;
                    sb.Append(F(curX)).Append(' ').Append(F(curY)).AppendLine(" m");
                    lastCmd = cmd;
                    cmd = cmd == 'M' ? 'L' : 'l'; // subsequent coordinate pairs are implicit lineto
                    break;
                }
                case 'L':
                case 'l':
                {
                    if (!TryReadFloat(d, ref i, out float x) || !TryReadFloat(d, ref i, out float y)) return;
                    if (cmd == 'l') { x += curX; y += curY; }
                    curX = x; curY = y;
                    sb.Append(F(curX)).Append(' ').Append(F(curY)).AppendLine(" l");
                    lastCmd = cmd;
                    break;
                }
                case 'H':
                case 'h':
                {
                    if (!TryReadFloat(d, ref i, out float x)) return;
                    curX = cmd == 'h' ? curX + x : x;
                    sb.Append(F(curX)).Append(' ').Append(F(curY)).AppendLine(" l");
                    lastCmd = cmd;
                    break;
                }
                case 'V':
                case 'v':
                {
                    if (!TryReadFloat(d, ref i, out float y)) return;
                    curY = cmd == 'v' ? curY + y : y;
                    sb.Append(F(curX)).Append(' ').Append(F(curY)).AppendLine(" l");
                    lastCmd = cmd;
                    break;
                }
                case 'C':
                case 'c':
                {
                    if (!TryReadFloat(d, ref i, out float x1) || !TryReadFloat(d, ref i, out float y1) ||
                        !TryReadFloat(d, ref i, out float x2) || !TryReadFloat(d, ref i, out float y2) ||
                        !TryReadFloat(d, ref i, out float x)  || !TryReadFloat(d, ref i, out float y)) return;
                    if (cmd == 'c')
                    {
                        x1 += curX; y1 += curY;
                        x2 += curX; y2 += curY;
                        x  += curX; y  += curY;
                    }
                    sb.Append(F(x1)).Append(' ').Append(F(y1)).Append(' ')
                      .Append(F(x2)).Append(' ').Append(F(y2)).Append(' ')
                      .Append(F(x)).Append(' ').Append(F(y)).AppendLine(" c");
                    lastCtrlX = x2; lastCtrlY = y2;
                    curX = x; curY = y;
                    lastCmd = cmd;
                    break;
                }
                case 'S':
                case 's':
                {
                    if (!TryReadFloat(d, ref i, out float x2) || !TryReadFloat(d, ref i, out float y2) ||
                        !TryReadFloat(d, ref i, out float x)  || !TryReadFloat(d, ref i, out float y)) return;
                    float x1 = (lastCmd is 'C' or 'c' or 'S' or 's') ? 2f * curX - lastCtrlX : curX;
                    float y1 = (lastCmd is 'C' or 'c' or 'S' or 's') ? 2f * curY - lastCtrlY : curY;
                    if (cmd == 's')
                    {
                        x2 += curX; y2 += curY;
                        x  += curX; y  += curY;
                    }
                    sb.Append(F(x1)).Append(' ').Append(F(y1)).Append(' ')
                      .Append(F(x2)).Append(' ').Append(F(y2)).Append(' ')
                      .Append(F(x)).Append(' ').Append(F(y)).AppendLine(" c");
                    lastCtrlX = x2; lastCtrlY = y2;
                    curX = x; curY = y;
                    lastCmd = cmd;
                    break;
                }
                case 'Q':
                case 'q':
                {
                    if (!TryReadFloat(d, ref i, out float qx) || !TryReadFloat(d, ref i, out float qy) ||
                        !TryReadFloat(d, ref i, out float x)  || !TryReadFloat(d, ref i, out float y)) return;
                    if (cmd == 'q')
                    {
                        qx += curX; qy += curY;
                        x  += curX; y  += curY;
                    }
                    // Elevate quadratic Bézier to cubic Bézier for PDF `c` operator.
                    float c1x = curX + (2f / 3f) * (qx - curX);
                    float c1y = curY + (2f / 3f) * (qy - curY);
                    float c2x = x + (2f / 3f) * (qx - x);
                    float c2y = y + (2f / 3f) * (qy - y);
                    sb.Append(F(c1x)).Append(' ').Append(F(c1y)).Append(' ')
                      .Append(F(c2x)).Append(' ').Append(F(c2y)).Append(' ')
                      .Append(F(x)).Append(' ').Append(F(y)).AppendLine(" c");
                    lastCtrlX = qx; lastCtrlY = qy;
                    curX = x; curY = y;
                    lastCmd = cmd;
                    break;
                }
                case 'Z':
                case 'z':
                {
                    sb.AppendLine("h");
                    curX = startX; curY = startY;
                    lastCmd = cmd;
                    cmd = '\0';
                    break;
                }
                default:
                    // Unhandled command token: advance safely to prevent infinite loop.
                    i++;
                    break;
            }
        }
    }

    private static void SkipPathSep(string s, ref int i)
    {
        while (i < s.Length && (char.IsWhiteSpace(s[i]) || s[i] == ',')) i++;
    }

    private static bool TryReadFloat(string s, ref int i, out float value)
    {
        SkipPathSep(s, ref i);
        int start = i;
        if (i < s.Length && s[i] is '+' or '-') i++;
        bool hasDot = false;
        while (i < s.Length)
        {
            char c = s[i];
            if (char.IsDigit(c)) { i++; }
            else if (c == '.' && !hasDot) { hasDot = true; i++; }
            else if ((c == 'e' || c == 'E') && i > start)
            {
                i++;
                if (i < s.Length && s[i] is '+' or '-') i++;
            }
            else break;
        }
        if (i == start)
        {
            value = 0f;
            return false;
        }
        return float.TryParse(s.AsSpan(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private static string F(float v) => v.ToString("F4", CultureInfo.InvariantCulture);
}
