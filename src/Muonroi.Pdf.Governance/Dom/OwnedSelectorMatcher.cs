namespace Muonroi.Pdf.Governance.Dom;

/// <summary>
/// Pure-managed CSS selector parser, matcher, and specificity calculator (zero third-party deps).
/// Supports selector lists, universal (*), tag, #id, .class, attribute selectors
/// ([a], [a=v], [a~=v], [a|=v], [a^=v], [a$=v], [a*=v]), combinators (descendant, >, +, ~),
/// and pseudo-classes (:first-child, :last-child, :only-child, :nth-child, :first-of-type,
/// :last-of-type, :nth-of-type, :empty, :root, :not, :link).
/// </summary>
internal static class OwnedSelectorMatcher
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SelectorList> _cache =
        new(StringComparer.Ordinal);

    internal static bool Matches(OwnedElement element, string selectorText)
    {
        if (string.IsNullOrWhiteSpace(selectorText))
            return false;

        SelectorList parsed = _cache.GetOrAdd(selectorText, ParseSelectorList);
        return parsed.Matches(element);
    }

    internal static int ComputeSpecificity(string singleSelector)
    {
        if (string.IsNullOrWhiteSpace(singleSelector))
            return 0;

        SelectorList parsed = _cache.GetOrAdd(singleSelector, ParseSelectorList);
        int max = 0;
        foreach (ComplexSelector cs in parsed.Selectors)
        {
            if (cs.Specificity > max)
                max = cs.Specificity;
        }
        return max;
    }

    // ── AST ──────────────────────────────────────────────────────────────────

    private sealed class SelectorList(List<ComplexSelector> selectors)
    {
        public List<ComplexSelector> Selectors { get; } = selectors;

        public bool Matches(OwnedElement el)
        {
            for (int i = 0; i < Selectors.Count; i++)
            {
                if (Selectors[i].Matches(el))
                    return true;
            }
            return false;
        }
    }

    private enum Combinator { None, Descendant, Child, AdjacentSibling, GeneralSibling }

    private sealed record ComplexSegment(CompoundSelector Compound, Combinator CombinatorFromLeft);

    private sealed class ComplexSelector
    {
        public List<ComplexSegment> Segments { get; }
        public int Specificity { get; }

        public ComplexSelector(List<ComplexSegment> segments)
        {
            Segments = segments;
            int spec = 0;
            foreach (ComplexSegment seg in segments)
                spec += seg.Compound.Specificity;
            Specificity = spec;
        }

        public bool Matches(OwnedElement el)
        {
            if (Segments.Count == 0) return false;
            return MatchSegment(el, Segments.Count - 1);
        }

        private bool MatchSegment(OwnedElement el, int idx)
        {
            ComplexSegment seg = Segments[idx];
            if (!seg.Compound.Matches(el))
                return false;

            if (idx == 0)
                return true;

            switch (seg.CombinatorFromLeft)
            {
                case Combinator.Child:
                    return el.ParentElement is not null && MatchSegment(el.ParentElement, idx - 1);

                case Combinator.Descendant:
                {
                    OwnedElement? anc = el.ParentElement;
                    while (anc is not null)
                    {
                        if (MatchSegment(anc, idx - 1))
                            return true;
                        anc = anc.ParentElement;
                    }
                    return false;
                }

                case Combinator.AdjacentSibling:
                {
                    OwnedElement? prev = PreviousElementSibling(el);
                    return prev is not null && MatchSegment(prev, idx - 1);
                }

                case Combinator.GeneralSibling:
                {
                    OwnedElement? prev = PreviousElementSibling(el);
                    while (prev is not null)
                    {
                        if (MatchSegment(prev, idx - 1))
                            return true;
                        prev = PreviousElementSibling(prev);
                    }
                    return false;
                }

                default:
                    return false;
            }
        }
    }

    private sealed record AttrMatch(string Name, string? Op, string? Value, bool CaseInsensitive);

    private sealed record PseudoMatch(string Name, string? Arg, SelectorList? NotArg);

    private sealed class CompoundSelector
    {
        public string? Tag { get; set; }
        public bool IsUniversal { get; set; }
        public string? Id { get; set; }
        public List<string>? Classes { get; set; }
        public List<AttrMatch>? Attributes { get; set; }
        public List<PseudoMatch>? Pseudos { get; set; }
        public bool HasUnsupportedPseudoElement { get; set; }

        public int Specificity
        {
            get
            {
                int ids = Id is not null ? 1 : 0;
                int classes = (Classes?.Count ?? 0) + (Attributes?.Count ?? 0);
                int tags = Tag is not null ? 1 : 0;
                if (HasUnsupportedPseudoElement) tags++;
                if (Pseudos is not null)
                {
                    foreach (PseudoMatch p in Pseudos)
                    {
                        if (p.Name == "not" && p.NotArg is not null)
                        {
                            int maxNot = 0;
                            foreach (ComplexSelector cs in p.NotArg.Selectors)
                                if (cs.Specificity > maxNot) maxNot = cs.Specificity;
                            // Unpack specificity from :not(...)
                            ids += maxNot / 10000;
                            classes += (maxNot % 10000) / 100;
                            tags += maxNot % 100;
                        }
                        else
                        {
                            classes++;
                        }
                    }
                }
                return ids * 10000 + classes * 100 + tags;
            }
        }

        public bool Matches(OwnedElement el)
        {
            if (HasUnsupportedPseudoElement)
                return false;

            if (Tag is not null && !string.Equals(el.LocalName, Tag, StringComparison.OrdinalIgnoreCase))
                return false;

            if (Id is not null && !string.Equals(el.Id, Id, StringComparison.Ordinal))
                return false;

            if (Classes is not null)
            {
                string[] elClasses = el.ClassList;
                if (elClasses.Length == 0) return false;
                for (int i = 0; i < Classes.Count; i++)
                {
                    bool found = false;
                    for (int j = 0; j < elClasses.Length; j++)
                    {
                        if (string.Equals(elClasses[j], Classes[i], StringComparison.Ordinal))
                        {
                            found = true;
                            break;
                        }
                    }
                    if (!found) return false;
                }
            }

            if (Attributes is not null)
            {
                for (int i = 0; i < Attributes.Count; i++)
                {
                    if (!MatchesAttr(el, Attributes[i]))
                        return false;
                }
            }

            if (Pseudos is not null)
            {
                for (int i = 0; i < Pseudos.Count; i++)
                {
                    if (!MatchesPseudo(el, Pseudos[i]))
                        return false;
                }
            }

            return true;
        }
    }

    // ── Matching helpers ─────────────────────────────────────────────────────

    private static bool MatchesAttr(OwnedElement el, AttrMatch attr)
    {
        if (!el.HasAttribute(attr.Name))
            return false;

        if (attr.Op is null || attr.Value is null)
            return true;

        string actual = el.GetAttribute(attr.Name) ?? string.Empty;
        StringComparison cmp = attr.CaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        return attr.Op switch
        {
            "="  => string.Equals(actual, attr.Value, cmp),
            "~=" => actual.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                          .Any(w => string.Equals(w, attr.Value, cmp)),
            "|=" => string.Equals(actual, attr.Value, cmp) ||
                    actual.StartsWith(attr.Value + "-", cmp),
            "^=" => attr.Value.Length > 0 && actual.StartsWith(attr.Value, cmp),
            "$=" => attr.Value.Length > 0 && actual.EndsWith(attr.Value, cmp),
            "*=" => attr.Value.Length > 0 && actual.IndexOf(attr.Value, cmp) >= 0,
            _    => false,
        };
    }

    private static bool MatchesPseudo(OwnedElement el, PseudoMatch pseudo)
    {
        switch (pseudo.Name)
        {
            case "root":
                return el.ParentElement is null;
            case "link":
                return el.LocalName == "a" && el.HasAttribute("href");
            case "empty":
                return el.ChildNodes.Count == 0;
            case "first-child":
                return GetElementIndex(el, sameType: false, out _) == 1;
            case "last-child":
            {
                int idx = GetElementIndex(el, sameType: false, out int total);
                return idx > 0 && idx == total;
            }
            case "only-child":
            {
                int idx = GetElementIndex(el, sameType: false, out int total);
                return idx == 1 && total == 1;
            }
            case "first-of-type":
                return GetElementIndex(el, sameType: true, out _) == 1;
            case "last-of-type":
            {
                int idx = GetElementIndex(el, sameType: true, out int total);
                return idx > 0 && idx == total;
            }
            case "nth-child":
            {
                int idx = GetElementIndex(el, sameType: false, out _);
                return idx > 0 && MatchesNth(idx, pseudo.Arg);
            }
            case "nth-last-child":
            {
                int idx = GetElementIndex(el, sameType: false, out int total);
                return idx > 0 && MatchesNth(total - idx + 1, pseudo.Arg);
            }
            case "nth-of-type":
            {
                int idx = GetElementIndex(el, sameType: true, out _);
                return idx > 0 && MatchesNth(idx, pseudo.Arg);
            }
            case "not":
                return pseudo.NotArg is not null && !pseudo.NotArg.Matches(el);
            default:
                return false;
        }
    }

    private static int GetElementIndex(OwnedElement el, bool sameType, out int total)
    {
        OwnedElement? parent = el.ParentElement;
        if (parent is null)
        {
            total = 1;
            return 1;
        }

        int index = 0;
        int found = 0;
        foreach (OwnedNode node in parent.ChildNodes)
        {
            if (node is not OwnedElement sib) continue;
            if (sameType && !string.Equals(sib.LocalName, el.LocalName, StringComparison.OrdinalIgnoreCase))
                continue;
            index++;
            if (ReferenceEquals(sib, el))
                found = index;
        }
        total = index;
        return found;
    }

    private static OwnedElement? PreviousElementSibling(OwnedElement el)
    {
        OwnedElement? parent = el.ParentElement;
        if (parent is null) return null;

        OwnedElement? prev = null;
        foreach (OwnedNode node in parent.ChildNodes)
        {
            if (node is not OwnedElement sib) continue;
            if (ReferenceEquals(sib, el)) return prev;
            prev = sib;
        }
        return null;
    }

    private static bool MatchesNth(int index, string? expr)
    {
        if (string.IsNullOrWhiteSpace(expr)) return false;
        string s = expr.Trim().ToLowerInvariant().Replace(" ", string.Empty);
        if (s == "odd") return (index % 2) == 1;
        if (s == "even") return (index % 2) == 0;

        if (int.TryParse(s, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out int exact))
            return index == exact;

        int nIdx = s.IndexOf('n');
        if (nIdx < 0) return false;

        string aPart = s[..nIdx];
        string bPart = s[(nIdx + 1)..];
        int a = aPart switch
        {
            "" or "+" => 1,
            "-" => -1,
            _ => int.TryParse(aPart, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out int av) ? av : 0
        };
        int b = string.IsNullOrEmpty(bPart) ? 0
            : int.TryParse(bPart, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out int bv) ? bv : 0;

        if (a == 0) return index == b;
        int diff = index - b;
        return (diff % a) == 0 && (diff / a) >= 0;
    }

    // ── Parser ───────────────────────────────────────────────────────────────

    private static SelectorList ParseSelectorList(string text)
    {
        var list = new List<ComplexSelector>();
        foreach (string part in SplitTopLevel(text, ','))
        {
            ComplexSelector? cs = ParseComplex(part.Trim());
            if (cs is not null)
                list.Add(cs);
        }
        return new SelectorList(list);
    }

    private static ComplexSelector? ParseComplex(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var segments = new List<ComplexSegment>();
        int pos = 0;
        int len = text.Length;
        Combinator pendingComb = Combinator.None;

        while (pos < len)
        {
            bool sawSpace = false;
            while (pos < len && char.IsWhiteSpace(text[pos])) { pos++; sawSpace = true; }
            if (pos >= len) break;

            if (segments.Count > 0)
            {
                if (text[pos] == '>') { pendingComb = Combinator.Child; pos++; continue; }
                if (text[pos] == '+') { pendingComb = Combinator.AdjacentSibling; pos++; continue; }
                if (text[pos] == '~') { pendingComb = Combinator.GeneralSibling; pos++; continue; }
                if (pendingComb == Combinator.None && sawSpace)
                    pendingComb = Combinator.Descendant;
            }

            CompoundSelector? comp = ParseCompound(text, ref pos);
            if (comp is null)
                return null;

            segments.Add(new ComplexSegment(comp, pendingComb));
            pendingComb = Combinator.None;
        }

        return segments.Count > 0 ? new ComplexSelector(segments) : null;
    }

    private static CompoundSelector? ParseCompound(string s, ref int pos)
    {
        int startPos = pos;
        int len = s.Length;
        var comp = new CompoundSelector();

        while (pos < len)
        {
            char c = s[pos];
            if (char.IsWhiteSpace(c) || c is '>' or '+' or '~' or ',')
                break;

            if (c == '*')
            {
                comp.IsUniversal = true;
                pos++;
            }
            else if (c == '#')
            {
                pos++;
                comp.Id = ReadIdent(s, ref pos);
            }
            else if (c == '.')
            {
                pos++;
                string cls = ReadIdent(s, ref pos);
                if (!string.IsNullOrEmpty(cls))
                {
                    comp.Classes ??= new List<string>(2);
                    comp.Classes.Add(cls);
                }
            }
            else if (c == '[')
            {
                AttrMatch? am = ParseAttr(s, ref pos);
                if (am is not null)
                {
                    comp.Attributes ??= new List<AttrMatch>(1);
                    comp.Attributes.Add(am);
                }
            }
            else if (c == ':')
            {
                pos++;
                bool isPseudoElement = pos < len && s[pos] == ':';
                if (isPseudoElement) pos++;
                string pname = ReadIdent(s, ref pos).ToLowerInvariant();
                string? arg = null;
                if (pos < len && s[pos] == '(')
                {
                    int close = FindMatchingParen(s, pos);
                    arg = close > pos ? s.Substring(pos + 1, close - pos - 1) : string.Empty;
                    pos = close >= 0 ? close + 1 : len;
                }

                if (isPseudoElement || pname is "before" or "after" or "first-line" or "first-letter")
                {
                    comp.HasUnsupportedPseudoElement = true;
                }
                else if (!string.IsNullOrEmpty(pname))
                {
                    SelectorList? notArg = pname == "not" && arg is not null ? ParseSelectorList(arg) : null;
                    comp.Pseudos ??= new List<PseudoMatch>(1);
                    comp.Pseudos.Add(new PseudoMatch(pname, arg, notArg));
                }
            }
            else if (IsIdentStart(c))
            {
                comp.Tag = ReadIdent(s, ref pos).ToLowerInvariant();
            }
            else
            {
                // Unknown token — abort compound parse cleanly.
                return null;
            }
        }

        return pos > startPos ? comp : null;
    }

    private static AttrMatch? ParseAttr(string s, ref int pos)
    {
        int len = s.Length;
        pos++; // skip '['
        while (pos < len && char.IsWhiteSpace(s[pos])) pos++;
        string name = ReadIdent(s, ref pos);
        while (pos < len && char.IsWhiteSpace(s[pos])) pos++;

        if (pos < len && s[pos] == ']')
        {
            pos++;
            return string.IsNullOrEmpty(name) ? null : new AttrMatch(name, null, null, false);
        }

        string? op = null;
        if (pos < len && s[pos] == '=')
        {
            op = "=";
            pos++;
        }
        else if (pos + 1 < len && s[pos + 1] == '=' && s[pos] is '~' or '|' or '^' or '$' or '*')
        {
            op = s.Substring(pos, 2);
            pos += 2;
        }

        while (pos < len && char.IsWhiteSpace(s[pos])) pos++;

        string value = string.Empty;
        if (pos < len && (s[pos] == '"' || s[pos] == '\''))
        {
            char quote = s[pos++];
            int vStart = pos;
            while (pos < len && s[pos] != quote) pos++;
            value = s.Substring(vStart, pos - vStart);
            if (pos < len && s[pos] == quote) pos++;
        }
        else
        {
            int vStart = pos;
            while (pos < len && !char.IsWhiteSpace(s[pos]) && s[pos] != ']') pos++;
            value = s.Substring(vStart, pos - vStart);
        }

        while (pos < len && char.IsWhiteSpace(s[pos])) pos++;
        bool ci = false;
        if (pos < len && (s[pos] == 'i' || s[pos] == 'I'))
        {
            ci = true;
            pos++;
            while (pos < len && char.IsWhiteSpace(s[pos])) pos++;
        }

        if (pos < len && s[pos] == ']') pos++;
        return string.IsNullOrEmpty(name) ? null : new AttrMatch(name, op, value, ci);
    }

    private static string ReadIdent(string s, ref int pos)
    {
        int start = pos;
        while (pos < s.Length && IsIdentChar(s[pos])) pos++;
        return s.Substring(start, pos - start);
    }

    private static bool IsIdentStart(char c) =>
        char.IsLetter(c) || c is '_' or '-';

    private static bool IsIdentChar(char c) =>
        char.IsLetterOrDigit(c) || c is '-' or '_';

    private static int FindMatchingParen(string s, int open)
    {
        int depth = 0;
        for (int i = open; i < s.Length; i++)
        {
            if (s[i] == '(') depth++;
            else if (s[i] == ')')
            {
                depth--;
                if (depth == 0) return i;
            }
        }
        return -1;
    }

    private static List<string> SplitTopLevel(string text, char sep)
    {
        var result = new List<string>();
        int depth = 0;
        char quote = '\0';
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') { quote = c; continue; }
            if (c is '(' or '[') { depth++; continue; }
            if (c is ')' or ']') { if (depth > 0) depth--; continue; }
            if (c == sep && depth == 0)
            {
                result.Add(text.Substring(start, i - start));
                start = i + 1;
            }
        }
        result.Add(text[start..]);
        return result;
    }
}
