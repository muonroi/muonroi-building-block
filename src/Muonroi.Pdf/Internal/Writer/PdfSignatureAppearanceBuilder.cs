namespace Muonroi.Pdf.Internal.Writer;

/// <summary>
/// Pure PDF Form XObject builder for visible digital signature widget appearance streams
/// (<c>/AP &lt;&lt; /N {apObjId} 0 R &gt;&gt;</c>). Uses standard PDF Type1 Helvetica / Helvetica-Bold
/// so stamps render reliably in all PDF viewers with zero extra font embedding.
/// </summary>
internal static class PdfSignatureAppearanceBuilder
{
    private const float BezierCircleKappa = 0.55228475f;

    /// <summary>
    /// Builds the raw PDF graphics content stream and opening Form XObject dictionary prefix for
    /// a visible signature stamp. The caller appends <c>/Length {n} &gt;&gt;</c> (and optional
    /// <c>/Filter /FlateDecode</c>) before emitting the <c>stream ... endstream</c> body.
    /// </summary>
    internal static (byte[] ContentStream, string FormDictPrefix) BuildAppearanceStream(
        PdfSignatureAppearance appearance,
        PdfSignatureOptions sigOptions,
        string signerCommonName,
        string signedDateDisplay)
    {
        float width = MathF.Max(60f, appearance.Width);
        float height = MathF.Max(28f, appearance.Height);

        (float accR, float accG, float accB) = ParseHexColor(appearance.AccentColor);
        // Subtle 5% accent tint over white for clean stamp card background.
        float bgR = 0.95f + 0.05f * accR;
        float bgG = 0.95f + 0.05f * accG;
        float bgB = 0.95f + 0.05f * accB;

        var sb = new StringBuilder(1024);
        sb.AppendLine("q");

        // 1. Background card fill + crisp accent border
        sb.Append(Fmt(bgR)).Append(' ').Append(Fmt(bgG)).Append(' ').Append(Fmt(bgB)).AppendLine(" rg");
        sb.Append(Fmt(accR)).Append(' ').Append(Fmt(accG)).Append(' ').Append(Fmt(accB)).AppendLine(" RG");
        sb.AppendLine("1.00 w");
        sb.Append("0.50 0.50 ").Append(Fmt(width - 1f)).Append(' ').Append(Fmt(height - 1f)).AppendLine(" re B");

        // 2. Left vertical accent bar
        float barWidth = MathF.Min(4.5f, width * 0.04f);
        sb.Append(Fmt(accR)).Append(' ').Append(Fmt(accG)).Append(' ').Append(Fmt(accB)).AppendLine(" rg");
        sb.Append("0.50 0.50 ").Append(Fmt(barWidth)).Append(' ').Append(Fmt(height - 1f)).AppendLine(" re f");

        // 3. Vector check-badge circle + white checkmark
        float badgeRadius = Math.Clamp(height * 0.19f, 6.5f, 12f);
        float badgeCx = barWidth + 7f + badgeRadius;
        float badgeCy = height * 0.5f;
        AppendFilledCircle(sb, badgeCx, badgeCy, badgeRadius, accR, accG, accB);
        AppendCheckmark(sb, badgeCx, badgeCy, badgeRadius);

        // 4. Collect text lines
        string title = string.IsNullOrWhiteSpace(appearance.Title)
            ? "Digitally Signed"
            : SanitizeToAscii(appearance.Title);

        var detailLines = new List<string>(4);
        if (appearance.ShowSignerName && !string.IsNullOrWhiteSpace(signerCommonName))
            detailLines.Add("By: " + SanitizeToAscii(signerCommonName));
        if (appearance.ShowReason && !string.IsNullOrWhiteSpace(sigOptions.Reason))
            detailLines.Add("Reason: " + SanitizeToAscii(sigOptions.Reason));
        if (appearance.ShowLocation && !string.IsNullOrWhiteSpace(sigOptions.Location))
            detailLines.Add("Location: " + SanitizeToAscii(sigOptions.Location));
        if (appearance.ShowDate && !string.IsNullOrWhiteSpace(signedDateDisplay))
            detailLines.Add("Date: " + SanitizeToAscii(signedDateDisplay));

        float textLeft = badgeCx + badgeRadius + 7f;
        float textAvailWidth = MathF.Max(20f, width - textLeft - 6f);
        int totalLines = 1 + detailLines.Count;

        // Scale typography smoothly to fit stamp height
        float usableHeight = MathF.Max(16f, height - 10f);
        float lineStep = MathF.Min(11f, usableHeight / MathF.Max(1, totalLines));
        float titleFontSize = Math.Clamp(lineStep * 0.85f, 6.5f, 9.5f);
        float bodyFontSize = Math.Clamp(lineStep * 0.72f, 5.5f, 7.8f);

        float topBaseline = height - 6f - titleFontSize;
        if (totalLines > 1)
        {
            float blockHeight = titleFontSize + (detailLines.Count * lineStep);
            float centeredTop = (height + blockHeight) * 0.5f - titleFontSize;
            topBaseline = MathF.Min(height - 5f - titleFontSize, MathF.Max(topBaseline, centeredTop));
        }

        // Approximate max characters for Helvetica (avg glyph width ~0.52 * fontSize)
        int maxTitleChars = Math.Max(8, (int)(textAvailWidth / (titleFontSize * 0.54f)));
        int maxBodyChars = Math.Max(10, (int)(textAvailWidth / (bodyFontSize * 0.50f)));

        // Draw Title (/F2 Helvetica-Bold, accent color)
        sb.AppendLine("BT");
        sb.Append(Fmt(accR)).Append(' ').Append(Fmt(accG)).Append(' ').Append(Fmt(accB)).AppendLine(" rg");
        sb.Append("/F2 ").Append(Fmt(titleFontSize)).AppendLine(" Tf");
        sb.Append("1 0 0 1 ").Append(Fmt(textLeft)).Append(' ').Append(Fmt(topBaseline)).AppendLine(" Tm");
        sb.Append('(').Append(EscapePdfLiteral(Truncate(title, maxTitleChars))).AppendLine(") Tj");

        // Draw Detail lines (/F1 Helvetica, charcoal)
        if (detailLines.Count > 0)
        {
            sb.AppendLine("0.18 0.20 0.24 rg");
            sb.Append("/F1 ").Append(Fmt(bodyFontSize)).AppendLine(" Tf");
            float y = topBaseline - lineStep;
            foreach (string line in detailLines)
            {
                if (y < 3.5f)
                    break;
                sb.Append("1 0 0 1 ").Append(Fmt(textLeft)).Append(' ').Append(Fmt(y)).AppendLine(" Tm");
                sb.Append('(').Append(EscapePdfLiteral(Truncate(line, maxBodyChars))).AppendLine(") Tj");
                y -= lineStep;
            }
        }

        sb.AppendLine("ET");
        sb.AppendLine("Q");

        byte[] contentStream = Encoding.ASCII.GetBytes(sb.ToString());
        string formDictPrefix =
            $"<< /Type /XObject /Subtype /Form /FormType 1 " +
            $"/BBox [0 0 {Fmt(width)} {Fmt(height)}] " +
            $"/Resources << /Font << " +
            $"/F1 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> " +
            $"/F2 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold >> >> >>";

        return (contentStream, formDictPrefix);
    }

    private static void AppendFilledCircle(StringBuilder sb, float cx, float cy, float r, float cr, float cg, float cb)
    {
        float k = r * BezierCircleKappa;
        sb.Append(Fmt(cr)).Append(' ').Append(Fmt(cg)).Append(' ').Append(Fmt(cb)).AppendLine(" rg");
        sb.Append(Fmt(cx + r)).Append(' ').Append(Fmt(cy)).AppendLine(" m");
        sb.Append(Fmt(cx + r)).Append(' ').Append(Fmt(cy + k)).Append(' ')
          .Append(Fmt(cx + k)).Append(' ').Append(Fmt(cy + r)).Append(' ')
          .Append(Fmt(cx)).Append(' ').Append(Fmt(cy + r)).AppendLine(" c");
        sb.Append(Fmt(cx - k)).Append(' ').Append(Fmt(cy + r)).Append(' ')
          .Append(Fmt(cx - r)).Append(' ').Append(Fmt(cy + k)).Append(' ')
          .Append(Fmt(cx - r)).Append(' ').Append(Fmt(cy)).AppendLine(" c");
        sb.Append(Fmt(cx - r)).Append(' ').Append(Fmt(cy - k)).Append(' ')
          .Append(Fmt(cx - k)).Append(' ').Append(Fmt(cy - r)).Append(' ')
          .Append(Fmt(cx)).Append(' ').Append(Fmt(cy - r)).AppendLine(" c");
        sb.Append(Fmt(cx + k)).Append(' ').Append(Fmt(cy - r)).Append(' ')
          .Append(Fmt(cx + r)).Append(' ').Append(Fmt(cy - k)).Append(' ')
          .Append(Fmt(cx + r)).Append(' ').Append(Fmt(cy)).AppendLine(" c");
        sb.AppendLine("f");
    }

    private static void AppendCheckmark(StringBuilder sb, float cx, float cy, float r)
    {
        float x1 = cx - r * 0.42f;
        float y1 = cy - r * 0.02f;
        float x2 = cx - r * 0.10f;
        float y2 = cy - r * 0.34f;
        float x3 = cx + r * 0.46f;
        float y3 = cy + r * 0.34f;

        sb.AppendLine("1.00 1.00 1.00 RG");
        sb.Append(Fmt(MathF.Max(1.1f, r * 0.16f))).AppendLine(" w 1 J 1 j");
        sb.Append(Fmt(x1)).Append(' ').Append(Fmt(y1)).AppendLine(" m");
        sb.Append(Fmt(x2)).Append(' ').Append(Fmt(y2)).AppendLine(" l");
        sb.Append(Fmt(x3)).Append(' ').Append(Fmt(y3)).AppendLine(" l");
        sb.AppendLine("S");
    }

    private static (float R, float G, float B) ParseHexColor(string? hex)
    {
        const float defaultR = 12f / 255f;
        const float defaultG = 107f / 255f;
        const float defaultB = 107f / 255f;

        if (string.IsNullOrWhiteSpace(hex))
            return (defaultR, defaultG, defaultB);

        ReadOnlySpan<char> span = hex.AsSpan().Trim();
        if (span.Length > 0 && span[0] == '#')
            span = span[1..];

        if (span.Length == 3 &&
            int.TryParse(span[0..1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int r3) &&
            int.TryParse(span[1..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int g3) &&
            int.TryParse(span[2..3], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int b3))
        {
            return ((r3 * 17) / 255f, (g3 * 17) / 255f, (b3 * 17) / 255f);
        }

        if (span.Length == 6 &&
            int.TryParse(span[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int r6) &&
            int.TryParse(span[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int g6) &&
            int.TryParse(span[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int b6))
        {
            return (r6 / 255f, g6 / 255f, b6 / 255f);
        }

        return (defaultR, defaultG, defaultB);
    }

    /// <summary>
    /// Transliterates diacritics (including Vietnamese) to clean printable ASCII for standard Type1 Helvetica.
    /// </summary>
    internal static string SanitizeToAscii(string input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        string decomposed = input.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (char c in decomposed)
        {
            UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat == UnicodeCategory.NonSpacingMark)
                continue;

            char mapped = c switch
            {
                '\u0110' => 'D', // Đ
                '\u0111' => 'd', // đ
                '\u2013' or '\u2014' => '-', // en/em dash
                '\u2018' or '\u2019' => '\'',
                '\u201C' or '\u201D' => '"',
                '\u00A0' => ' ',
                _ => c
            };

            if (mapped >= 0x20 && mapped <= 0x7E)
                sb.Append(mapped);
            else if (mapped == '\r' || mapped == '\n' || mapped == '\t')
                sb.Append(' ');
        }

        return sb.ToString().Trim();
    }

    private static string Truncate(string text, int maxChars)
    {
        if (text.Length <= maxChars)
            return text;
        return maxChars <= 3 ? text[..maxChars] : text[..(maxChars - 3)] + "...";
    }

    private static string EscapePdfLiteral(string text)
    {
        var sb = new StringBuilder(text.Length + 4);
        foreach (char c in text)
        {
            if (c == '\\' || c == '(' || c == ')')
                sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static string Fmt(float value) => value.ToString("F2", CultureInfo.InvariantCulture);
}
