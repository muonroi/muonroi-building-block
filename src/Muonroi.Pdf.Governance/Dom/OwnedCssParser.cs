// Public only as cross-package internal contract ([EditorBrowsable(Never)]).
#pragma warning disable CS1591
namespace Muonroi.Pdf.Governance.Dom;

/// <summary>Base type for CSS rules parsed by <see cref="OwnedCssParser"/>.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public abstract record OwnedCssRule;

[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record OwnedStyleRule(
    string SelectorText,
    IReadOnlyList<CssDeclaration> Declarations) : OwnedCssRule;

[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record OwnedImportRule(string Href) : OwnedCssRule;

[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record OwnedKeyframesRule(string Name) : OwnedCssRule;

[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record OwnedFontFaceRule(
    string Family,
    string Weight,
    string Style,
    string? Src,
    string? UnicodeRange = null) : OwnedCssRule;

[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record OwnedPageRuleAst(
    IReadOnlyList<CssDeclaration> Declarations,
    IReadOnlyDictionary<string, IReadOnlyList<CssDeclaration>> MarginBoxes) : OwnedCssRule;

[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed class OwnedStyleSheet
{
    public string RawCss { get; }
    public IReadOnlyList<OwnedCssRule> Rules { get; }

    public OwnedStyleSheet(string rawCss, IReadOnlyList<OwnedCssRule> rules)
    {
        RawCss = rawCss;
        Rules = rules;
    }
}

/// <summary>
/// Pure-managed CSS stylesheet &amp; declaration parser (zero third-party dependencies).
/// Preserves all authored CSS3 declarations without dropping properties, handles comments,
/// quoted strings, <c>url(data:...)</c> semicolons, <c>!important</c>, <c>@page</c> + margin boxes,
/// <c>@font-face</c>, <c>@import</c>, <c>@keyframes</c>, and <c>@media</c>.
/// </summary>
internal static class OwnedCssParser
{
    internal static OwnedStyleSheet Parse(string css)
    {
        var rules = new List<OwnedCssRule>();
        if (!string.IsNullOrWhiteSpace(css))
            ParseRules(css, 0, css.Length, rules);
        return new OwnedStyleSheet(css, rules);
    }

    internal static List<CssDeclaration> ParseDeclarations(string block)
    {
        var result = new List<CssDeclaration>();
        if (string.IsNullOrWhiteSpace(block))
            return result;

        int pos = 0;
        int len = block.Length;

        while (pos < len)
        {
            pos = SkipWhitespaceAndComments(block, pos, len);
            if (pos >= len) break;

            // Skip nested @-rules (e.g. @top-left { ... } inside @page).
            if (block[pos] == '@')
            {
                pos = SkipAtRule(block, pos, len);
                continue;
            }

            // Read declaration up to top-level ';' (respecting quotes and parens).
            int declStart = pos;
            int declEnd = FindDeclarationEnd(block, pos, len);
            string rawDecl = StripComments(block.Substring(declStart, declEnd - declStart)).Trim();
            pos = declEnd < len && block[declEnd] == ';' ? declEnd + 1 : declEnd;

            if (rawDecl.Length == 0) continue;

            int colon = rawDecl.IndexOf(':');
            if (colon <= 0) continue;

            string rawProp = rawDecl[..colon].Trim();
            // Custom property names (--*) are case-sensitive per CSS Variables 1;
            // every other property name is ASCII case-insensitive and lowercased.
            string prop = rawProp.StartsWith("--", StringComparison.Ordinal)
                ? rawProp
                : rawProp.ToLowerInvariant();
            string val = rawDecl[(colon + 1)..].Trim();
            if (prop.Length == 0 || val.Length == 0) continue;

            bool important = false;
            if (val.EndsWith("!important", StringComparison.OrdinalIgnoreCase))
            {
                important = true;
                val = val[..^"!important".Length].Trim();
            }
            else
            {
                // Handle "! important" with whitespace between '!' and 'important'
                int bang = val.LastIndexOf('!');
                if (bang >= 0 && val[(bang + 1)..].Trim().Equals("important", StringComparison.OrdinalIgnoreCase))
                {
                    important = true;
                    val = val[..bang].Trim();
                }
            }

            if (val.Length == 0) continue;
            result.Add(new CssDeclaration(prop, val, important));
        }

        return result;
    }

    private static void ParseRules(string css, int start, int end, List<OwnedCssRule> rules)
    {
        int pos = start;
        while (pos < end)
        {
            pos = SkipWhitespaceAndComments(css, pos, end);
            if (pos >= end) break;

            if (css[pos] == '@')
            {
                ParseAtRule(css, ref pos, end, rules);
                continue;
            }

            int selectorStart = pos;
            int openBrace = FindTopLevelChar(css, pos, end, '{');
            if (openBrace < 0) break;

            string selectorText = StripComments(css.Substring(selectorStart, openBrace - selectorStart)).Trim();
            int closeBrace = FindMatchingBrace(css, openBrace, end);
            string body = closeBrace > openBrace
                ? css.Substring(openBrace + 1, closeBrace - openBrace - 1)
                : string.Empty;
            pos = closeBrace >= 0 ? closeBrace + 1 : end;

            if (string.IsNullOrWhiteSpace(selectorText))
                continue;

            List<CssDeclaration> decls = ParseDeclarations(body);
            rules.Add(new OwnedStyleRule(selectorText, decls));
        }
    }

    private static void ParseAtRule(string css, ref int pos, int end, List<OwnedCssRule> rules)
    {
        int atStart = pos + 1;
        int nameEnd = atStart;
        while (nameEnd < end && (char.IsLetterOrDigit(css[nameEnd]) || css[nameEnd] == '-'))
            nameEnd++;
        string atName = css.Substring(atStart, nameEnd - atStart).ToLowerInvariant();

        int semi = FindTopLevelChar(css, nameEnd, end, ';');
        int brace = FindTopLevelChar(css, nameEnd, end, '{');

        // Statement at-rule (ends with ';', e.g. @import, @charset)
        if (brace < 0 || (semi >= 0 && semi < brace))
        {
            string prelude = StripComments(css.Substring(nameEnd, (semi >= 0 ? semi : end) - nameEnd)).Trim();
            pos = semi >= 0 ? semi + 1 : end;

            if (atName == "import")
            {
                string href = ExtractImportHref(prelude);
                if (!string.IsNullOrEmpty(href))
                    rules.Add(new OwnedImportRule(href));
            }
            return;
        }

        // Block at-rule (has { ... })
        string blockPrelude = StripComments(css.Substring(nameEnd, brace - nameEnd)).Trim();
        int closeBrace = FindMatchingBrace(css, brace, end);
        string body = closeBrace > brace
            ? css.Substring(brace + 1, closeBrace - brace - 1)
            : string.Empty;
        pos = closeBrace >= 0 ? closeBrace + 1 : end;

        if (atName is "keyframes" or "-webkit-keyframes" or "-moz-keyframes")
        {
            rules.Add(new OwnedKeyframesRule(blockPrelude));
        }
        else if (atName == "font-face")
        {
            List<CssDeclaration> decls = ParseDeclarations(body);
            string family = string.Empty;
            string weight = "normal";
            string style = "normal";
            string? src = null;
            string? unicodeRange = null;
            foreach (CssDeclaration d in decls)
            {
                if (d.Property == "font-family") family = d.Value.Trim('\'', '"', ' ');
                else if (d.Property == "font-weight") weight = d.Value.Trim();
                else if (d.Property == "font-style") style = d.Value.Trim().ToLowerInvariant();
                else if (d.Property == "src") src = d.Value;
                else if (d.Property == "unicode-range") unicodeRange = d.Value.Trim();
            }
            if (!string.IsNullOrEmpty(family))
                rules.Add(new OwnedFontFaceRule(family, weight, style, src, unicodeRange));
        }
        else if (atName == "page")
        {
            List<CssDeclaration> pageDecls = ParseDeclarations(body);
            var marginBoxes = ParsePageMarginBoxes(body);
            rules.Add(new OwnedPageRuleAst(pageDecls, marginBoxes));
        }
        else if (atName == "media")
        {
            // Include print / all media rules; skip screen-only media queries.
            if (IsPrintApplicableMedia(blockPrelude))
                ParseRules(body, 0, body.Length, rules);
        }
    }

    private static Dictionary<string, IReadOnlyList<CssDeclaration>> ParsePageMarginBoxes(string pageBody)
    {
        var boxes = new Dictionary<string, IReadOnlyList<CssDeclaration>>(StringComparer.OrdinalIgnoreCase);
        int pos = 0;
        int len = pageBody.Length;

        while (pos < len)
        {
            pos = SkipWhitespaceAndComments(pageBody, pos, len);
            if (pos >= len) break;

            if (pageBody[pos] == '@')
            {
                int nameStart = pos;
                int p = pos + 1;
                while (p < len && (char.IsLetterOrDigit(pageBody[p]) || pageBody[p] == '-')) p++;
                string boxName = pageBody.Substring(nameStart, p - nameStart).ToLowerInvariant();
                int brace = FindTopLevelChar(pageBody, p, len, '{');
                if (brace < 0) break;
                int close = FindMatchingBrace(pageBody, brace, len);
                string inner = close > brace
                    ? pageBody.Substring(brace + 1, close - brace - 1)
                    : string.Empty;
                pos = close >= 0 ? close + 1 : len;

                boxes[boxName] = ParseDeclarations(inner);
            }
            else
            {
                int nextEnd = FindDeclarationEnd(pageBody, pos, len);
                pos = nextEnd < len && pageBody[nextEnd] == ';' ? nextEnd + 1 : nextEnd;
                if (pos == nextEnd) pos++;
            }
        }

        return boxes;
    }

    private static bool IsPrintApplicableMedia(string prelude)
    {
        if (string.IsNullOrWhiteSpace(prelude)) return true;
        string lower = prelude.ToLowerInvariant();
        if (lower.Contains("print") || lower.Contains("all")) return true;
        if (lower.Contains("screen")) return false;
        return true;
    }

    private static string ExtractImportHref(string prelude)
    {
        string s = prelude.Trim();
        if (s.StartsWith("url(", StringComparison.OrdinalIgnoreCase))
        {
            int close = s.IndexOf(')');
            if (close > 4)
                s = s.Substring(4, close - 4).Trim();
        }
        return s.Trim('\'', '"', ' ');
    }

    private static int SkipWhitespaceAndComments(string s, int pos, int end)
    {
        while (pos < end)
        {
            while (pos < end && char.IsWhiteSpace(s[pos])) pos++;
            if (pos + 1 < end && s[pos] == '/' && s[pos + 1] == '*')
            {
                int close = s.IndexOf("*/", pos + 2, StringComparison.Ordinal);
                pos = close >= 0 && close + 2 <= end ? close + 2 : end;
                continue;
            }
            break;
        }
        return pos;
    }

    private static int SkipAtRule(string s, int pos, int end)
    {
        int semi = FindTopLevelChar(s, pos, end, ';');
        int brace = FindTopLevelChar(s, pos, end, '{');
        if (brace < 0 || (semi >= 0 && semi < brace))
            return semi >= 0 ? semi + 1 : end;
        int close = FindMatchingBrace(s, brace, end);
        return close >= 0 ? close + 1 : end;
    }

    private static int FindDeclarationEnd(string s, int pos, int end)
    {
        int parenDepth = 0;
        char quote = '\0';
        for (int i = pos; i < end; i++)
        {
            char c = s[i];
            if (quote != '\0')
            {
                if (c == '\\' && i + 1 < end) { i++; continue; }
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') { quote = c; continue; }
            if (c == '/' && i + 1 < end && s[i + 1] == '*')
            {
                int close = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = close >= 0 && close + 1 < end ? close + 1 : end - 1;
                continue;
            }
            if (c == '(') { parenDepth++; continue; }
            if (c == ')') { if (parenDepth > 0) parenDepth--; continue; }
            if (c == ';' && parenDepth == 0) return i;
            if (c == '}' && parenDepth == 0) return i;
        }
        return end;
    }

    private static int FindTopLevelChar(string s, int pos, int end, char target)
    {
        int parenDepth = 0;
        char quote = '\0';
        for (int i = pos; i < end; i++)
        {
            char c = s[i];
            if (quote != '\0')
            {
                if (c == '\\' && i + 1 < end) { i++; continue; }
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') { quote = c; continue; }
            if (c == '/' && i + 1 < end && s[i + 1] == '*')
            {
                int close = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = close >= 0 && close + 1 < end ? close + 1 : end - 1;
                continue;
            }
            if (c == '(') { parenDepth++; continue; }
            if (c == ')') { if (parenDepth > 0) parenDepth--; continue; }
            if (c == target && parenDepth == 0) return i;
        }
        return -1;
    }

    private static int FindMatchingBrace(string s, int openIdx, int end)
    {
        int depth = 0;
        char quote = '\0';
        for (int i = openIdx; i < end; i++)
        {
            char c = s[i];
            if (quote != '\0')
            {
                if (c == '\\' && i + 1 < end) { i++; continue; }
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') { quote = c; continue; }
            if (c == '/' && i + 1 < end && s[i + 1] == '*')
            {
                int close = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = close >= 0 && close + 1 < end ? close + 1 : end - 1;
                continue;
            }
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static string StripComments(string s)
    {
        int start = s.IndexOf("/*", StringComparison.Ordinal);
        if (start < 0) return s;

        var sb = new StringBuilder(s.Length);
        int pos = 0;
        while (start >= 0)
        {
            sb.Append(s, pos, start - pos);
            int end = s.IndexOf("*/", start + 2, StringComparison.Ordinal);
            if (end < 0) return sb.ToString();
            pos = end + 2;
            start = s.IndexOf("/*", pos, StringComparison.Ordinal);
        }
        if (pos < s.Length)
            sb.Append(s, pos, s.Length - pos);
        return sb.ToString();
    }
}
