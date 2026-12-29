// Public only as a cross-package internal contract ([EditorBrowsable(Never)]); not consumer API.
#pragma warning disable CS1591
namespace Muonroi.Pdf.Governance.Dom;

/// <summary>
/// Base class for nodes in the pure-managed owned HTML DOM tree (zero third-party dependencies).
/// </summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public abstract class OwnedNode
{
    public OwnedElement? ParentElement { get; set; }
    public OwnedDocument? OwnerDocument { get; set; }
    public abstract bool IsElement { get; }
    public abstract bool IsText { get; }
    public abstract string TextContent { get; }
}

/// <summary>Text node inside the owned HTML DOM.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed class OwnedTextNode : OwnedNode
{
    private readonly string _text;

    public OwnedTextNode(string text) => _text = text;

    public override bool IsElement => false;
    public override bool IsText => true;
    public override string TextContent => _text;
}

/// <summary>Element node inside the owned HTML DOM.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed class OwnedElement : OwnedNode
{
    private Dictionary<string, string>? _attributes;
    private readonly List<OwnedNode> _childNodes = new();
    private string[]? _classList;
    private string? _cachedText;

    public OwnedElement(string localName)
    {
        LocalName = localName.ToLowerInvariant();
    }

    public string LocalName { get; }
    public IReadOnlyList<OwnedNode> ChildNodes => _childNodes;
    public int AttributeCount => _attributes?.Count ?? 0;

    public override bool IsElement => true;
    public override bool IsText => false;

    public string? Id => GetAttribute("id");

    public string[] ClassList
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

    public override string TextContent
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

    public void SetAttribute(string name, string value)
    {
        _attributes ??= new(StringComparer.OrdinalIgnoreCase);
        _attributes[name] = value;
        if (string.Equals(name, "class", StringComparison.OrdinalIgnoreCase))
            _classList = null;
    }

    public string? GetAttribute(string name) =>
        _attributes?.GetValueOrDefault(name);

    public bool HasAttribute(string name) =>
        _attributes?.ContainsKey(name) == true;

    public IEnumerable<string> AttributeNames =>
        _attributes?.Keys ?? Enumerable.Empty<string>();

    public void AppendChild(OwnedNode child)
    {
        child.ParentElement = this;
        child.OwnerDocument = OwnerDocument;
        _childNodes.Add(child);
        InvalidateTextCache();
    }

    public IEnumerable<OwnedElement> ElementChildren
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

    public bool Matches(string selector) =>
        OwnedSelectorMatcher.Matches(this, selector);

    public string GetSelector()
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
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed class OwnedDocument
{
    private readonly List<OwnedElement> _allElements;
    private readonly List<OwnedStyleSheet> _styleSheets = new();
    private bool _styleSheetsParsed;

    public OwnedDocument(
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

    public OwnedElement DocumentElement { get; }
    public OwnedElement Head { get; }
    public OwnedElement Body { get; }
    public IReadOnlyList<OwnedElement> AllElements => _allElements;
    public int MaxDepth { get; }

    public IReadOnlyList<OwnedStyleSheet> StyleSheets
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

    public void AppendUserStyleSheet(string css)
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

    public IEnumerable<OwnedElement> GetElementsByTagName(string tagName)
    {
        foreach (OwnedElement el in _allElements)
        {
            if (string.Equals(el.LocalName, tagName, StringComparison.OrdinalIgnoreCase))
                yield return el;
        }
    }

    public OwnedElement? QuerySelector(string selector)
    {
        foreach (OwnedElement el in _allElements)
        {
            if (OwnedSelectorMatcher.Matches(el, selector))
                return el;
        }
        return null;
    }

    public List<OwnedElement> QuerySelectorAll(string selector)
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
