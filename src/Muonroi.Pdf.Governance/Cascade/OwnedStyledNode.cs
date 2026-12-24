namespace Muonroi.Pdf.Governance.Cascade;

/// <summary>
/// <see cref="IStyledNode"/> implementation that resolves <see cref="Style"/> via
/// <see cref="CascadeResolver"/>, threading the parent's resolved map for inheritance,
/// and caches the resolved style per node.
/// </summary>
internal sealed class OwnedStyledNode : IStyledNode
{
    private readonly OwnedNode _node;
    private readonly CascadeResolver _resolver;
    private readonly IReadOnlyDictionary<string, string>? _parentResolved;

    // A styled document is scoped to one cascade. Keep its wrappers and resolved
    // styles across validation, resource discovery and each layout pass.
    private IReadOnlyList<IStyledNode>? _children;
    private IComputedStyle? _cachedStyle;
    private Dictionary<string, string>? _resolvedMap;

    internal OwnedStyledNode(
        OwnedNode node,
        CascadeResolver resolver,
        IReadOnlyDictionary<string, string>? parentResolved)
    {
        _node = node;
        _resolver = resolver;
        _parentResolved = parentResolved;
    }

    public string LocalName =>
        _node is OwnedElement element ? element.LocalName : "#text";

    public string? TextContent => _node.TextContent;

    public IComputedStyle Style
    {
        get
        {
            if (_cachedStyle is not null)
                return _cachedStyle;

            if (_node is OwnedElement el)
            {
                _resolvedMap = _resolver.Resolve(el, _parentResolved);
                _cachedStyle = new OwnedComputedStyle(_resolvedMap);
            }
            else if (_node.IsText)
            {
                // Text nodes inherit color/font-*/line-height/... from their parent element.
                _cachedStyle = new OwnedComputedStyle(CascadeResolver.ResolveTextNode(_parentResolved));
            }
            else
            {
                _cachedStyle = OwnedComputedStyle.Empty;
            }

            return _cachedStyle;
        }
    }

    public IReadOnlyList<IStyledNode> Children
    {
        get
        {
            if (_children is not null) return _children;
            if (_node is not OwnedElement el || el.ChildNodes.Count == 0)
                return Array.Empty<IStyledNode>();

            _ = Style;

            var result = new List<IStyledNode>(el.ChildNodes.Count);
            foreach (OwnedNode child in el.ChildNodes)
            {
                if (child.IsElement || child.IsText)
                    result.Add(new OwnedStyledNode(child, _resolver, _resolvedMap));
            }
            return _children = result.AsReadOnly();
        }
    }

    public string? GetAttribute(string name) =>
        (_node as OwnedElement)?.GetAttribute(name);

    public bool IsElement => _node.IsElement;

    public bool IsText => _node.IsText;
}
