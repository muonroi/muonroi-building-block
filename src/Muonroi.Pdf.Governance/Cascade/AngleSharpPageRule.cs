namespace Muonroi.Pdf.Governance.Cascade;

internal sealed class AngleSharpPageRule : IPageRule
{
    private AngleSharpPageRule(
        PdfMargins margins,
        string? size,
        string? topLeft,
        string? topCenter,
        string? topRight,
        string? bottomLeft,
        string? bottomCenter,
        string? bottomRight)
    {
        Margins = margins;
        Size = size;
        TopLeftHtml = topLeft;
        TopCenterHtml = topCenter;
        TopRightHtml = topRight;
        BottomLeftHtml = bottomLeft;
        BottomCenterHtml = bottomCenter;
        BottomRightHtml = bottomRight;
    }

    public PdfMargins Margins { get; }
    public string? Size { get; }

    public string? TopLeftHtml { get; }
    public string? TopCenterHtml { get; }
    public string? TopRightHtml { get; }
    public string? BottomLeftHtml { get; }
    public string? BottomCenterHtml { get; }
    public string? BottomRightHtml { get; }

    public bool HasTopMarginBoxes =>
        TopLeftHtml is not null || TopCenterHtml is not null || TopRightHtml is not null;

    public bool HasBottomMarginBoxes =>
        BottomLeftHtml is not null || BottomCenterHtml is not null || BottomRightHtml is not null;

    internal static IPageRule? TryExtract(OwnedDocument document)
    {
        foreach (OwnedStyleSheet sheet in document.StyleSheets)
        {
            foreach (OwnedCssRule rule in sheet.Rules)
            {
                if (rule is not OwnedPageRuleAst pageRule)
                    continue;

                var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (CssDeclaration d in pageRule.Declarations)
                    props[d.Property] = d.Value;

                PdfMargins margins = ParsePageMargins(props);
                string? size = props.TryGetValue("size", out string? sz) && !string.IsNullOrWhiteSpace(sz)
                    ? sz.Trim()
                    : null;

                string? tl = ExtractMarginBoxContent(pageRule.MarginBoxes, "@top-left");
                string? tc = ExtractMarginBoxContent(pageRule.MarginBoxes, "@top-center");
                string? tr = ExtractMarginBoxContent(pageRule.MarginBoxes, "@top-right");
                string? bl = ExtractMarginBoxContent(pageRule.MarginBoxes, "@bottom-left");
                string? bc = ExtractMarginBoxContent(pageRule.MarginBoxes, "@bottom-center");
                string? br = ExtractMarginBoxContent(pageRule.MarginBoxes, "@bottom-right");

                return new AngleSharpPageRule(margins, size, tl, tc, tr, bl, bc, br);
            }
        }
        return null;
    }

    private static string? ExtractMarginBoxContent(
        IReadOnlyDictionary<string, IReadOnlyList<CssDeclaration>> boxes,
        string boxName)
    {
        if (!boxes.TryGetValue(boxName, out IReadOnlyList<CssDeclaration>? decls))
            return null;

        for (int i = decls.Count - 1; i >= 0; i--)
        {
            if (decls[i].Property == "content")
                return ParseContentTokens(decls[i].Value);
        }
        return null;
    }

    private static string? ParseContentTokens(string value)
    {
        var sb = new StringBuilder();
        int i = 0;
        while (i < value.Length)
        {
            char c = value[i];
            if (c == '"' || c == '\'')
            {
                char quote = c;
                i++;
                while (i < value.Length && value[i] != quote)
                {
                    if (value[i] == '\\' && i + 1 < value.Length)
                    {
                        sb.Append(value[i + 1]);
                        i += 2;
                    }
                    else
                    {
                        sb.Append(value[i]);
                        i++;
                    }
                }
                i++;
            }
            else if (MatchAt(value, i, "counter(pages)"))
            {
                sb.Append("counter(pages)");
                i += "counter(pages)".Length;
            }
            else if (MatchAt(value, i, "counter(page)"))
            {
                sb.Append("counter(page)");
                i += "counter(page)".Length;
            }
            else
            {
                i++;
            }
        }

        string result = sb.ToString();
        return string.IsNullOrWhiteSpace(result) ? null : result;
    }

    private static bool MatchAt(string s, int i, string sub) =>
        i + sub.Length <= s.Length
        && string.Compare(s, i, sub, 0, sub.Length, StringComparison.OrdinalIgnoreCase) == 0;

    private static PdfMargins ParsePageMargins(Dictionary<string, string> props)
    {
        if (props.Count == 0)
            return PdfMargins.Default10mm;

        if (props.TryGetValue("margin", out string? shorthand) && !string.IsNullOrEmpty(shorthand))
        {
            PdfMargins baseM = ParseMarginShorthand(shorthand);
            double t = props.TryGetValue("margin-top", out string? mt) ? ParseMm(mt, baseM.TopMm) : baseM.TopMm;
            double r = props.TryGetValue("margin-right", out string? mr) ? ParseMm(mr, baseM.RightMm) : baseM.RightMm;
            double b = props.TryGetValue("margin-bottom", out string? mb) ? ParseMm(mb, baseM.BottomMm) : baseM.BottomMm;
            double l = props.TryGetValue("margin-left", out string? ml) ? ParseMm(ml, baseM.LeftMm) : baseM.LeftMm;
            return new PdfMargins(t, r, b, l);
        }

        double top = ParseMm(props.GetValueOrDefault("margin-top"), 10);
        double right = ParseMm(props.GetValueOrDefault("margin-right"), 10);
        double bottom = ParseMm(props.GetValueOrDefault("margin-bottom"), 10);
        double left = ParseMm(props.GetValueOrDefault("margin-left"), 10);
        return new PdfMargins(top, right, bottom, left);
    }

    private static PdfMargins ParseMarginShorthand(string shorthand)
    {
        string[] parts = shorthand.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            1 => PdfMargins.Uniform(ParseMm(parts[0], 10)),
            2 => new PdfMargins(ParseMm(parts[0], 10), ParseMm(parts[1], 10), ParseMm(parts[0], 10), ParseMm(parts[1], 10)),
            3 => new PdfMargins(ParseMm(parts[0], 10), ParseMm(parts[1], 10), ParseMm(parts[2], 10), ParseMm(parts[1], 10)),
            4 => new PdfMargins(ParseMm(parts[0], 10), ParseMm(parts[1], 10), ParseMm(parts[2], 10), ParseMm(parts[3], 10)),
            _ => PdfMargins.Default10mm
        };
    }

    private static double ParseMm(string? value, double fallback)
    {
        if (string.IsNullOrEmpty(value))
            return fallback;

        string v = value.Trim();
        if (v == "0") return 0;

        if (v.EndsWith("mm", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(v.AsSpan(0, v.Length - 2),
                System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out double mm))
            return mm;

        if (v.EndsWith("cm", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(v.AsSpan(0, v.Length - 2),
                System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out double cm))
            return cm * 10;

        if (v.EndsWith("in", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(v.AsSpan(0, v.Length - 2),
                System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out double inch))
            return inch * 25.4;

        if (v.EndsWith("pt", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(v.AsSpan(0, v.Length - 2),
                System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out double pt))
            return pt * 0.352778;

        if (v.EndsWith("px", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(v.AsSpan(0, v.Length - 2),
                System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out double px))
            return px * 0.264583;

        return fallback;
    }
}
