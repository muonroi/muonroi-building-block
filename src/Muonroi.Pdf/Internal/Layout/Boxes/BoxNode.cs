namespace Muonroi.Pdf.Internal.Layout.Boxes;

internal abstract class BoxNode
{
    public string Display { get; set; } = "block";

    /// <summary>
    /// True for boxes that take part in their parent's inline formatting context: text and
    /// inline elements, forced line breaks and atomic inline-blocks (CSS 2.1 §9.2.2).
    /// </summary>
    public bool IsInlineLevel => this is InlineBox or LineBreakBox or BlockBox { IsInlineBlock: true };

    /// <summary>
    /// True when no source whitespace separates this inline-level box from the previous one
    /// (<c>&lt;b&gt;A&lt;/b&gt;,</c>): the inline layout puts no space between them and does not
    /// break the line there (CSS 2.1 §16.6.1). Set only by the box-tree builder, which sees the
    /// source text; boxes made elsewhere keep the default word spacing.
    /// </summary>
    public bool GlueBefore { get; set; }
    public string? PageBreakBefore { get; set; }
    public string? PageBreakAfter { get; set; }
    public string? PageBreakInside { get; set; }

    /// <summary>CSS box-sizing: true for border-box (specified width/height/min/max include
    /// padding and border), false for the initial content-box.</summary>
    public bool IsBorderBox { get; set; }

    /// <summary>CSS visibility (inherited): "visible" | "hidden" | "collapse" | null.
    /// Hidden/collapse boxes keep their layout space but do not paint; a descendant that
    /// re-declares visibility:visible paints again.</summary>
    public string? Visibility { get; set; }

    public float HorizontalExtras => PaddingLeft + PaddingRight + BorderLeft + BorderRight;
    public float VerticalExtras => PaddingTop + PaddingBottom + BorderTop + BorderBottom;

    /// <summary>Convert a specified width (author width/min/max-width) to content width.</summary>
    public float SpecifiedWidthToContent(float specified) =>
        IsBorderBox ? MathF.Max(0f, specified - HorizontalExtras) : specified;

    /// <summary>Convert a specified height (author height/min/max-height) to content height.</summary>
    public float SpecifiedHeightToContent(float specified) =>
        IsBorderBox ? MathF.Max(0f, specified - VerticalExtras) : specified;

    /// <summary>CSS aspect-ratio (width/height), 0 = auto/none.</summary>
    public float AspectRatio { get; set; }

    public float Width { get; set; } = -1f;
    public string? WidthRaw { get; set; }
    public float Height { get; set; } = -1f;

    /// <summary>
    /// Symbolic lengths that need a layout percentage base: a plain % or a
    /// calc()/min()/max()/clamp() containing %. Null when the float value is
    /// already final. Resolved by the layout engines against the containing
    /// block (width for width/min/max-width and margin/padding, height for
    /// height/min/max-height).
    /// </summary>
    public string? HeightRaw { get; set; }
    public string? MinHeightRaw { get; set; }
    public string? MaxHeightRaw { get; set; }
    public string? MaxWidthRaw { get; set; }
    public string? MinWidthRaw { get; set; }
    public string? MarginTopRaw { get; set; }
    public string? MarginRightRaw { get; set; }
    public string? MarginBottomRaw { get; set; }
    public string? MarginLeftRaw { get; set; }
    public string? PaddingTopRaw { get; set; }
    public string? PaddingRightRaw { get; set; }
    public string? PaddingBottomRaw { get; set; }
    public string? PaddingLeftRaw { get; set; }

    /// <summary>Element font size in px, the em base for symbolic calc() at layout.</summary>
    public float FontSizePx { get; set; } = 16f;

    /// <summary>CSS max-width in points. -1f = not set (no upper clamp).</summary>
    public float MaxWidth { get; set; } = -1f;

    /// <summary>CSS min-width in points. -1f = not set (no lower clamp).</summary>
    public float MinWidth { get; set; } = -1f;

    /// <summary>CSS min-height in points. -1f = not set (no lower clamp).</summary>
    public float MinHeight { get; set; } = -1f;

    /// <summary>CSS max-height in points. -1f = not set (no upper clamp).</summary>
    public float MaxHeight { get; set; } = -1f;

    public float MarginTop { get; set; }
    public float MarginRight { get; set; }
    public float MarginBottom { get; set; }
    public float MarginLeft { get; set; }

    /// <summary>CSS <c>margin-left: auto</c> (CSS 2.1 §10.3.3: absorbs the free space of a fixed-width block).</summary>
    public bool MarginLeftAuto { get; set; }

    /// <summary>CSS <c>margin-right: auto</c> (CSS 2.1 §10.3.3).</summary>
    public bool MarginRightAuto { get; set; }

    public float PaddingTop { get; set; }
    public float PaddingRight { get; set; }
    public float PaddingBottom { get; set; }
    public float PaddingLeft { get; set; }

    public float BorderTop { get; set; }
    public float BorderRight { get; set; }
    public float BorderBottom { get; set; }
    public float BorderLeft { get; set; }

    public IStyledNode? Source { get; set; }

    /// <summary>CSS text-align (inherited). Null = left (default).</summary>
    public string? TextAlign { get; set; }

    /// <summary>CSS float: "left" | "right" | null (null = not floated).</summary>
    public string? FloatValue { get => _optional?.FloatValue; set => Optional.FloatValue = value; }

    /// <summary>CSS clear: "left" | "right" | "both" | null.</summary>
    public string? ClearValue { get => _optional?.ClearValue; set => Optional.ClearValue = value; }

    /// <summary>CSS background-color value (e.g. "#CCCCCC"). Null = transparent.</summary>
    public string? BackgroundColor { get; set; }

    /// <summary>Data URI extracted from CSS background-image: url(data:...). Null = no background image.</summary>
    public string? BackgroundImageSrc { get => _optional?.BackgroundImageSrc; set => Optional.BackgroundImageSrc = value; }

    /// <summary>Intrinsic size (pt) of the decoded background image; 0 when unknown.</summary>
    public float BackgroundImageNaturalWidth { get => _optional?.BackgroundImageNaturalWidth ?? 0f; set => Optional.BackgroundImageNaturalWidth = value; }

    /// <summary>Intrinsic size (pt) of the decoded background image; 0 when unknown.</summary>
    public float BackgroundImageNaturalHeight { get => _optional?.BackgroundImageNaturalHeight ?? 0f; set => Optional.BackgroundImageNaturalHeight = value; }

    /// <summary>Parsed CSS linear-gradient background (Phase 14). Null = no gradient.</summary>
    public LinearGradient? BackgroundGradient { get => _optional?.BackgroundGradient; set => Optional.BackgroundGradient = value; }

    /// <summary>Parsed CSS radial-gradient background (Phase 15). Null = no radial gradient.</summary>
    public RadialGradient? BackgroundRadialGradient { get => _optional?.BackgroundRadialGradient; set => Optional.BackgroundRadialGradient = value; }

    /// <summary>
    /// True when this box is the origin element that set a <c>transform:</c> value (Phase 15).
    /// Only the origin block carries <c>true</c>; descendants share the <see cref="TransformGroup"/>
    /// but have <c>HasTransform = false</c>. Replaces the Phase 14 <c>RotationDegrees != 0f</c>
    /// sentinel used by the writer to identify the pivot-defining element.
    /// </summary>
    public bool HasTransform { get; set; }

    /// <summary>Shared affine transform context (Phase 15) for a transformed block and its descendants. Null = none.</summary>
    public TransformGroup? TransformGroup { get => _optional?.TransformGroup; set => Optional.TransformGroup = value; }

    /// <summary>CSS position: "absolute" | "relative" | null (null = static).</summary>
    public string? Position { get => _optional?.Position; set => Optional.Position = value; }

    /// <summary>
    /// CSS overflow value: "hidden" | "scroll" | "auto" | null (null = visible/default).
    /// Used by BlockLayoutEngine to determine whether this box establishes a containing block
    /// for absolutely-positioned descendants (CSS 2.1 §10.1 + pragmatic overflow:hidden convention).
    /// </summary>
    public string? Overflow { get => _optional?.Overflow; set => Optional.Overflow = value; }

    /// <summary>Raw CSS 'top' value for percentage resolution at layout time.</summary>
    public string? TopRaw { get => _optional?.TopRaw; set => Optional.TopRaw = value; }
    /// <summary>Raw CSS 'left' value for percentage resolution at layout time.</summary>
    public string? LeftRaw { get => _optional?.LeftRaw; set => Optional.LeftRaw = value; }
    /// <summary>Raw CSS 'right' value for percentage resolution at layout time.</summary>
    public string? RightRaw { get => _optional?.RightRaw; set => Optional.RightRaw = value; }
    /// <summary>Raw CSS 'bottom' value for percentage resolution at layout time.</summary>
    public string? BottomRaw { get => _optional?.BottomRaw; set => Optional.BottomRaw = value; }

    // Flex-ITEM properties (CSS flexbox). Resolved on EVERY box so a child of any type can be a
    // flex item. All nullable: null = the CSS initial value, and an unset value means zero
    // behavioural change for non-flex layouts (these are untouched outside a flex container).
    // Consumed by FlexLayoutEngine (Plan 03).

    /// <summary>CSS <c>flex-grow</c>. Null = CSS initial value 0. Consumed by FlexLayoutEngine (Plan 03); untouched for non-flex layouts.</summary>
    public float? FlexGrow { get => _optional?.FlexGrow; set => Optional.FlexGrow = value; }

    /// <summary>CSS <c>flex-shrink</c>. Null = CSS initial value 1. Consumed by FlexLayoutEngine (Plan 03); untouched for non-flex layouts.</summary>
    public float? FlexShrink { get => _optional?.FlexShrink; set => Optional.FlexShrink = value; }

    /// <summary>
    /// Raw CSS <c>flex-basis</c> token (<c>auto</c> | length | <c>content</c> | null). Resolved at
    /// layout time against the main axis, like <see cref="WidthRaw"/>. Null = CSS initial value
    /// <c>auto</c>. Consumed by FlexLayoutEngine (Plan 03); untouched for non-flex layouts.
    /// </summary>
    public string? FlexBasisRaw { get => _optional?.FlexBasisRaw; set => Optional.FlexBasisRaw = value; }

    /// <summary>CSS <c>order</c>. Null = CSS initial value 0. Consumed by FlexLayoutEngine (Plan 03); untouched for non-flex layouts.</summary>
    public int? Order { get => _optional?.Order; set => Optional.Order = value; }

    /// <summary>
    /// CSS <c>align-self</c>. Null = CSS initial value <c>auto</c> (inherit the container
    /// <see cref="FlexContainerBox.AlignItems"/>). Consumed by FlexLayoutEngine (Plan 03);
    /// untouched for non-flex layouts.
    /// </summary>
    public string? AlignSelf { get => _optional?.AlignSelf; set => Optional.AlignSelf = value; }

    // Grid-ITEM properties (CSS Grid). Resolved on EVERY box so a child of any type can be a grid
    // item. All nullable: null = the CSS initial value, leaving zero behavioural change for non-grid
    // layouts (untouched outside a grid container). Consumed by GridLayoutEngine (Plan 03).
    // align-self is REUSED from the Phase-18 flex-item props above (line ~114).

    /// <summary>
    /// Raw CSS <c>grid-column</c> token (e.g. <c>"2"</c>, <c>"1 / 3"</c>, <c>"span 2"</c>). Null = CSS
    /// initial <c>auto</c>. Consumed by GridLayoutEngine (Plan 03); untouched for non-grid layouts.
    /// </summary>
    public string? GridColumnRaw { get => _optional?.GridColumnRaw; set => Optional.GridColumnRaw = value; }

    /// <summary>
    /// Raw CSS <c>grid-row</c> token (e.g. <c>"1 / 3"</c>, <c>"span 2"</c>). Null = CSS initial
    /// <c>auto</c>. Consumed by GridLayoutEngine (Plan 03); untouched for non-grid layouts.
    /// </summary>
    public string? GridRowRaw { get => _optional?.GridRowRaw; set => Optional.GridRowRaw = value; }

    /// <summary>
    /// Raw CSS <c>grid-area</c> token: a named area, or the
    /// <c>row-start / col-start / row-end / col-end</c> shorthand. Null = CSS initial <c>auto</c>.
    /// Consumed by GridLayoutEngine (Plan 03); untouched for non-grid layouts.
    /// </summary>
    public string? GridAreaRaw { get => _optional?.GridAreaRaw; set => Optional.GridAreaRaw = value; }

    /// <summary>
    /// CSS <c>justify-self</c> (inline-axis self alignment within the grid cell). One of
    /// <c>start</c> | <c>end</c> | <c>center</c> | <c>stretch</c>. Null = CSS initial <c>auto</c>
    /// (inherit the container <see cref="GridContainerBox.JustifyItems"/>). Consumed by
    /// GridLayoutEngine (Plan 03); untouched for non-grid layouts.
    /// </summary>
    public string? JustifySelf { get => _optional?.JustifySelf; set => Optional.JustifySelf = value; }

    private List<BoxNode>? _children;
    public List<BoxNode> Children
    {
        get => _children ??= new();
        set => _children = value;
    }

    /// <summary>
    /// True when this box represents the HTML &lt;body&gt; element (root document body).
    /// Used by BlockLayoutEngine.ResolveWidth to clamp explicit body width to the available
    /// page content area (Fix C2 — CSS 2.1 §10.3.3: body overflowing the page margin area).
    /// </summary>
    public bool IsBodyRoot { get; set; }

    // G18: inherited text properties — resolved in ResolveCssProperties for ALL box types,
    // then propagated from block ancestors to inline children during BuildNode recursion.
    // InlineBox reads these to drive font selection and text-run uppercasing.

    /// <summary>CSS font-weight: true when resolved to bold (≥700 or keyword "bold").
    /// Set by UA stylesheet for h1-h6; overridden by author-level font-weight declarations.</summary>
    public bool Bold { get; set; }

    /// <summary>CSS text-transform: "uppercase" | "lowercase" | "capitalize" | null.</summary>
    public string? TextTransform { get; set; }

    /// <summary>
    /// Phase 12.4b: inherited normalized word-break/overflow-wrap.
    /// "break-all"  — split at any character boundary (word-break: break-all)
    /// "break-word" — split only when a token would otherwise overflow
    ///                (word-break:break-word | overflow-wrap:break-word|anywhere | word-wrap:break-word)
    /// null         — default whitespace-only break.
    /// Resolved on any box that the cascade reaches; propagated to InlineBox descendants
    /// by PropagateInheritedTextProps because production templates declare it on `td` via
    /// class-descendant selectors that AngleSharp.Css fails to inherit through.
    /// </summary>
    public string? WordBreak { get; set; }

    /// <summary>
    /// CSS white-space: "pre-wrap" | "pre-line" | "nowrap" | null. Resolved on any box the
    /// cascade reaches and propagated to InlineBox descendants by PropagateInheritedTextProps —
    /// production templates declare it on `td` via class-descendant selectors that AngleSharp.Css
    /// fails to inherit through (G29). Declared here (not on InlineBox) so block/cell ancestors
    /// can hold the cascaded value and push it down to text-node descendants.
    /// </summary>
    public string? WhiteSpace { get; set; }

    /// <summary>CSS text-overflow: "ellipsis" | null. Propagated to inline descendants.</summary>
    public string? TextOverflow { get; set; }

    /// <summary>CSS orphans (explicit author value only; 0 = unset). Lines of a paragraph
    /// that must remain at a page bottom.</summary>
    public int Orphans { get; set; }

    /// <summary>CSS widows (explicit author value only; 0 = unset). Lines of a paragraph
    /// that must remain at a page top.</summary>
    public int Widows { get; set; }

    /// <summary>Resolved direction: "ltr" | "rtl" | null (dir attribute / CSS direction,
    /// inherited by inline descendants).</summary>
    public string? Direction { get; set; }

    /// <summary>CSS unicode-bidi: "isolate" | "isolate-override" | "embed" | "bidi-override" | null.</summary>
    public string? UnicodeBidi { get; set; }

    /// <summary>CSS border-radius in points (CSS3). Default: 0f (no rounding).</summary>
    public float BorderRadius { get; set; } = 0f;

    /// <summary>CSS opacity (CSS3). Default: 1f (opaque).</summary>
    public float Opacity { get; set; } = 1f;

    /// <summary>Parsed CSS box-shadow layers (null when none declared).</summary>
    public IReadOnlyList<BoxShadowLayer>? BoxShadows { get => _optional?.BoxShadows; set => Optional.BoxShadows = value; }

    /// <summary>CSS z-index stacking order (null when auto/not declared).</summary>
    public int? ZIndex { get => _optional?.ZIndex; set => Optional.ZIndex = value; }

    /// <summary>Lowercase HTML semantic tag name propagated for PDF/UA-1 tagging (e.g. "h1", "p", "td", "img").</summary>
    public string? SemanticTag { get; set; }

    /// <summary>Alternative text from <c>alt</c> or <c>aria-label</c> attribute for PDF/UA-1 <c>/Figure /Alt</c>.</summary>
    public string? AltText { get => _optional?.AltText; set => Optional.AltText = value; }

    // Most boxes only need normal flow, text, and borders. Keep the less common
    // positioning, paint, and flex/grid properties off their allocation path.
    private OptionalProperties? _optional;
    private OptionalProperties Optional => _optional ??= new();

    private sealed class OptionalProperties
    {
        public string? FloatValue;
        public string? ClearValue;
        public string? BackgroundImageSrc;
        public float BackgroundImageNaturalWidth;
        public float BackgroundImageNaturalHeight;
        public LinearGradient? BackgroundGradient;
        public RadialGradient? BackgroundRadialGradient;
        public TransformGroup? TransformGroup;
        public string? Position;
        public string? Overflow;
        public string? TopRaw;
        public string? LeftRaw;
        public string? RightRaw;
        public string? BottomRaw;
        public float? FlexGrow;
        public float? FlexShrink;
        public string? FlexBasisRaw;
        public int? Order;
        public string? AlignSelf;
        public string? GridColumnRaw;
        public string? GridRowRaw;
        public string? GridAreaRaw;
        public string? JustifySelf;
        public IReadOnlyList<BoxShadowLayer>? BoxShadows;
        public int? ZIndex;
        public string? AltText;
    }
}
