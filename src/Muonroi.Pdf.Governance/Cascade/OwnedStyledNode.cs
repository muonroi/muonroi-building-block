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
    private readonly OwnedComputedStyle? _parentResolved;

    // A styled document is scoped to one cascade. Keep its wrappers and resolved
    // styles across validation, resource discovery and each layout pass.
    private IReadOnlyList<IStyledNode>? _children;
    private OwnedComputedStyle? _cachedStyle;

    internal OwnedStyledNode(
        OwnedNode node,
        CascadeResolver resolver,
        OwnedComputedStyle? parentResolved)
    {
        _node = node;
        _resolver = resolver;
        _parentResolved = parentResolved;
    }

    public string LocalName =>
        _node is OwnedElement element ? element.LocalName : "#text";

    public string? TextContent => _node.TextContent;

    public IComputedStyle Style => ComputedStyle;

    private OwnedComputedStyle ComputedStyle => _cachedStyle ??= _node is OwnedElement element
        ? _resolver.ResolveStyle(element, _parentResolved?.Properties)
        : _parentResolved?.TextStyle ?? OwnedComputedStyle.Empty;

    public IReadOnlyList<IStyledNode> Children
    {
        get
        {
            if (_children is not null) return _children;
            if (_node is not OwnedElement el || el.ChildNodes.Count == 0)
                return Array.Empty<IStyledNode>();

            var parent = ComputedStyle;

            var nodes = el.ChildNodes;
            var result = new IStyledNode[nodes.Count];
            for (int i = 0; i < nodes.Count; i++)
                result[i] = new OwnedStyledNode(nodes[i], _resolver, parent);
            return _children = Array.AsReadOnly(result);
        }
    }

    public string? GetAttribute(string name) =>
        (_node as OwnedElement)?.GetAttribute(name);

    public bool IsElement => _node.IsElement;

    public bool IsText => _node.IsText;
}
