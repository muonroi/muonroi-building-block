namespace Muonroi.Pdf.Governance.Dom;

/// <summary>
/// Base class for nodes in the pure-managed owned HTML DOM tree (zero third-party dependencies).
/// </summary>
internal abstract class OwnedNode
{
    internal OwnedElement? ParentElement { get; set; }
    internal OwnedDocument? OwnerDocument { get; set; }
    internal abstract bool IsElement { get; }
    internal abstract bool IsText { get; }
    internal abstract string TextContent { get; }
}

/// <summary>Text node inside the owned HTML DOM.</summary>
internal sealed class OwnedTextNode : OwnedNode
{
    private readonly string _text;

    internal OwnedTextNode(string text) => _text = text;

    internal override bool IsElement => false;
    internal override bool IsText => true;
    internal override string TextContent => _text;
}

/// <summary>Element node inside the owned HTML DOM.</summary>
internal sealed class OwnedElement : OwnedNode
{
    private Dictionary<string, string>? _attributes;
    private readonly List<OwnedNode> _childNodes = new();
    private string[]? _classList;
    private string? _cachedText;

    internal OwnedElement(string localName)
    {
        LocalName = localName.ToLowerInvariant();
    }

    internal string LocalName { get; }
    internal IReadOnlyList<OwnedNode> ChildNodes => _childNodes;
    internal int AttributeCount => _attributes?.Count ?? 0;

    internal override bool IsElement => true;
    internal override bool IsText => false;

    internal string? Id => GetAttribute("id");

    internal string[] ClassList
    {
        get
        {
            if (_classList is not null)
                return _classList;
            string? cls = GetAttribute("class");
            _classList = string.IsNullOrWhiteSpace(cls)
                ? Array.Empty<string>()
                : cls.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return _classList;
        }
    }

    internal override string TextContent
    {
        get
        {
            if (_cachedText is not null)
                return _cachedText;

            if (_childNodes.Count == 0)
                return _cachedText = string.Empty;

            if (_childNodes.Count == 1 && _childNodes[0] is OwnedTextNode singleText)
                return _cachedText = singleText.TextContent;

            var sb = new StringBuilder();
            CollectText(this, sb);
            return _cachedText = sb.ToString();
        }
    }

    internal void SetAttribute(string name, string value)
    {
        _attributes ??= new(StringComparer.OrdinalIgnoreCase);
        _attributes[name] = value;
        if (string.Equals(name, "class", StringComparison.OrdinalIgnoreCase))
            _classList = null;
    }

    internal string? GetAttribute(string name) =>
        _attributes?.GetValueOrDefault(name);

    internal bool HasAttribute(string name) =>
        _attributes?.ContainsKey(name) == true;

    internal IEnumerable<string> AttributeNames =>
        _attributes?.Keys ?? Enumerable.Empty<string>();

    internal void AppendChild(OwnedNode child)
    {
        child.ParentElement = this;
        child.OwnerDocument = OwnerDocument;
        _childNodes.Add(child);
        InvalidateTextCache();
    }

    internal IEnumerable<OwnedElement> ElementChildren
    {
        get
        {
            foreach (OwnedNode n in _childNodes)
            {
                if (n is OwnedElement el)
                    yield return el;
            }
        }
    }

    internal bool Matches(string selector) =>
        OwnedSelectorMatcher.Matches(this, selector);

    internal string GetSelector()
    {
        if (!string.IsNullOrEmpty(Id))
            return $"{LocalName}#{Id}";
        if (ClassList.Length > 0)
            return $"{LocalName}.{string.Join('.', ClassList)}";
        return LocalName;
    }

    private void InvalidateTextCache()
    {
        OwnedElement? cur = this;
        while (cur is not null)
        {
            cur._cachedText = null;
            cur = cur.ParentElement;
        }
    }

    private static void CollectText(OwnedElement el, StringBuilder sb)
    {
        foreach (OwnedNode child in el._childNodes)
        {
            if (child is OwnedTextNode text)
                sb.Append(text.TextContent);
            else if (child is OwnedElement childEl)
                CollectText(childEl, sb);
        }
    }
}

/// <summary>Root document produced by <see cref="OwnedHtmlDocumentParser"/>.</summary>
internal sealed class OwnedDocument
{
    private readonly List<OwnedElement> _allElements;
    private readonly List<OwnedStyleSheet> _styleSheets = new();
    private bool _styleSheetsParsed;

    internal OwnedDocument(
        OwnedElement documentElement,
        OwnedElement head,
        OwnedElement body,
        List<OwnedElement> allElements,
        int maxDepth)
    {
        DocumentElement = documentElement;
        Head = head;
        Body = body;
        _allElements = allElements;
        MaxDepth = maxDepth;
    }

    internal OwnedElement DocumentElement { get; }
    internal OwnedElement Head { get; }
    internal OwnedElement Body { get; }
    internal IReadOnlyList<OwnedElement> AllElements => _allElements;
    internal int MaxDepth { get; }

    internal IReadOnlyList<OwnedStyleSheet> StyleSheets
    {
        get
        {
            if (!_styleSheetsParsed)
            {
                _styleSheetsParsed = true;
                foreach (OwnedElement el in _allElements)
                {
                    if (string.Equals(el.LocalName, "style", StringComparison.OrdinalIgnoreCase))
                    {
                        string css = el.TextContent;
                        if (!string.IsNullOrWhiteSpace(css))
                            _styleSheets.Add(OwnedCssParser.Parse(css));
                    }
                }
            }
            return _styleSheets;
        }
    }

    internal void AppendUserStyleSheet(string css)
    {
        if (string.IsNullOrWhiteSpace(css))
            return;

        // Ensure existing <style> elements are parsed first so user stylesheet appends after them.
        _ = StyleSheets;

        var styleEl = new OwnedElement("style") { OwnerDocument = this };
        styleEl.AppendChild(new OwnedTextNode(css));
        Head.AppendChild(styleEl);
        _allElements.Add(styleEl);
        _styleSheets.Add(OwnedCssParser.Parse(css));
    }

    internal IEnumerable<OwnedElement> GetElementsByTagName(string tagName)
    {
        foreach (OwnedElement el in _allElements)
        {
            if (string.Equals(el.LocalName, tagName, StringComparison.OrdinalIgnoreCase))
                yield return el;
        }
    }

    internal OwnedElement? QuerySelector(string selector)
    {
        foreach (OwnedElement el in _allElements)
        {
            if (OwnedSelectorMatcher.Matches(el, selector))
                return el;
        }
        return null;
    }

    internal List<OwnedElement> QuerySelectorAll(string selector)
    {
        var matches = new List<OwnedElement>();
        foreach (OwnedElement el in _allElements)
        {
            if (OwnedSelectorMatcher.Matches(el, selector))
                matches.Add(el);
        }
        return matches;
    }
}
