namespace Muonroi.Pdf.Governance.Dom;

/// <summary>
/// Pure-managed HTML5-subset tokenizer and tree builder (zero third-party dependencies).
/// Supports standard HTML documents, fragments (auto-wrapped in html/head/body), void and
/// self-closing tags, raw text elements (style/script/title/textarea), HTML5 auto-closing rules
/// (p, li, tr, td, th, thead/tbody/tfoot), inline SVG subtrees, HTML entities, and structural
/// DoS limits (MaxHtmlBytes, MaxElementCount, MaxDomDepth).
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfInputLimitException is the public PDF-contract exception type; consumers catch it directly.")]
internal static class OwnedHtmlDocumentParser
{
    private static readonly HashSet<string> VoidElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input",
        "link", "meta", "param", "source", "track", "wbr",
    };

    private static readonly HashSet<string> RawTextElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "style", "script", "title", "textarea", "xmp",
    };

    private static readonly HashSet<string> HeadOnlyTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "title", "base", "link", "meta",
    };

    private static readonly HashSet<string> PClosingBlockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "address", "article", "aside", "blockquote", "details", "div", "dl",
        "fieldset", "figcaption", "figure", "footer", "form", "h1", "h2", "h3",
        "h4", "h5", "h6", "header", "hr", "li", "main", "nav", "ol", "p",
        "pre", "section", "table", "ul",
    };

    private static readonly HashSet<string> RowGroupTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "thead", "tbody", "tfoot",
    };

    private static readonly HashSet<string> TableCellTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "td", "th",
    };

    internal static OwnedDocument Parse(string html, PdfConfigs.PdfLimits? limits = null)
    {
        limits ??= PdfConfigs.PdfLimits.Defaults;
        long htmlBytes = (long)html.Length * 2;
        if (htmlBytes > limits.MaxHtmlBytes)
        {
            throw new PdfInputLimitException(
                "limit.max-html-bytes",
                "MaxHtmlBytes",
                htmlBytes,
                limits.MaxHtmlBytes);
        }

        int maxElements = limits.MaxElementCount;
        int maxDepthLimit = PdfConfigs.PdfLimits.Defaults.MaxDomDepth;

        var htmlEl = new OwnedElement("html");
        var headEl = new OwnedElement("head");
        var bodyEl = new OwnedElement("body");
        htmlEl.AppendChild(headEl);
        htmlEl.AppendChild(bodyEl);

        var allElements = new List<OwnedElement>(64) { htmlEl, headEl, bodyEl };
        var openStack = new List<OwnedElement>(32) { htmlEl };
        bool inHead = false;
        bool seenBody = false;
        bool seenHtml = false;
        int svgDepth = 0;

        int pos = 0;
        int len = html.Length;

        while (pos < len)
        {
            int lt = html.IndexOf('<', pos);
            if (lt < 0)
            {
                AppendText(html[pos..], openStack, bodyEl, ref seenBody, ref inHead);
                break;
            }

            if (lt > pos)
            {
                AppendText(html.Substring(pos, lt - pos), openStack, bodyEl, ref seenBody, ref inHead);
            }

            // Comment: <!-- ... -->
            if (lt + 3 < len && html[lt + 1] == '!' && html[lt + 2] == '-' && html[lt + 3] == '-')
            {
                int end = html.IndexOf("-->", lt + 4, StringComparison.Ordinal);
                pos = end >= 0 ? end + 3 : len;
                continue;
            }

            // CDATA: <![CDATA[ ... ]]>
            if (lt + 8 < len && string.Compare(html, lt, "<![CDATA[", 0, 9, StringComparison.OrdinalIgnoreCase) == 0)
            {
                int end = html.IndexOf("]]>", lt + 9, StringComparison.Ordinal);
                string cdata = end >= 0 ? html.Substring(lt + 9, end - (lt + 9)) : html[(lt + 9)..];
                AppendTextRaw(cdata, openStack, bodyEl, ref seenBody, ref inHead);
                pos = end >= 0 ? end + 3 : len;
                continue;
            }

            // DOCTYPE or other <! ... > / <? ... ?>
            if (lt + 1 < len && (html[lt + 1] == '!' || html[lt + 1] == '?'))
            {
                int gt = html.IndexOf('>', lt + 2);
                pos = gt >= 0 ? gt + 1 : len;
                continue;
            }

            // HTML treats </br> as a break. Route it through the normal opening
            // tag path so element limits and implicit body handling still apply.
            bool closingBreak = svgDepth == 0 && html.AsSpan(lt).StartsWith("</br>", StringComparison.OrdinalIgnoreCase);

            // Closing tag: </tagName ...>
            if (!closingBreak && lt + 1 < len && html[lt + 1] == '/')
            {
                int nameStart = lt + 2;
                while (nameStart < len && char.IsWhiteSpace(html[nameStart])) nameStart++;
                int nameEnd = nameStart;
                while (nameEnd < len && IsTagNameChar(html[nameEnd])) nameEnd++;
                ReadOnlySpan<char> closeName = html.AsSpan(nameStart, nameEnd - nameStart);
                int gt = html.IndexOf('>', nameEnd);
                pos = gt >= 0 ? gt + 1 : len;

                if (closeName.IsEmpty)
                    continue;

                if (closeName.Equals("head", StringComparison.OrdinalIgnoreCase))
                {
                    inHead = false;
                    PopTo(openStack, "head");
                }
                else if (closeName.Equals("html", StringComparison.OrdinalIgnoreCase)
                         || closeName.Equals("body", StringComparison.OrdinalIgnoreCase))
                {
                    // Keep body open for trailing content per HTML5 spec.
                }
                else
                {
                    if (closeName.Equals("svg", StringComparison.OrdinalIgnoreCase) && svgDepth > 0)
                        svgDepth--;
                    PopTo(openStack, closeName);
                }
                continue;
            }

            // Opening tag: <tagName attrs... [/]>
            if (closingBreak || (lt + 1 < len && IsTagStartChar(html[lt + 1])))
            {
                int p = lt + (closingBreak ? 2 : 1);
                int nameStart = p;
                while (p < len && IsTagNameChar(html[p])) p++;
                string tagName = html.Substring(nameStart, p - nameStart).ToLowerInvariant();

                // Parse attributes until '>' or '/>'
                var attrs = ParseAttributes(html, ref p, out bool selfClosing);
                pos = p;

                // Structural root elements: reuse synthesized html/head/body nodes.
                if (tagName == "html")
                {
                    seenHtml = true;
                    CopyAttributes(attrs, htmlEl);
                    continue;
                }

                if (tagName == "head")
                {
                    CopyAttributes(attrs, headEl);
                    inHead = true;
                    if (!openStack.Contains(headEl))
                        openStack.Add(headEl);
                    continue;
                }

                if (tagName == "body")
                {
                    CopyAttributes(attrs, bodyEl);
                    inHead = false;
                    seenBody = true;
                    PopTo(openStack, "head");
                    if (!openStack.Contains(bodyEl))
                        openStack.Add(bodyEl);
                    continue;
                }

                // Decide target container when we're still between <html> and <body>.
                if (!seenBody)
                {
                    if (HeadOnlyTags.Contains(tagName) || (tagName == "style" && (inHead || !seenHtml || openStack[^1] == htmlEl || openStack[^1] == headEl)))
                    {
                        if (!openStack.Contains(headEl))
                            openStack.Add(headEl);
                    }
                    else
                    {
                        inHead = false;
                        seenBody = true;
                        PopTo(openStack, "head");
                        if (!openStack.Contains(bodyEl))
                            openStack.Add(bodyEl);
                    }
                }

                // HTML5 auto-closing rules (only outside <svg>).
                if (svgDepth == 0)
                {
                    ApplyAutoClosing(tagName, openStack, allElements, maxElements);
                }

                var el = new OwnedElement(tagName);
                CopyAttributes(attrs, el);
                openStack[^1].AppendChild(el);
                allElements.Add(el);

                if (allElements.Count > maxElements)
                {
                    throw new PdfInputLimitException(
                        "limit.max-element-count",
                        "MaxElementCount",
                        allElements.Count,
                        maxElements);
                }

                // Raw text elements (<style>, <script>, <title>, <textarea>):
                // read verbatim until matching </tagName>.
                if (!selfClosing && svgDepth == 0 && RawTextElements.Contains(tagName))
                {
                    string closePattern = "</" + tagName;
                    int rawEnd = FindClosingTag(html, pos, closePattern);
                    if (rawEnd >= 0)
                    {
                        string rawContent = html.Substring(pos, rawEnd - pos);
                        if (rawContent.Length > 0)
                        {
                            string finalText = tagName is "title" or "textarea"
                                ? DecodeEntities(rawContent)
                                : rawContent;
                            el.AppendChild(new OwnedTextNode(finalText));
                        }
                        int closeGt = html.IndexOf('>', rawEnd + closePattern.Length);
                        pos = closeGt >= 0 ? closeGt + 1 : len;
                    }
                    else
                    {
                        string rest = html[pos..];
                        if (rest.Length > 0)
                            el.AppendChild(new OwnedTextNode(rest));
                        pos = len;
                    }
                    continue;
                }

                bool isVoid = (svgDepth == 0 && VoidElements.Contains(tagName)) || selfClosing;
                if (!isVoid)
                {
                    openStack.Add(el);
                    if (tagName == "svg")
                        svgDepth++;
                }
                continue;
            }

            // Stray '<' not starting a tag: treat as literal text.
            AppendText("<", openStack, bodyEl, ref seenBody, ref inHead);
            pos = lt + 1;
        }

        int maxDepth = ComputeMaxDepth(htmlEl);
        if (maxDepth > maxDepthLimit)
        {
            throw new PdfInputLimitException(
                "limit.max-dom-depth",
                "MaxDomDepth",
                maxDepth,
                maxDepthLimit);
        }

        var doc = new OwnedDocument(htmlEl, headEl, bodyEl, allElements, maxDepth);
        AssignOwnerDocument(htmlEl, doc);
        return doc;
    }

    private static void ApplyAutoClosing(
        string incomingTag,
        List<OwnedElement> stack,
        List<OwnedElement> allElements,
        int maxElements)
    {
        // Close open <p> when a block-level tag starts.
        if (PClosingBlockTags.Contains(incomingTag))
        {
            CloseIfInScope(stack, "p", stopAt: ["table", "td", "th", "body"]);
        }

        // <li> closes previous <li> in current <ul>/<ol>.
        if (incomingTag == "li")
        {
            CloseIfInScope(stack, "li", stopAt: ["ul", "ol", "body"]);
        }

        // <dt>/<dd> close previous <dt>/<dd> in current <dl>.
        if (incomingTag is "dt" or "dd")
        {
            CloseIfInScope(stack, "dt", stopAt: ["dl", "body"]);
            CloseIfInScope(stack, "dd", stopAt: ["dl", "body"]);
        }

        // Table rules: <td>/<th> close sibling cell; <tr> closes sibling <tr>;
        // <thead>/<tbody>/<tfoot> close sibling row group.
        if (TableCellTags.Contains(incomingTag))
        {
            CloseIfInScope(stack, "td", stopAt: ["tr", "table", "body"]);
            CloseIfInScope(stack, "th", stopAt: ["tr", "table", "body"]);
        }
        else if (incomingTag == "tr")
        {
            CloseIfInScope(stack, "td", stopAt: ["table", "body"]);
            CloseIfInScope(stack, "th", stopAt: ["table", "body"]);
            CloseIfInScope(stack, "tr", stopAt: ["thead", "tbody", "tfoot", "table", "body"]);

            // HTML5 spec: <tr> directly inside <table> implicitly creates <tbody>.
            if (stack.Count > 0 && stack[^1].LocalName == "table")
            {
                var implicitTbody = new OwnedElement("tbody");
                stack[^1].AppendChild(implicitTbody);
                allElements.Add(implicitTbody);
                stack.Add(implicitTbody);
                if (allElements.Count > maxElements)
                {
                    throw new PdfInputLimitException(
                        "limit.max-element-count", "MaxElementCount", allElements.Count, maxElements);
                }
            }
        }
        else if (RowGroupTags.Contains(incomingTag))
        {
            CloseIfInScope(stack, "td", stopAt: ["table", "body"]);
            CloseIfInScope(stack, "th", stopAt: ["table", "body"]);
            CloseIfInScope(stack, "tr", stopAt: ["table", "body"]);
            CloseIfInScope(stack, "thead", stopAt: ["table", "body"]);
            CloseIfInScope(stack, "tbody", stopAt: ["table", "body"]);
            CloseIfInScope(stack, "tfoot", stopAt: ["table", "body"]);
        }
    }

    private static void CloseIfInScope(List<OwnedElement> stack, string tagToClose, string[] stopAt)
    {
        for (int i = stack.Count - 1; i >= 1; i--)
        {
            string cur = stack[i].LocalName;
            if (cur == tagToClose)
            {
                stack.RemoveRange(i, stack.Count - i);
                return;
            }
            for (int s = 0; s < stopAt.Length; s++)
            {
                if (cur == stopAt[s])
                    return;
            }
        }
    }

    private static void PopTo(List<OwnedElement> stack, ReadOnlySpan<char> tagName)
    {
        for (int i = stack.Count - 1; i >= 1; i--)
        {
            if (tagName.Equals(stack[i].LocalName, StringComparison.OrdinalIgnoreCase))
            {
                stack.RemoveRange(i, stack.Count - i);
                return;
            }
        }
    }

    private static void AppendText(
        string raw,
        List<OwnedElement> openStack,
        OwnedElement bodyEl,
        ref bool seenBody,
        ref bool inHead)
    {
        if (string.IsNullOrEmpty(raw))
            return;

        // Ignore pure whitespace between <html>/<head>/<body> before body starts.
        if (!seenBody)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return;

            inHead = false;
            seenBody = true;
            PopTo(openStack, "head");
            if (!openStack.Contains(bodyEl))
                openStack.Add(bodyEl);
        }

        string decoded = DecodeEntities(raw);
        openStack[^1].AppendChild(new OwnedTextNode(decoded));
    }

    private static void AppendTextRaw(
        string text,
        List<OwnedElement> openStack,
        OwnedElement bodyEl,
        ref bool seenBody,
        ref bool inHead)
    {
        if (string.IsNullOrEmpty(text))
            return;

        if (!seenBody)
        {
            inHead = false;
            seenBody = true;
            PopTo(openStack, "head");
            if (!openStack.Contains(bodyEl))
                openStack.Add(bodyEl);
        }

        openStack[^1].AppendChild(new OwnedTextNode(text));
    }

    private static List<(string Name, string Value)> ParseAttributes(string html, ref int pos, out bool selfClosing)
    {
        selfClosing = false;
        int len = html.Length;
        List<(string, string)>? attrs = null;

        while (pos < len)
        {
            while (pos < len && char.IsWhiteSpace(html[pos])) pos++;
            if (pos >= len) break;

            if (html[pos] == '>')
            {
                pos++;
                break;
            }

            if (html[pos] == '/' && pos + 1 < len && html[pos + 1] == '>')
            {
                selfClosing = true;
                pos += 2;
                break;
            }

            if (html[pos] == '/')
            {
                pos++;
                continue;
            }

            int nameStart = pos;
            while (pos < len && !char.IsWhiteSpace(html[pos]) && html[pos] != '=' && html[pos] != '>' && html[pos] != '/')
                pos++;

            if (pos == nameStart)
            {
                pos++;
                continue;
            }

            string attrName = html.Substring(nameStart, pos - nameStart);
            while (pos < len && char.IsWhiteSpace(html[pos])) pos++;

            string attrValue = string.Empty;
            if (pos < len && html[pos] == '=')
            {
                pos++;
                while (pos < len && char.IsWhiteSpace(html[pos])) pos++;
                if (pos < len && (html[pos] == '"' || html[pos] == '\''))
                {
                    char quote = html[pos++];
                    int valStart = pos;
                    while (pos < len && html[pos] != quote) pos++;
                    attrValue = DecodeEntities(html.Substring(valStart, pos - valStart));
                    if (pos < len && html[pos] == quote) pos++;
                }
                else
                {
                    int valStart = pos;
                    while (pos < len && !char.IsWhiteSpace(html[pos]) && html[pos] != '>') pos++;
                    attrValue = DecodeEntities(html.Substring(valStart, pos - valStart));
                }
            }

            attrs ??= new List<(string, string)>(4);
            attrs.Add((attrName, attrValue));
        }

        return attrs ?? EmptyAttrs;
    }

    private static readonly List<(string, string)> EmptyAttrs = new(0);

    private static void CopyAttributes(List<(string Name, string Value)> attrs, OwnedElement target)
    {
        for (int i = 0; i < attrs.Count; i++)
            target.SetAttribute(attrs[i].Name, attrs[i].Value);
    }

    private static int FindClosingTag(string html, int start, string closePrefix)
    {
        int p = start;
        while (p < html.Length)
        {
            int idx = html.IndexOf(closePrefix, p, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return -1;
            int after = idx + closePrefix.Length;
            if (after >= html.Length || html[after] == '>' || char.IsWhiteSpace(html[after]))
                return idx;
            p = after;
        }
        return -1;
    }

    private static bool IsTagStartChar(char c) =>
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');

    private static bool IsTagNameChar(char c) =>
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
        (c >= '0' && c <= '9') || c is '-' or '_' or ':';

    private static int ComputeMaxDepth(OwnedElement root)
    {
        int maxDepth = 0;
        var stack = new Stack<(OwnedNode node, int depth)>();
        stack.Push((root, 1));
        while (stack.Count > 0)
        {
            var (node, depth) = stack.Pop();
            if (depth > maxDepth) maxDepth = depth;
            if (node is OwnedElement el)
            {
                var children = el.ChildNodes;
                for (int i = 0; i < children.Count; i++)
                    stack.Push((children[i], depth + 1));
            }
        }
        return maxDepth;
    }

    private static void AssignOwnerDocument(OwnedElement root, OwnedDocument doc)
    {
        var stack = new Stack<OwnedNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            OwnedNode n = stack.Pop();
            n.OwnerDocument = doc;
            if (n is OwnedElement el)
            {
                var children = el.ChildNodes;
                for (int i = 0; i < children.Count; i++)
                    stack.Push(children[i]);
            }
        }
    }

    internal static string DecodeEntities(string input)
    {
        int amp = input.IndexOf('&');
        if (amp < 0)
            return input;

        var sb = new StringBuilder(input.Length);
        int pos = 0;
        while (amp >= 0)
        {
            sb.Append(input, pos, amp - pos);
            int semi = input.IndexOf(';', amp + 1);
            if (semi > amp && semi - amp <= 12)
            {
                string entity = input.Substring(amp + 1, semi - amp - 1);
                if (TryDecodeEntity(entity, out string decoded))
                {
                    sb.Append(decoded);
                    pos = semi + 1;
                    amp = input.IndexOf('&', pos);
                    continue;
                }
            }
            sb.Append('&');
            pos = amp + 1;
            amp = input.IndexOf('&', pos);
        }

        if (pos < input.Length)
            sb.Append(input, pos, input.Length - pos);
        return sb.ToString();
    }

    private static bool TryDecodeEntity(string entity, out string decoded)
    {
        if (entity.Length > 1 && entity[0] == '#')
        {
            int codepoint;
            bool ok = (entity[1] == 'x' || entity[1] == 'X')
                ? int.TryParse(entity.AsSpan(2), System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out codepoint)
                : int.TryParse(entity.AsSpan(1), System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out codepoint);

            if (ok && codepoint > 0 && codepoint <= 0x10FFFF && !(codepoint >= 0xD800 && codepoint <= 0xDFFF))
            {
                decoded = char.ConvertFromUtf32(codepoint);
                return true;
            }
            decoded = string.Empty;
            return false;
        }

        if (NamedEntities.TryGetValue(entity, out string? named))
        {
            decoded = named;
            return true;
        }

        decoded = string.Empty;
        return false;
    }

    private static readonly Dictionary<string, string> NamedEntities = new(StringComparer.Ordinal)
    {
        ["amp"] = "&",
        ["lt"] = "<",
        ["gt"] = ">",
        ["quot"] = "\"",
        ["apos"] = "'",
        ["nbsp"] = "\u00A0",
        ["mdash"] = "\u2014",
        ["ndash"] = "\u2013",
        ["hellip"] = "\u2026",
        ["copy"] = "\u00A9",
        ["reg"] = "\u00AE",
        ["trade"] = "\u2122",
        ["bull"] = "\u2022",
        ["middot"] = "\u00B7",
        ["times"] = "\u00D7",
        ["divide"] = "\u00F7",
        ["plusmn"] = "\u00B1",
        ["deg"] = "\u00B0",
        ["euro"] = "\u20AC",
        ["pound"] = "\u00A3",
        ["yen"] = "\u00A5",
        ["cent"] = "\u00A2",
        ["sect"] = "\u00A7",
        ["laquo"] = "\u00AB",
        ["raquo"] = "\u00BB",
        ["lsquo"] = "\u2018",
        ["rsquo"] = "\u2019",
        ["ldquo"] = "\u201C",
        ["rdquo"] = "\u201D",
        ["larr"] = "\u2190",
        ["rarr"] = "\u2192",
        ["uarr"] = "\u2191",
        ["darr"] = "\u2193",
        ["check"] = "\u2713",
        ["zwj"] = "\u200D",
        ["zwnj"] = "\u200C",
    };
}
