namespace Muonroi.Pdf.Internal.Layout.Boxes;

internal sealed class BlockBox : BoxNode
{
    /// <summary>
    /// <c>display:inline-block</c>: a block container laid out as one atomic box inside its
    /// parent's line boxes (CSS 2.1 §9.2.4). Flex/grid items are blockified and clear this flag.
    /// </summary>
    public bool IsInlineBlock { get; set; }

    /// <summary>
    /// Font of an inline-block's own computed style, used to measure the inter-word space
    /// around it on the parent's line (the box itself has no text to take a font from).
    /// </summary>
    public InlineBox? InlineStrut { get; set; }
}
