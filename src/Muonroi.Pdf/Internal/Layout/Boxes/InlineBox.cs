namespace Muonroi.Pdf.Internal.Layout.Boxes;

internal sealed class InlineBox : BoxNode
{
    public string? Text { get; set; }

    private static readonly IReadOnlyList<string> SerifStack = ["serif"];
    private IReadOnlyList<string> _fontFamilies = SerifStack;
    private string _fontStackKey = "serif";

    /// <summary>
    /// Ordered CSS <c>font-family</c> stack. Itemization resolves each codepoint to the first
    /// family in this stack (then any registered fallback faces) whose face covers it.
    /// </summary>
    public IReadOnlyList<string> FontFamilies
    {
        get => _fontFamilies;
        set
        {
            _fontFamilies = value is { Count: > 0 } ? value : ["serif"];
            _fontStackKey = string.Join('\u001f', _fontFamilies);
        }
    }

    /// <summary>Cache key identifying the stack (families joined by U+001F).</summary>
    internal string FontStackKey => _fontStackKey;

    /// <summary>First family in the stack; assigning replaces the whole stack with one family.</summary>
    public string FontFamily
    {
        get => _fontFamilies[0];
        set => FontFamilies = value == "serif" ? SerifStack : [value];
    }
    public float FontSize { get; set; } = 12f;
    // Bold and TextTransform are inherited from BoxNode (G18 — block→inline propagation).
    // Do NOT redeclare them here — BoxNode.Bold and BoxNode.TextTransform are the canonical fields.
    public bool Italic { get; set; }
    public string? Color { get; set; }
    public string VerticalAlign { get; set; } = "baseline";

    /// <summary>CSS line-height multiplier. 1.0 = normal.</summary>
    public float LineHeightFactor { get; set; } = 1.0f;

    /// <summary>CSS text-decoration: "underline" | "line-through" | "none" | null.</summary>
    public string? TextDecoration { get; set; }

    /// <summary>Non-null if this inline box is inside an &lt;a&gt; element.</summary>
    public string? LinkHref { get; set; }

    // WhiteSpace and WordBreak are inherited from BoxNode (Phase 12.4b / G29) — declared there so
    // block/cell ancestors can hold the cascaded value and propagate it down to text-node descendants.
}
