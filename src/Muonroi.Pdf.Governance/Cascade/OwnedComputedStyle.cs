namespace Muonroi.Pdf.Governance.Cascade;

/// <summary>
/// <see cref="IComputedStyle"/> implementation backed by a pre-resolved
/// <see cref="Dictionary{TKey,TValue}"/> produced by <see cref="CascadeResolver"/>.
/// Mirrors the shape of <c>AngleSharpComputedStyle</c> with no dependency on
/// <c>ICssStyleDeclaration</c> or <c>IWindow.GetComputedStyle</c>.
/// </summary>
internal sealed class OwnedComputedStyle : IComputedStyle
{
    private static readonly OwnedComputedStyle _empty =
        new(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    /// <summary>An empty computed style — every <c>GetValue</c> returns <see langword="null"/>.</summary>
    public static OwnedComputedStyle Empty => _empty;

    // Text children share just the inherited subset, never the parent's box properties.
    private OwnedComputedStyle? _textStyle;
    internal OwnedComputedStyle TextStyle => _textStyle ??= new(CascadeResolver.ResolveTextNode(Properties));

    internal Dictionary<string, string> Properties { get; }

    internal OwnedComputedStyle(Dictionary<string, string> resolved) => Properties = resolved;

    /// <inheritdoc/>
    public string? GetValue(string property) =>
        Properties.TryGetValue(property, out string? v) ? v : null;

    /// <inheritdoc/>
    public bool HasProperty(string property) =>
        Properties.TryGetValue(property, out string? v) && !string.IsNullOrEmpty(v);
}
