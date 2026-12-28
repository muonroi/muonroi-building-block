namespace Muonroi.Pdf.Internal.Font;

/// <summary>
/// Parses a CSS <c>font-family</c> value into its ordered family stack for fallback
/// itemization: <c>"Times New Roman", 'Custom, Sans', serif</c> becomes
/// <c>["Times New Roman", "Custom, Sans", "serif"]</c>. Commas inside quotes do not split,
/// quotes are stripped, unquoted multi-word families collapse to single spaces, and
/// duplicate families (case-insensitive) keep only their first occurrence.
/// </summary>
internal static class FontFamilyStack
{
    internal static IReadOnlyList<string> Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Array.Empty<string>();

        var families = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int start = 0;
        char quote = '\0';
        for (int i = 0; i <= raw.Length; i++)
        {
            if (i < raw.Length)
            {
                char c = raw[i];
                if (quote != '\0')
                {
                    if (c == '\\' && i + 1 < raw.Length) i++;
                    else if (c == quote) quote = '\0';
                    continue;
                }
                if (c is '"' or '\'') { quote = c; continue; }
                if (c != ',') continue;
            }

            string family = Normalize(raw[start..i]);
            if (family.Length > 0 && seen.Add(family))
                families.Add(family);
            start = i + 1;
        }
        return families;
    }

    private static string Normalize(string part)
    {
        string s = part.Trim();
        if (s.Length >= 2 && (s[0] == '"' || s[0] == '\'') && s[^1] == s[0])
            return s[1..^1].Trim(); // quoted names keep inner spacing verbatim
        // Unquoted family names are identifier sequences: "Times   New Roman" is one family
        // whose canonical spelling joins the identifiers with single spaces.
        if (s.IndexOfAny([' ', '\t', '\n', '\r', '\f']) >= 0)
            s = string.Join(' ', s.Split([' ', '\t', '\n', '\r', '\f'],
                StringSplitOptions.RemoveEmptyEntries));
        return s;
    }
}
