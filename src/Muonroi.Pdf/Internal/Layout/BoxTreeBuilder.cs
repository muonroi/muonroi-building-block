using Muonroi.Pdf.Governance.Cascade;
using Muonroi.Pdf.Internal.Barcode;

namespace Muonroi.Pdf.Internal.Layout;

internal sealed class BoxTreeBuilder
{
    private IReadOnlyDictionary<string, DecodedImage>? _resolvedImages;

    // Phase 18 (FLEX-05): opt-in flag. When true, display:flex/inline-flex map to FlexContainerBox.
    // When false (default), flex falls through to BlockBox — the soft-degrade path stays byte-identical.
    private bool _allowModernLayout;

    /// <summary>Converts an IStyledNode tree into a BlockBox root. Pitfall 6: display:none check happens first in BuildNode.</summary>
    public BlockBox Build(IStyledNode root, IReadOnlyDictionary<string, DecodedImage>? resolvedImages = null, bool allowModernLayout = false)
    {
        _resolvedImages = resolvedImages;
        _allowModernLayout = allowModernLayout;
        var box = new BlockBox { Source = root };
        ResolveCssProperties(root.Style, box);
        // Mark body element so ResolveWidth can clamp its explicit width to available area (Fix C2).
        if (string.Equals(root.LocalName, "body", StringComparison.OrdinalIgnoreCase))
            box.IsBodyRoot = true;
        BuildChildren(root, box);
        PropagateVisibility(box, box.Visibility);
        PropagateForcedBreaks(box);
        return box;
    }

    // visibility is inherited; synthetic boxes (markers, barcode parts, anonymous
    // wrappers) have no computed style, so fill unset values from the parent.
    // An explicit visibility:visible on a descendant is preserved and paints again.
    private static void PropagateVisibility(BoxNode box, string? inherited)
    {
        box.Visibility ??= inherited;
        foreach (BoxNode child in box.Children)
            PropagateVisibility(child, box.Visibility);
        if (box is BlockBox { InlineStrut: { } strut })
            strut.Visibility ??= box.Visibility;
    }

    // Forced breaks are usually declared on containers (div.page{page-break-after:always})
    // but pagination sees leaf elements. Propagate break-before to the first leaf
    // descendant and break-after to the last leaf descendant.
    private static void PropagateForcedBreaks(BoxNode box)
    {
        foreach (BoxNode child in box.Children)
            PropagateForcedBreaks(child);

        if (box.Children.Count == 0)
            return;
        // Only the leaf carries the break; keeping it on the container too
        // would force one break per ancestor element.
        if (string.Equals(box.PageBreakBefore, "always", StringComparison.OrdinalIgnoreCase))
        {
            FirstLeaf(box).PageBreakBefore = "always";
            box.PageBreakBefore = null;
        }
        if (string.Equals(box.PageBreakAfter, "always", StringComparison.OrdinalIgnoreCase))
        {
            LastLeaf(box).PageBreakAfter = "always";
            box.PageBreakAfter = null;
        }
    }

    private static BoxNode FirstLeaf(BoxNode box)
        => box.Children.Count == 0 ? box : FirstLeaf(box.Children[0]);

    private static BoxNode LastLeaf(BoxNode box)
        => box.Children.Count == 0 ? box : LastLeaf(box.Children[^1]);

    // Ordinal counters per <ol> ancestor node (keyed by IStyledNode reference), scoped to the build call.
    private readonly Dictionary<IStyledNode, int> _olOrdinalCounters = new(ReferenceEqualityComparer.Instance);

    // Stack of list ancestor nodes so <li> can find its nearest <ul>/<ol> parent.
    private readonly Stack<IStyledNode> _listAncestorStack = new();

    private BoxNode? BuildNode(IStyledNode node)
    {
        // Pitfall 6: check display:none FIRST before any other processing
        if (!node.IsText)
        {
            var displayVal = node.Style.GetValue("display");
            if (string.Equals(displayVal, "none", StringComparison.OrdinalIgnoreCase))
                return null;
        }

        if (node.IsText)
        {
            var textBox = new InlineBox { Source = node, Text = node.TextContent };
            // A text node's computed style is the inherited subset of its parent element
            // (color, font-size, font-family, ...). Without this the text rendered 12pt black
            // regardless of the parent's styles.
            float textFontSize = ParseLength(node.Style.GetValue("font-size")) is float tfs and > 0f ? tfs : 12f;
            ApplyInlineTextStyle(node.Style, textBox, textFontSize);
            return textBox;
        }

        BoxNode box = CreateBox(node);
        ResolveCssProperties(node.Style, box);
        if (box is BlockBox barcodeBox &&
            string.Equals(node.LocalName, "mr-barcode", StringComparison.OrdinalIgnoreCase))
            BarcodeBoxBuilder.ReapplyAfterCssResolve(barcodeBox);

        // Mark body element (when built as a child of <html>) so ResolveWidth can clamp
        // its explicit width and G8 suppression in BlockLayoutEngine can skip emitting
        // the body PositionedElement when it has no visual content.
        if (string.Equals(node.LocalName, "body", StringComparison.OrdinalIgnoreCase))
            box.IsBodyRoot = true;

        if (box is BlockBox { IsInlineBlock: true } inlineBlock)
        {
            var strut = new InlineBox { Source = node };
            ApplyInlineTextStyle(node.Style, strut,
                ParseLength(node.Style.GetValue("font-size")) is float sfs and > 0f ? sfs : 12f);
            inlineBlock.InlineStrut = strut;
        }

        // An inline element with element children keeps them (nested inline styles, <br>,
        // inline-blocks) instead of flattening its text content into one run. Text-only inline
        // elements stay a single run. <nobr> stays one unbreakable token.
        if (box is InlineBox inlineContainer && inlineContainer.Text is not null
            && !string.Equals(node.LocalName, "nobr", StringComparison.OrdinalIgnoreCase)
            && node.Children.Any(c => !c.IsText))
        {
            inlineContainer.Text = null;
            inlineContainer.Children = CollectChildren(node);
            PropagateInlineContainerProps(inlineContainer);
        }

        // Recurse into block containers and table structure — inline boxes are atomic
        switch (box)
        {
            case BlockBox blockBox:
                // <mr-barcode> children (symbol + human-readable text) are prebuilt by
                // BarcodeBoxBuilder; DOM children of the element are not rendered.
                if (string.Equals(node.LocalName, "mr-barcode", StringComparison.OrdinalIgnoreCase))
                {
                }
                // List item handling: prepend a synthetic marker inline box
                else if (string.Equals(node.LocalName, "li", StringComparison.OrdinalIgnoreCase))
                {
                    BuildChildrenWithListMarker(node, blockBox);
                }
                else
                {
                    BuildChildren(node, blockBox);
                }
                // G18: propagate inherited text properties (Bold, TextTransform) from this block
                // parent down to inline descendants that have not had an explicit author override.
                // CSS 2.1 §6.2: font-weight and text-transform are inherited properties; a block
                // heading like <h2> must pass Bold=true to its text-node InlineBox children.
                if (box.Bold || box.TextTransform != null || box.WordBreak != null || box.WhiteSpace != null
                    || box.TextOverflow != null || box.Overflow != null || box.Orphans > 0 || box.Widows > 0
                    || box.Direction != null || box.UnicodeBidi != null)
                    PropagateInheritedTextProps(box, box.Bold, box.TextTransform, box.WordBreak, box.WhiteSpace, box);
                // Phase 15: share this block's affine transform context with its whole subtree so the
                // text and content transform together with the block about one pivot.
                if (box.TransformGroup is not null)
                    PropagateTransformGroup(box, box.TransformGroup);
                break;
            case FlexContainerBox flexBox:
                // Phase 18: build flex children (any box type can be a flex item). Reuse the
                // BlockBox child collector/normalizer so inline/anonymous wrapping is consistent.
                BuildChildren(node, flexBox);
                if (box.Bold || box.TextTransform != null || box.WordBreak != null || box.WhiteSpace != null
                    || box.TextOverflow != null || box.Overflow != null || box.Orphans > 0 || box.Widows > 0
                    || box.Direction != null || box.UnicodeBidi != null)
                    PropagateInheritedTextProps(box, box.Bold, box.TextTransform, box.WordBreak, box.WhiteSpace, box);
                if (box.TransformGroup is not null)
                    PropagateTransformGroup(box, box.TransformGroup);
                break;
            case GridContainerBox gridBox:
                // Phase 19: build grid children (any box type can be a grid item). Reuse the
                // BlockBox child collector/normalizer so inline/anonymous wrapping is consistent.
                BuildChildren(node, gridBox);
                if (box.Bold || box.TextTransform != null || box.WordBreak != null || box.WhiteSpace != null
                    || box.TextOverflow != null || box.Overflow != null || box.Orphans > 0 || box.Widows > 0
                    || box.Direction != null || box.UnicodeBidi != null)
                    PropagateInheritedTextProps(box, box.Bold, box.TextTransform, box.WordBreak, box.WhiteSpace, box);
                if (box.TransformGroup is not null)
                    PropagateTransformGroup(box, box.TransformGroup);
                break;
            case TableBox tableBox:
                BuildChildren(node, tableBox);
                break;
            case TableRowGroupBox rowGroupBox:
                BuildChildren(node, rowGroupBox);
                break;
            case TableRowBox rowBox:
                BuildChildren(node, rowBox);
                break;
            case TableCellBox cellBox:
                BuildChildren(node, cellBox);
                // G18 + Phase 12.4b + G29: propagate Bold/TextTransform/WordBreak/WhiteSpace into cell's inline children.
                if (box.Bold || box.TextTransform != null || box.WordBreak != null || box.WhiteSpace != null
                    || box.TextOverflow != null || box.Overflow != null || box.Orphans > 0 || box.Widows > 0
                    || box.Direction != null || box.UnicodeBidi != null)
                    PropagateInheritedTextProps(box, box.Bold, box.TextTransform, box.WordBreak, box.WhiteSpace, box);
                break;
        }

        if (!string.IsNullOrEmpty(box.SemanticTag))
            PropagateSemanticTag(box, box.SemanticTag);

        return box;
    }

    private static void PropagateSemanticTag(BoxNode parent, string semanticTag)
    {
        foreach (BoxNode child in parent.Children)
        {
            if (string.IsNullOrEmpty(child.SemanticTag))
            {
                child.SemanticTag = semanticTag;
                if (child.Children.Count > 0)
                    PropagateSemanticTag(child, semanticTag);
            }
        }
    }

    // HTML5 §15.3 UA stylesheet: elements whose computed display is "inline" by default.
    // AngleSharp in headless mode returns "" (empty string) for display when the value comes
    // from the UA stylesheet (no explicit declaration). The switch default would map "" → BlockBox,
    // breaking inline label-value flow. This table provides the correct UA default.
    // Note: <input>, <button>, <select>, <textarea>, <img> are inline-replaced elements and are
    // handled elsewhere — do NOT add them here.
    private static readonly HashSet<string> UaInlineTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "span", "label", "a", "strong", "em", "b", "i", "u",
        "code", "kbd", "mark", "small", "sub", "sup", "time",
        "cite", "abbr", "q", "var", "samp", "dfn",
        "tt", "s", "del", "ins", "bdo", "bdi", "ruby", "rt",
    };

    private BoxNode CreateBox(IStyledNode node)
    {
        if (string.Equals(node.LocalName, "img", StringComparison.OrdinalIgnoreCase))
            return new ReplacedBox { Source = node, Src = node.GetAttribute("src") };

        if (string.Equals(node.LocalName, "svg", StringComparison.OrdinalIgnoreCase))
            return SvgBox.Parse(node);

        if (string.Equals(node.LocalName, "mr-barcode", StringComparison.OrdinalIgnoreCase))
            return BarcodeBoxBuilder.Build(node);

        // HTML5 semantic element dispatch — before display-based dispatch
        string localName = node.LocalName?.ToLowerInvariant() ?? string.Empty;

        if (localName == "br")
            return new LineBreakBox { Source = node };

        // <nobr> treated as a single unbreakable inline token (WhiteSpace="nowrap")
        if (localName == "nobr")
            return new InlineBox { Source = node, Text = node.TextContent, WhiteSpace = "nowrap" };

        if (localName == "hr")
        {
            var hrBox = new HrBox { Source = node };
            // Read border-top-width for Thickness; fall back to default 1f
            var borderWidth = node.Style.GetValue("border-top-width") ?? node.Style.GetValue("border-width");
            if (!string.IsNullOrEmpty(borderWidth))
            {
                float parsed = ParseLength(borderWidth);
                if (parsed > 0f) hrBox.Thickness = parsed;
            }
            // Read color
            hrBox.Color = node.Style.GetValue("color");
            return hrBox;
        }

        // HTML elements that carry implicit text-decoration (UA stylesheet semantics)
        if (localName == "u")
            return new InlineBox { Source = node, Text = node.TextContent, TextDecoration = "underline" };

        if (localName is "s" or "strike" or "del")
            return new InlineBox { Source = node, Text = node.TextContent, TextDecoration = "line-through" };

        if (localName == "a")
        {
            var aBox = new InlineBox { Source = node, Text = node.TextContent };
            var href = node.GetAttribute("href");
            if (!string.IsNullOrEmpty(href))
            {
                // Scheme filter: only http, https, mailto and relative URLs (no scheme) are allowed
                string scheme = "";
                if (Uri.TryCreate(href, UriKind.Absolute, out var uri))
                    scheme = uri.Scheme;
                // Empty scheme = relative URL = allowed as-is
                bool allowed = scheme is "" or "http" or "https" or "mailto";
                aBox.LinkHref = allowed ? href : null;
            }
            return aBox;
        }

        // G7 fix: AngleSharp returns "" (not null) for display on UA-inline elements in headless
        // mode. The null-coalescing ?? never fires for "". Map null/empty/whitespace to "inline"
        // for known UA-inline tags; otherwise default to "block".
        // G14 fix: AngleSharp's GetComputedStyle throws for table structure elements with % widths
        // when no viewport is configured; the catch in AngleSharpStyledNode returns
        // AngleSharpComputedStyle.Empty, yielding an empty display string. Without this fallback,
        // <tbody>/<tr>/<td> fall through to BlockBox, TableLayoutEngine.CollectRows finds no
        // TableRowGroupBox children, and the table renders with zero height (silent omission).
        // Apply HTML5 UA stylesheet display mapping BEFORE the inline-vs-block fallback. See G14.
        string rawDisplay = node.Style.GetValue("display") ?? "";
        string effectiveDisplay;
        if (string.IsNullOrWhiteSpace(rawDisplay))
        {
            effectiveDisplay = localName switch
            {
                "table"   => "table",
                "tbody"   => "table-row-group",
                "thead"   => "table-header-group",
                "tfoot"   => "table-footer-group",
                "tr"      => "table-row",
                "td"      => "table-cell",
                "th"      => "table-cell",
                "caption" => "table-caption",
                _         => UaInlineTags.Contains(localName) ? "inline" : "block"
            };
        }
        else
        {
            effectiveDisplay = rawDisplay.Trim().ToLowerInvariant();
        }
        return effectiveDisplay switch
        {
            "block" or "list-item" or "flow-root" => new BlockBox { Source = node },
            "inline" => new InlineBox { Source = node, Text = node.TextContent },
            "inline-block" => new BlockBox { Source = node, IsInlineBlock = true },
            "table" => new TableBox { Source = node },
            "table-row-group" or "tbody" => new TableRowGroupBox { Source = node, GroupType = TableRowGroupType.Body },
            "table-header-group" or "thead" => new TableRowGroupBox { Source = node, GroupType = TableRowGroupType.Header },
            "table-footer-group" or "tfoot" => new TableRowGroupBox { Source = node, GroupType = TableRowGroupType.Footer },
            "table-row" or "tr" => new TableRowBox { Source = node },
            "table-cell" or "td" or "th" => new TableCellBox { Source = node },
            // Phase 18 (FLEX-05) / Phase 19 (GRID-04): gated modern-layout mapping. ONLY when
            // AllowModernLayout is on; otherwise flex/inline-flex/grid/inline-grid hit the `_`
            // default below → BlockBox (the soft-degrade path stays byte-identical).
            "flex" when _allowModernLayout => new FlexContainerBox { Source = node },
            "inline-flex" when _allowModernLayout => new FlexContainerBox { Source = node, IsInlineFlex = true },
            "grid" when _allowModernLayout => new GridContainerBox { Source = node },
            "inline-grid" when _allowModernLayout => new GridContainerBox { Source = node, IsInlineGrid = true },
            _ => new BlockBox { Source = node }
        };
    }

    // A length is symbolic when layout must supply the percentage base:
    // a plain % or a math function containing %. Everything else was folded
    // to a literal by the cascade.
    internal static bool IsSymbolicLength(string? val) =>
        val is not null
        && (val.TrimEnd().EndsWith('%')
            || (CssMathEvaluator.ContainsMathFunction(val) && val.Contains('%')));

    private static string? SymbolicRaw(string? val) => IsSymbolicLength(val) && val is not null ? val.Trim() : null;

    private void ResolveCssProperties(IComputedStyle style, BoxNode box)
    {
        float fontSize = ParseLength(style.GetValue("font-size")) is float fs and > 0f ? fs : 12f;
        // fontSize here is in points (ParseLength converts px->pt); the em
        // base for symbolic calc() is the px value.
        box.FontSizePx = fontSize / Units.PxToPt;

        box.MarginTopRaw = SymbolicRaw(style.GetValue("margin-top"));
        box.MarginRightRaw = SymbolicRaw(style.GetValue("margin-right"));
        box.MarginBottomRaw = SymbolicRaw(style.GetValue("margin-bottom"));
        box.MarginLeftRaw = SymbolicRaw(style.GetValue("margin-left"));
        box.PaddingTopRaw = SymbolicRaw(style.GetValue("padding-top"));
        box.PaddingRightRaw = SymbolicRaw(style.GetValue("padding-right"));
        box.PaddingBottomRaw = SymbolicRaw(style.GetValue("padding-bottom"));
        box.PaddingLeftRaw = SymbolicRaw(style.GetValue("padding-left"));
        box.MaxWidthRaw = SymbolicRaw(style.GetValue("max-width"));
        box.MinWidthRaw = SymbolicRaw(style.GetValue("min-width"));
        box.HeightRaw = SymbolicRaw(style.GetValue("height"));
        box.MinHeightRaw = SymbolicRaw(style.GetValue("min-height"));
        box.MaxHeightRaw = SymbolicRaw(style.GetValue("max-height"));

        box.MarginTop = ParseLength(style.GetValue("margin-top"), fontSize);
        box.MarginRight = ParseLength(style.GetValue("margin-right"), fontSize);
        box.MarginBottom = ParseLength(style.GetValue("margin-bottom"), fontSize);
        box.MarginLeft = ParseLength(style.GetValue("margin-left"), fontSize);
        box.MarginLeftAuto = IsAuto(style.GetValue("margin-left"));
        box.MarginRightAuto = IsAuto(style.GetValue("margin-right"));

        box.PaddingTop = ParseLength(style.GetValue("padding-top"), fontSize);
        box.PaddingRight = ParseLength(style.GetValue("padding-right"), fontSize);
        box.PaddingBottom = ParseLength(style.GetValue("padding-bottom"), fontSize);
        box.PaddingLeft = ParseLength(style.GetValue("padding-left"), fontSize);

        box.BorderTop = ParseBorderWidth(style.GetValue("border-top-width"), fontSize);
        box.BorderRight = ParseBorderWidth(style.GetValue("border-right-width"), fontSize);
        box.BorderBottom = ParseBorderWidth(style.GetValue("border-bottom-width"), fontSize);
        box.BorderLeft = ParseBorderWidth(style.GetValue("border-left-width"), fontSize);

        box.IsBorderBox = string.Equals(style.GetValue("box-sizing")?.Trim(), "border-box", StringComparison.OrdinalIgnoreCase);
        var visibilityVal = style.GetValue("visibility")?.Trim().ToLowerInvariant();
        if (visibilityVal is "visible" or "hidden" or "collapse")
            box.Visibility = visibilityVal;

        box.AspectRatio = ParseAspectRatio(style.GetValue("aspect-ratio"));

        var widthVal = style.GetValue("width");
        box.Width = widthVal is null or "auto" ? -1f : ParseLength(widthVal, fontSize);
        box.WidthRaw = widthVal;

        // max-width / min-width: AngleSharp returns "" (not null) for non-cascaded properties,
        // so we must guard with IsNullOrEmpty in addition to "auto"/"none" — otherwise
        // ParseLength("") returns 0f and we'd clamp every box width to 0.
        var maxWidthVal = style.GetValue("max-width");
        box.MaxWidth = string.IsNullOrEmpty(maxWidthVal) || maxWidthVal is "auto" or "none"
            ? -1f
            : ParseLength(maxWidthVal, fontSize);

        var minWidthVal = style.GetValue("min-width");
        box.MinWidth = string.IsNullOrEmpty(minWidthVal) || minWidthVal is "auto" or "none"
            ? -1f
            : ParseLength(minWidthVal, fontSize);

        var heightVal = style.GetValue("height");
        box.Height = heightVal is null or "auto" ? -1f : ParseLength(heightVal, fontSize);

        // min/max-height: -1f = not set. Symbolic forms resolve at layout.
        var minHeightVal = style.GetValue("min-height");
        box.MinHeight = string.IsNullOrEmpty(minHeightVal) || minHeightVal is "auto" or "none"
            ? -1f
            : ParseLength(minHeightVal, fontSize);
        var maxHeightVal = style.GetValue("max-height");
        box.MaxHeight = string.IsNullOrEmpty(maxHeightVal) || maxHeightVal is "auto" or "none"
            ? -1f
            : ParseLength(maxHeightVal, fontSize);

        // AngleSharp's GetPropertyValue returns "" (not null) for non-cascaded properties.
        // Guard with IsNullOrEmpty so an empty computed value never clobbers a default/inherited one.
        var displayVal = style.GetValue("display");
        if (!string.IsNullOrEmpty(displayVal))
            box.Display = displayVal.ToLowerInvariant();

        var breakBeforeVal = style.GetValue("break-before");
        if (breakBeforeVal is "page" or "always" or "left" or "right")
            box.PageBreakBefore = "always";
        else if (breakBeforeVal is "avoid")
            box.PageBreakBefore = "avoid";
        else
            box.PageBreakBefore = style.GetValue("page-break-before");

        var breakAfterVal = style.GetValue("break-after");
        if (breakAfterVal is "page" or "always" or "left" or "right")
            box.PageBreakAfter = "always";
        else if (breakAfterVal is "avoid")
            box.PageBreakAfter = "avoid";
        else
            box.PageBreakAfter = style.GetValue("page-break-after");

        var breakInsideVal = style.GetValue("break-inside");
        if (breakInsideVal is "avoid" or "avoid-page")
            box.PageBreakInside = "avoid";
        else
            box.PageBreakInside = style.GetValue("page-break-inside");

        // border-radius
        var borderRadiusVal = style.GetValue("border-radius");
        if (string.IsNullOrEmpty(borderRadiusVal))
            borderRadiusVal = style.GetValue("border-top-left-radius");
        if (!string.IsNullOrEmpty(borderRadiusVal) && borderRadiusVal != "0" && borderRadiusVal != "0px")
        {
            string rawRadius = borderRadiusVal.Split(' ')[0].Trim();
            box.BorderRadius = ParseLength(rawRadius, fontSize);
        }

        // opacity
        var opacityVal = style.GetValue("opacity");
        if (!string.IsNullOrEmpty(opacityVal))
        {
            if (float.TryParse(opacityVal, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out float opacity))
            {
                box.Opacity = Math.Clamp(opacity, 0f, 1f);
            }
        }

        // box-shadow
        var boxShadowVal = style.GetValue("box-shadow");
        if (!string.IsNullOrEmpty(boxShadowVal))
        {
            IReadOnlyList<BoxShadowLayer> shadows = BoxShadowParser.Parse(boxShadowVal);
            if (shadows.Count > 0)
                box.BoxShadows = shadows;
        }

        // z-index
        var zIndexVal = style.GetValue("z-index");
        if (!string.IsNullOrEmpty(zIndexVal) &&
            int.TryParse(zIndexVal.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int zIndex))
        {
            box.ZIndex = zIndex;
        }

        // Semantic HTML tag & alt text for PDF/UA-1 tagging
        if (box.Source is { IsText: false })
        {
            if (!string.IsNullOrEmpty(box.Source.LocalName))
                box.SemanticTag = box.Source.LocalName.ToLowerInvariant();
            string? alt = box.Source.GetAttribute("alt");
            if (string.IsNullOrWhiteSpace(alt))
                alt = box.Source.GetAttribute("aria-label");
            if (!string.IsNullOrWhiteSpace(alt))
                box.AltText = alt;
        }

        // text-align is an inherited property — live on BoxNode base
        var textAlignVal = style.GetValue("text-align");
        if (!string.IsNullOrWhiteSpace(textAlignVal))
            box.TextAlign = textAlignVal.Trim().ToLowerInvariant();

        // dir attribute / CSS direction: establishes the paragraph base
        // direction. Without an author text-align, rtl content aligns right
        // (HTML UA stylesheet); text-align:start/end resolve against it.
        string? dirVal = box.Source?.GetAttribute("dir")?.Trim().ToLowerInvariant();
        string? directionVal = style.GetValue("direction")?.Trim().ToLowerInvariant();
        bool isRtl = directionVal == "rtl" || (directionVal != "ltr" && dirVal == "rtl");
        bool isLtr = directionVal == "ltr" || (directionVal != "rtl" && dirVal == "ltr");
        if (isRtl) box.Direction = "rtl";
        else if (isLtr) box.Direction = "ltr";
        var unicodeBidiVal = style.GetValue("unicode-bidi")?.Trim().ToLowerInvariant();
        if (unicodeBidiVal is "isolate" or "isolate-override" or "embed" or "bidi-override" or "plaintext")
            box.UnicodeBidi = unicodeBidiVal;
        var textOverflowVal = style.GetValue("text-overflow")?.Trim().ToLowerInvariant();
        if (textOverflowVal == "ellipsis")
            box.TextOverflow = "ellipsis";
        if (int.TryParse(style.GetValue("orphans")?.Trim(), out int orphansVal) && orphansVal > 0)
            box.Orphans = Math.Min(orphansVal, 100);
        if (int.TryParse(style.GetValue("widows")?.Trim(), out int widowsVal) && widowsVal > 0)
            box.Widows = Math.Min(widowsVal, 100);

        if (box.TextAlign is "start" or "end")
            box.TextAlign = (box.TextAlign == "start") == isRtl ? "right" : "left";
        else if (string.IsNullOrWhiteSpace(box.TextAlign) && (isRtl || isLtr))
            box.TextAlign = isRtl ? "right" : "left";

        // background-color / background-image
        var bgColor = style.GetValue("background-color");
        if (!string.IsNullOrEmpty(bgColor) && !IsTransparentColor(bgColor))
            box.BackgroundColor = bgColor.Trim();

        var bgImage = style.GetValue("background-image");
        if (Muonroi.Pdf.Internal.Image.DataUriDecoder.TryExtractCssDataUri(bgImage, out string bgUri))
        {
            box.BackgroundImageSrc = bgUri;
            if (_resolvedImages?.TryGetValue(bgUri, out DecodedImage? bgDecoded) == true)
            {
                box.BackgroundImageNaturalWidth = bgDecoded.Width * Units.PxToPt;
                box.BackgroundImageNaturalHeight = bgDecoded.Height * Units.PxToPt;
            }
        }

        // gradient background (Phase 14 linear, Phase 15 radial): from background-image or the
        // background shorthand. Falls back silently to any solid background-color when the gradient
        // cannot be parsed.
        string? gradientSource = bgImage;
        if (string.IsNullOrEmpty(gradientSource)
            || (!gradientSource.Contains("linear-gradient", StringComparison.OrdinalIgnoreCase)
                && !gradientSource.Contains("radial-gradient", StringComparison.OrdinalIgnoreCase)))
        {
            string? bgShorthand = style.GetValue("background");
            if (!string.IsNullOrEmpty(bgShorthand)
                && (bgShorthand.Contains("linear-gradient", StringComparison.OrdinalIgnoreCase)
                    || bgShorthand.Contains("radial-gradient", StringComparison.OrdinalIgnoreCase)))
                gradientSource = bgShorthand;
        }
        if (!string.IsNullOrEmpty(gradientSource))
        {
            if (gradientSource.Contains("radial-gradient", StringComparison.OrdinalIgnoreCase)
                && RadialGradientParser.TryParse(gradientSource, out RadialGradient radGrad))
            {
                box.BackgroundRadialGradient = radGrad;
            }
            else if (gradientSource.Contains("linear-gradient", StringComparison.OrdinalIgnoreCase)
                && LinearGradientParser.TryParse(gradientSource, out LinearGradient grad))
            {
                box.BackgroundGradient = grad;
            }
        }

        // float / clear (CSS 2.1 §9.5)
        var floatVal = style.GetValue("float");
        if (!string.IsNullOrEmpty(floatVal) && floatVal is "left" or "right")
            box.FloatValue = floatVal;

        var clearVal = style.GetValue("clear");
        if (!string.IsNullOrEmpty(clearVal) && clearVal is "left" or "right" or "both")
            box.ClearValue = clearVal;

        // transform: (Phase 15) — full 2D affine set. Policy rejects unknown functions before layout
        // runs, so this parser only needs to handle allowed functions; returns false on anything
        // unrecognized (safe: box gets no transform, policy already blocked it). The group is shared
        // down to descendants so the block and its text transform as a rigid group about one pivot
        // (see PropagateTransformGroup). Pivot is box center in layout coords (D-03).
        var transformVal = style.GetValue("transform");
        if (!string.IsNullOrEmpty(transformVal) && TryParseTransformMatrix(transformVal, out double[] tMatrix))
        {
            box.HasTransform = true;
            box.TransformGroup = new TransformGroup { Matrix = tMatrix };
        }

        // position (CSS 2.1 §9.6)
        var positionVal = style.GetValue("position");
        if (!string.IsNullOrEmpty(positionVal) && positionVal is "absolute" or "relative" or "fixed")
            box.Position = positionVal;

        if (box.Position is "absolute" or "fixed" or "relative")
        {
            // inset shorthand (1-4 values, margin order); longhands win.
            string?[] inset = ExpandInset(style.GetValue("inset"));
            box.TopRaw = style.GetValue("top") ?? inset[0];
            box.RightRaw = style.GetValue("right") ?? inset[1];
            box.BottomRaw = style.GetValue("bottom") ?? inset[2];
            box.LeftRaw = style.GetValue("left") ?? inset[3];
        }

        // overflow — stored for containing-block establishment (CSS 2.1 §10.1).
        var overflowVal = style.GetValue("overflow")?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(overflowVal))
            overflowVal = style.GetValue("overflow-x")?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(overflowVal))
            overflowVal = style.GetValue("overflow-y")?.Trim().ToLowerInvariant();
        if (overflowVal is "hidden" or "scroll" or "auto")
            box.Overflow = overflowVal;

        // Phase 18 (FLEX-05): resolve flex CONTAINER + ITEM props.
        ResolveFlexProperties(style, box, fontSize);

        // Phase 19 (GRID-04): resolve grid CONTAINER + ITEM props.
        ResolveGridProperties(style, box, fontSize);

        // G18: font-weight and text-transform are inherited CSS properties and must be resolved
        // for ALL box types (block AND inline), not just InlineBox. A block-level heading
        // like <h2> must carry Bold=true so it can be propagated to its inline text children.
        // Step 1: read from computed style (works for inline-style declarations and author sheets
        // that AngleSharp cascades correctly).
        var fwAll = style.GetValue("font-weight");
        if (!string.IsNullOrEmpty(fwAll))
            box.Bold = fwAll is "bold" or "bolder"
                || (int.TryParse(fwAll, out int fwInt) && fwInt >= 700);

        // Step 2: UA stylesheet defaults — apply when no author-level font-weight was found.
        // h1..h6 are bold by UA spec; <th> is also bold by UA spec (HTML5 §14.3.9).
        // G23d: added "th" alongside h1-h6 so table header cells default to bold.
        if (string.IsNullOrEmpty(fwAll))
        {
            string localNameForUa = box.Source?.LocalName?.ToLowerInvariant() ?? "";
            if (localNameForUa is "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "th")
                box.Bold = true;
        }

        // G23g: UA stylesheet: <th> default text-align is center (HTML5 §14.3.9).
        // Only applied when no author-level text-align was resolved (computed style +
        // class-rule + descendant-class fallbacks all returned null/empty above).
        if (string.IsNullOrWhiteSpace(box.TextAlign))
        {
            string localNameForUaAlign = box.Source?.LocalName?.ToLowerInvariant() ?? "";
            if (localNameForUaAlign == "th")
                box.TextAlign = "center";
        }

        // Step 3: text-transform — read for all boxes; also try class-rule + descendant fallback
        // so that .text-uppercase { text-transform: uppercase } is picked up when GetComputedStyle throws.
        var ttAll = style.GetValue("text-transform")?.Trim().ToLowerInvariant();
        if (ttAll is "uppercase" or "lowercase" or "capitalize")
            box.TextTransform = ttAll;

        if (box is InlineBox inline)
        {
            ApplyInlineTextStyle(style, inline, fontSize);
        }
        else if (box is TableBox table)
        {
            var tableLayout = style.GetValue("table-layout");
            if (!string.IsNullOrWhiteSpace(tableLayout)) table.TableLayout = tableLayout;

            table.BorderSpacing = ParseLength(style.GetValue("border-spacing"), fontSize);

            var borderCollapseVal = style.GetValue("border-collapse");
            if (!string.IsNullOrEmpty(borderCollapseVal))
                table.BorderCollapse = borderCollapseVal.Trim().ToLowerInvariant();
        }
        else if (box is TableCellBox cell)
        {
            // colspan/rowspan come from HTML attributes, not computed style
            var colspanAttr = box.Source?.GetAttribute("colspan");
            if (colspanAttr != null && int.TryParse(colspanAttr, out int colspan) && colspan >= 1)
                cell.Colspan = Math.Min(colspan, 1000); // HTML spec cap; prevents giant column arrays

            var rowspanAttr = box.Source?.GetAttribute("rowspan");
            if (rowspanAttr != null && int.TryParse(rowspanAttr, out int rowspan) && rowspan >= 1)
                cell.Rowspan = Math.Min(rowspan, 65534); // HTML spec cap

            var vAlign = style.GetValue("vertical-align");
            if (!string.IsNullOrEmpty(vAlign))
                cell.VerticalAlign = vAlign.Trim().ToLowerInvariant();

            // Phase 12.4b: parse word-break / overflow-wrap on the cell with the G23 class-rule
            // fallback. Real templates (e.g. TCIS HBCX) declare it on `.table-bodered2 td` — a
            // class-descendant selector that AngleSharp.Css does not surface through
            // GetComputedStyle. Propagation to inline children happens in BuildNode below.
            cell.WordBreak = ResolveWordBreakWithFallback(cell, style);

            // G29: resolve white-space with the same class/descendant/inline fallback so
            // `white-space: nowrap` declared on `.table-bodered2 td` (or inline on a cell)
            // is honoured on %-width tables; propagated to inline children in BuildNode below.
            cell.WhiteSpace = ResolveWhiteSpaceWithFallback(cell, style);
        }
        else if (box is ReplacedBox replaced && replaced.Src != null && _resolvedImages != null)
        {
            if (_resolvedImages.TryGetValue(replaced.Src, out DecodedImage? decoded))
            {
                replaced.NaturalWidth = decoded.Width * Units.PxToPt;
                replaced.NaturalHeight = decoded.Height * Units.PxToPt;
            }
        }
    }

    // Phase 18 (FLEX-05): resolve flex container + item properties. Malformed values fall back to
    // CSS defaults and never throw (T-18-04). CONTAINER props are read only for FlexContainerBox;
    // ITEM props are read on every box so any child type can be a flex item.
    private static void ResolveFlexProperties(IComputedStyle style, BoxNode box, float fontSize)
    {
        // ---- CONTAINER props (FlexContainerBox only) ----
        if (box is FlexContainerBox fc)
        {
            // flex-flow shorthand first; explicit longhands override below.
            var flexFlow = Lower(style.GetValue("flex-flow"));
            if (!string.IsNullOrEmpty(flexFlow))
            {
                foreach (var token in flexFlow.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (token is "row" or "row-reverse" or "column" or "column-reverse")
                        fc.FlexDirection = token;
                    else if (token is "nowrap" or "wrap" or "wrap-reverse")
                        fc.FlexWrap = token;
                }
            }

            fc.FlexDirection = OneOf(Lower(style.GetValue("flex-direction")), fc.FlexDirection,
                "row", "row-reverse", "column", "column-reverse");
            fc.FlexWrap = OneOf(Lower(style.GetValue("flex-wrap")), fc.FlexWrap,
                "nowrap", "wrap", "wrap-reverse");
            fc.JustifyContent = OneOf(Lower(style.GetValue("justify-content")), fc.JustifyContent,
                "flex-start", "flex-end", "center", "space-between", "space-around", "space-evenly");
            fc.AlignItems = OneOf(Lower(style.GetValue("align-items")), fc.AlignItems,
                "flex-start", "flex-end", "center", "stretch", "baseline");
            fc.AlignContent = OneOf(Lower(style.GetValue("align-content")), fc.AlignContent,
                "flex-start", "flex-end", "center", "space-between", "space-around", "stretch");

            // gap shorthand: one or two lengths ("row col"). First→RowGap, second→ColumnGap.
            var gap = style.GetValue("gap");
            if (!string.IsNullOrWhiteSpace(gap))
            {
                var parts = SplitCssValueTokens(gap);
                if (parts.Count >= 1)
                {
                    float g0 = ParseLength(parts[0], fontSize);
                    fc.RowGap = g0;
                    fc.RowGapRaw = SymbolicRaw(parts[0]);
                    fc.ColumnGap = parts.Count >= 2 ? ParseLength(parts[1], fontSize) : g0;
                    fc.ColumnGapRaw = SymbolicRaw(parts.Count >= 2 ? parts[1] : parts[0]);
                }
            }

            // row-gap / column-gap longhands override the shorthand.
            var rowGap = style.GetValue("row-gap");
            if (!string.IsNullOrWhiteSpace(rowGap))
            {
                fc.RowGap = ParseLength(rowGap, fontSize);
                fc.RowGapRaw = SymbolicRaw(rowGap);
            }
            var colGap = style.GetValue("column-gap");
            if (!string.IsNullOrWhiteSpace(colGap))
            {
                fc.ColumnGap = ParseLength(colGap, fontSize);
                fc.ColumnGapRaw = SymbolicRaw(colGap);
            }
        }

        // ---- ITEM props (every box) ----
        // flex shorthand first; explicit flex-grow/shrink/basis longhands override below.
        var flexShorthand = Lower(style.GetValue("flex"));
        if (flexShorthand is { Length: > 0 })
            ParseFlexShorthand(flexShorthand, box);

        var grow = style.GetValue("flex-grow");
        if (!string.IsNullOrWhiteSpace(grow)
            && float.TryParse(grow.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float growVal))
            box.FlexGrow = growVal;

        var shrink = style.GetValue("flex-shrink");
        if (!string.IsNullOrWhiteSpace(shrink)
            && float.TryParse(shrink.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float shrinkVal))
            box.FlexShrink = shrinkVal;

        var basis = style.GetValue("flex-basis");
        if (!string.IsNullOrWhiteSpace(basis))
            box.FlexBasisRaw = basis.Trim();

        var order = style.GetValue("order");
        if (!string.IsNullOrWhiteSpace(order)
            && int.TryParse(order.Trim(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out int orderVal))
            box.Order = orderVal;

        var alignSelf = Lower(style.GetValue("align-self"));
        if (alignSelf is "auto" or "flex-start" or "flex-end" or "center" or "stretch" or "baseline")
            box.AlignSelf = alignSelf;
    }

    private static void ResolveGridProperties(IComputedStyle style, BoxNode box, float fontSize)
    {
        // ---- CONTAINER props (GridContainerBox only) ----
        if (box is GridContainerBox gc)
        {
            // Explicit track lists (repeat()/minmax() expanded by GridTrack). Only assign when
            // non-empty so the default stays an empty list.
            var cols = GridTrack.ParseTrackList(style.GetValue("grid-template-columns"), fontSize);
            if (cols.Count > 0) gc.TemplateColumns = cols;
            var rows = GridTrack.ParseTrackList(style.GetValue("grid-template-rows"), fontSize);
            if (rows.Count > 0) gc.TemplateRows = rows;

            // grid-auto-columns / grid-auto-rows → single track template (null when unset).
            var autoCols = style.GetValue("grid-auto-columns");
            if (!string.IsNullOrWhiteSpace(autoCols))
                gc.AutoColumns = GridTrack.ParseSingleTrack(autoCols, fontSize);
            var autoRows = style.GetValue("grid-auto-rows");
            if (!string.IsNullOrWhiteSpace(autoRows))
                gc.AutoRows = GridTrack.ParseSingleTrack(autoRows, fontSize);

            // grid-auto-flow: strip a "dense" token (sparse-only per D-01), then keep row|column.
            var autoFlow = Lower(style.GetValue("grid-auto-flow"));
            if (autoFlow is { Length: > 0 })
            {
                var remaining = autoFlow
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault(t => t is "row" or "column");
                gc.AutoFlow = OneOf(remaining, gc.AutoFlow, "row", "column");
            }

            // gap shorthand: one or two lengths ("row col"). First→RowGap, second→ColumnGap.
            // (Identical semantics to flex; mirrors ResolveFlexProperties.)
            var gap = style.GetValue("gap");
            if (!string.IsNullOrWhiteSpace(gap))
            {
                var parts = SplitCssValueTokens(gap);
                if (parts.Count >= 1)
                {
                    float g0 = ParseLength(parts[0], fontSize);
                    gc.RowGap = g0;
                    gc.RowGapRaw = SymbolicRaw(parts[0]);
                    gc.ColumnGap = parts.Count >= 2 ? ParseLength(parts[1], fontSize) : g0;
                    gc.ColumnGapRaw = SymbolicRaw(parts.Count >= 2 ? parts[1] : parts[0]);
                }
            }

            var rowGap = style.GetValue("row-gap");
            if (!string.IsNullOrWhiteSpace(rowGap))
            {
                gc.RowGap = ParseLength(rowGap, fontSize);
                gc.RowGapRaw = SymbolicRaw(rowGap);
            }
            var colGap = style.GetValue("column-gap");
            if (!string.IsNullOrWhiteSpace(colGap))
            {
                gc.ColumnGap = ParseLength(colGap, fontSize);
                gc.ColumnGapRaw = SymbolicRaw(colGap);
            }

            // justify/align items (item-in-cell) + content (track-group-in-container).
            gc.JustifyItems = OneOf(Lower(style.GetValue("justify-items")), gc.JustifyItems,
                "start", "end", "center", "stretch");
            gc.AlignItems = OneOf(Lower(style.GetValue("align-items")), gc.AlignItems,
                "start", "end", "center", "stretch");
            gc.JustifyContent = OneOf(Lower(style.GetValue("justify-content")), gc.JustifyContent,
                "start", "end", "center", "space-between", "space-around", "space-evenly", "stretch");
            gc.AlignContent = OneOf(Lower(style.GetValue("align-content")), gc.AlignContent,
                "start", "end", "center", "space-between", "space-around", "space-evenly", "stretch");

            // grid-template-areas: quoted row strings → string[][]. Ragged/empty rows → empty (T-19-05).
            gc.TemplateAreas = ParseTemplateAreas(style.GetValue("grid-template-areas"));
        }

        // ---- ITEM props (every box) ----
        var gridColumn = style.GetValue("grid-column");
        if (string.IsNullOrWhiteSpace(gridColumn))
            gridColumn = CombineGridLonghands(style.GetValue("grid-column-start"), style.GetValue("grid-column-end"));
        if (!string.IsNullOrWhiteSpace(gridColumn))
            box.GridColumnRaw = gridColumn.Trim();
        var gridRow = style.GetValue("grid-row");
        if (string.IsNullOrWhiteSpace(gridRow))
            gridRow = CombineGridLonghands(style.GetValue("grid-row-start"), style.GetValue("grid-row-end"));
        if (!string.IsNullOrWhiteSpace(gridRow))
            box.GridRowRaw = gridRow.Trim();
        var gridArea = style.GetValue("grid-area");
        if (!string.IsNullOrWhiteSpace(gridArea))
            box.GridAreaRaw = gridArea.Trim();

        var justifySelf = Lower(style.GetValue("justify-self"));
        if (justifySelf is "start" or "end" or "center" or "stretch")
            box.JustifySelf = justifySelf;
        // align-self is read by ResolveFlexProperties (Phase 18) and reused for grid — do NOT re-read.
    }

    // Parses CSS grid-template-areas (a string of quoted row strings, e.g. `"head head" "nav main"`)
    // into a rectangular row-major string[][] of area-name tokens ("." = empty cell). Rejects
    // ragged/empty grids (unequal column counts) by returning an empty array so downstream cell-rect
    // math cannot index out of bounds (T-19-05). Never throws.
    private static string[][] ParseTemplateAreas(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return Array.Empty<string[]>();

        var rows = new List<string[]>();
        int i = 0;
        while (i < value.Length)
        {
            char q = value[i];
            if (q != '"' && q != '\'')
            {
                i++;
                continue;
            }
            int end = value.IndexOf(q, i + 1);
            if (end < 0)
                return Array.Empty<string[]>(); // unterminated quote → reject
            string rowStr = value[(i + 1)..end];
            var cells = rowStr.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (cells.Length == 0)
                return Array.Empty<string[]>(); // empty row → reject
            rows.Add(cells);
            i = end + 1;
        }

        if (rows.Count == 0)
            return Array.Empty<string[]>();

        int cols = rows[0].Length;
        if (rows.Any(r => r.Length != cols))
            return Array.Empty<string[]>(); // ragged → reject

        return rows.ToArray();
    }

    private static float ParseAspectRatio(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0f;
        string v = value.Trim().ToLowerInvariant().Replace("auto", "").Trim();
        if (v.Length == 0) return 0f;
        string[] parts = v.Split('/');
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (parts.Length == 2
            && float.TryParse(parts[0].Trim(), System.Globalization.NumberStyles.Float, inv, out float w)
            && float.TryParse(parts[1].Trim(), System.Globalization.NumberStyles.Float, inv, out float h)
            && w > 0f && h > 0f)
            return w / h;
        return float.TryParse(v, System.Globalization.NumberStyles.Float, inv, out float ratio) && ratio > 0f
            ? ratio : 0f;
    }

    private static float ParseBorderWidth(string? val, float fontSize) =>
        val?.Trim().ToLowerInvariant() switch
        {
            "thin" => 1f * Units.PxToPt,
            "medium" => 3f * Units.PxToPt,
            "thick" => 5f * Units.PxToPt,
            _ => ParseLength(val, fontSize),
        };

    // inset: 1-4 values in margin order (top right bottom left). Tokens may be
    // calc() with spaces, so split paren-aware via SplitCssValueTokens if present.
    private static string?[] ExpandInset(string? value)
    {
        var result = new string?[4];
        if (string.IsNullOrWhiteSpace(value)) return result;
        var parts = SplitCssValueTokens(value.Trim());
        if (parts.Count == 0) return result;
        result[0] = parts[0];
        result[1] = parts.Count > 1 ? parts[1] : parts[0];
        result[2] = parts.Count > 2 ? parts[2] : parts[0];
        result[3] = parts.Count > 3 ? parts[3] : result[1];
        return result;
    }

    private static string? CombineGridLonghands(string? start, string? end)
    {
        start = string.IsNullOrWhiteSpace(start) ? null : start.Trim();
        end = string.IsNullOrWhiteSpace(end) ? null : end.Trim();
        if (start is null && end is null) return null;
        if (start is not null && end is not null) return $"{start} / {end}";
        return start ?? $"auto / {end}";
    }

    // CSS `flex` shorthand expansion (CSS Flexbox §7.1). Malformed input leaves the box untouched.
    //   flex: none                  → 0 0 auto
    //   flex: initial               → 0 1 auto
    //   flex: auto                  → 1 1 auto
    //   flex: <number>              → <number> 1 0%   (single-number form; basis literal LOCKED to "0%")
    //   flex: <g> <s>               → <g> <s> 0%
    //   flex: <g> <basis>           → <g> 1 <basis>   (number + length/auto)
    //   flex: <g> <s> <basis>       → <g> <s> <basis>
    private static void ParseFlexShorthand(string value, BoxNode box)
    {
        string v = value.Trim();
        if (v.Length == 0) return;

        if (string.Equals(v, "none", StringComparison.OrdinalIgnoreCase))
        {
            box.FlexGrow = 0f; box.FlexShrink = 0f; box.FlexBasisRaw = "auto";
            return;
        }
        if (string.Equals(v, "auto", StringComparison.OrdinalIgnoreCase))
        {
            box.FlexGrow = 1f; box.FlexShrink = 1f; box.FlexBasisRaw = "auto";
            return;
        }
        if (string.Equals(v, "initial", StringComparison.OrdinalIgnoreCase))
        {
            box.FlexGrow = 0f; box.FlexShrink = 1f; box.FlexBasisRaw = "auto";
            return;
        }

        var parts = v.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        static bool IsNumber(string s) =>
            float.TryParse(s, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out _);

        static float Num(string s) =>
            float.TryParse(s, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float f) ? f : 0f;

        switch (parts.Length)
        {
            case 1:
                if (IsNumber(parts[0]))
                {
                    // flex: <number> → <number> 1 0%  (locked basis literal "0%")
                    box.FlexGrow = Num(parts[0]);
                    box.FlexShrink = 1f;
                    box.FlexBasisRaw = "0%";
                }
                else
                {
                    // single non-number token → flex-basis only (grow 1, shrink 1 per spec)
                    box.FlexGrow = 1f;
                    box.FlexShrink = 1f;
                    box.FlexBasisRaw = parts[0];
                }
                break;

            case 2:
                if (IsNumber(parts[0]) && IsNumber(parts[1]))
                {
                    // <g> <s> → grow shrink, basis 0%
                    box.FlexGrow = Num(parts[0]);
                    box.FlexShrink = Num(parts[1]);
                    box.FlexBasisRaw = "0%";
                }
                else if (IsNumber(parts[0]))
                {
                    // <g> <basis> → grow, shrink 1, basis
                    box.FlexGrow = Num(parts[0]);
                    box.FlexShrink = 1f;
                    box.FlexBasisRaw = parts[1];
                }
                break;

            case 3:
                if (IsNumber(parts[0]) && IsNumber(parts[1]))
                {
                    box.FlexGrow = Num(parts[0]);
                    box.FlexShrink = Num(parts[1]);
                    box.FlexBasisRaw = parts[2];
                }
                break;
        }
    }

    private static string? Lower(string? v)
        => string.IsNullOrWhiteSpace(v) ? null : v.Trim().ToLowerInvariant();

    // Returns `value` when it is one of the allowed keywords; otherwise the supplied fallback
    // (the box's CSS-default). Guarantees a non-null result for non-nullable container props.
    private static string OneOf(string? value, string fallback, params string[] allowed)
    {
        if (value is null) return fallback;
        foreach (var a in allowed)
            if (string.Equals(value, a, StringComparison.Ordinal))
                return value;
        return fallback;
    }

    /// <summary>
    /// Returns true if the CSS color value represents a fully-transparent color that should
    /// not generate a background-fill rectangle in the PDF content stream.
    ///
    /// AngleSharp normalizes CSS 'transparent' to 'rgba(0, 0, 0, 0)' in computed style.
    /// Without this check, those boxes get BackgroundColor = "rgba(0, 0, 0, 0)" and
    /// ParseColor falls back to black (0,0,0), producing a solid black fill over the page.
    /// </summary>
    private static bool IsTransparentColor(string? color)
    {
        if (string.IsNullOrEmpty(color)) return true;
        string c = color.Trim();
        if (c.Equals("transparent", StringComparison.OrdinalIgnoreCase)) return true;
        if (c.Equals("initial", StringComparison.OrdinalIgnoreCase)) return true;

        // AngleSharp normalises CSS transparent to rgba(0, 0, 0, 0) — catch both
        // the canonical form and any whitespace variants.
        if (c.StartsWith("rgba(", StringComparison.OrdinalIgnoreCase))
        {
            // Extract alpha channel (4th component after the last comma)
            int lastComma = c.LastIndexOf(',');
            if (lastComma >= 0)
            {
                ReadOnlySpan<char> alphaSpan = c.AsSpan(lastComma + 1).Trim().TrimEnd(')').Trim();
                if (float.TryParse(alphaSpan, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out float alpha))
                    return alpha == 0f;
            }
        }
        return false;
    }

    // Pitfall 7: percent widths stored as -1f sentinel — resolved during layout, not here
    private static bool IsAuto(string? val) =>
        string.Equals(val?.Trim(), "auto", StringComparison.OrdinalIgnoreCase);

    private static float ParseLength(string? val, float emBase = 12f)
    {
        if (string.IsNullOrWhiteSpace(val) || val == "auto" || val == "normal")
            return 0f;

        if (val.EndsWith('%'))
            return -1f;

        ReadOnlySpan<char> span = val.AsSpan().Trim();

        // rem must be checked before em ("1rem" also ends with "em").
        if (span.EndsWith("rem", StringComparison.OrdinalIgnoreCase))
            return TryParseFloat(span[..^3]) * 16f * (float)Units.PxToPt;
        if (span.EndsWith("px", StringComparison.OrdinalIgnoreCase))
            return TryParseFloat(span[..^2]) * Units.PxToPt;
        if (span.EndsWith("mm", StringComparison.OrdinalIgnoreCase))
            return TryParseFloat(span[..^2]) * Units.MmToPt;
        if (span.EndsWith("cm", StringComparison.OrdinalIgnoreCase))
            return TryParseFloat(span[..^2]) * Units.CmToPt;
        if (span.EndsWith("in", StringComparison.OrdinalIgnoreCase))
            return TryParseFloat(span[..^2]) * Units.InToPt;
        if (span.EndsWith("pt", StringComparison.OrdinalIgnoreCase))
            return TryParseFloat(span[..^2]);
        if (span.EndsWith("em", StringComparison.OrdinalIgnoreCase))
            return TryParseFloat(span[..^2]) * emBase * Units.PxToPt;

        // Bare number: treat as px
        return TryParseFloat(span) * Units.PxToPt;
    }

    /// <summary>
    /// Parses a length with a layout percentage base (in points): plain %
    /// and calc()/min()/max()/clamp() containing % resolve against
    /// <paramref name="percentBasePt"/>. <paramref name="emBasePx"/> is the
    /// element font size in px (the em base inside math functions).
    /// Returns <paramref name="fallback"/> when the value is not a resolvable length.
    /// </summary>
    internal static float ParseLength(string? val, float emBasePx, float percentBasePt, float fallback)
    {
        if (string.IsNullOrWhiteSpace(val))
            return fallback;
        string trimmed = val.Trim();
        if (CssMathEvaluator.ContainsMathFunction(trimmed))
        {
            return CssMathEvaluator.TryEvaluate(
                       trimmed, emBasePx, percentBasePt / Units.PxToPt,
                       out double px, out bool isLength) && isLength
                ? (float)(px * Units.PxToPt)
                : fallback;
        }
        if (trimmed.EndsWith('%'))
        {
            return float.TryParse(trimmed.AsSpan(0, trimmed.Length - 1),
                       System.Globalization.NumberStyles.Float,
                       System.Globalization.CultureInfo.InvariantCulture, out float pct)
                   && float.IsFinite(pct)
                ? percentBasePt * pct / 100f
                : fallback;
        }
        return ParseLength(trimmed, emBasePx * Units.PxToPt);
    }

    /// <summary>Resolves a symbolic raw length against a containing-block size in points.</summary>
    internal static float ResolveSymbolic(string? raw, BoxNode box, float percentBasePt, float fallback) =>
        raw is null ? fallback : ParseLength(raw, box.FontSizePx, percentBasePt, fallback);

    /// <summary>Splits a CSS value on top-level whitespace (paren/quote aware).</summary>
    internal static List<string> SplitCssValueTokens(string value)
    {
        var tokens = new List<string>();
        int depth = 0;
        int start = -1;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '(') depth++;
            else if (c == ')' && depth > 0) depth--;

            if (char.IsWhiteSpace(c) && depth == 0)
            {
                if (start >= 0)
                {
                    tokens.Add(value.Substring(start, i - start));
                    start = -1;
                }
            }
            else if (start < 0)
            {
                start = i;
            }
        }
        if (start >= 0)
            tokens.Add(value[start..]);
        return tokens;
    }

    /// <summary>Internal accessor so <see cref="Boxes.GridTrack"/> reuses the single length parser
    /// (px→pt etc.) for fixed track sizes instead of adding a second parser. "auto"/"normal"/null/% → 0.</summary>
    internal static float ParseLengthPublic(string? val, float emBase = 12f) => ParseLength(val, emBase);

    private static float TryParseFloat(ReadOnlySpan<char> span)
    {
        if (float.TryParse(span, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out float result)
            && float.IsFinite(result))
            return result;
        return 0f;
    }

    // Parse a CSS font-family value into its ordered stack (quoted-aware; see
    // FontFamilyStack). The whole stack is kept for fallback itemization — the first family
    // remains InlineBox.FontFamily for measurement defaults and back-compat. Real templates
    // declare e.g. font-family:"Times New Roman", serif — without quote stripping, the literal
    // quotes leak into BundledFonts.TryGetFallback and the GID map lookup → silent rendering
    // failure (FONT-GID-MAP-MISSING).
    private static IReadOnlyList<string> ParseFontFamilies(string? raw) =>
        FontFamilyStack.Parse(raw);

    private void BuildChildren(IStyledNode node, BlockBox parent)
    {
        string nodeName = node.LocalName?.ToLowerInvariant() ?? "";
        bool isListContainer = nodeName is "ul" or "ol";
        if (isListContainer)
            _listAncestorStack.Push(node);

        var raw = CollectChildren(node);
        parent.Children = NormalizeChildren(raw);

        if (isListContainer)
            _listAncestorStack.Pop();
    }

    private void BuildChildrenWithListMarker(IStyledNode liNode, BlockBox liBox)
    {
        // List indentation comes from the <ul>/<ol> UA padding-left (40px), which now offsets
        // its children; the <li> keeps its own author padding (CSS initial 0).

        // Determine list type and marker text (null = list-style-type:none)
        string? markerText = DetermineListMarker(liNode);

        // Resolve font properties from <li>'s style for the marker.
        // Use IsNullOrEmpty (not ??) because AngleSharp's GetComputedStyle returns "" (not null)
        // when no font-family is cascaded. An empty family would cause the writer to silently
        // skip the marker PositionedElement (FontFamily guard in BuildContentStream).
        float fontSize = ParseLength(liNode.Style.GetValue("font-size")) is float fs and > 0f ? fs : 12f;
        IReadOnlyList<string> fontFamilies = ParseFontFamilies(liNode.Style.GetValue("font-family"));
        string? color = liNode.Style.GetValue("color");

        var markerBox = new InlineBox
        {
            Text = markerText ?? string.Empty,
            FontFamilies = fontFamilies.Count > 0 ? fontFamilies : ["serif"],
            FontSize = fontSize,
            Color = color,
            Source = liNode
        };

        // Build children, then combine marker + children into a single inline flow.
        // If we add marker and children as separate BoxNode siblings of the BlockBox, each
        // InlineBox child is dispatched by BlockLayoutEngine as a separate inline-layout call
        // (separate line). Wrapping them all in one AnonymousBox forces InlineLayoutEngine to
        // lay them out together on the same line: "• Item A".
        var raw = CollectChildren(liNode);
        var normalized = NormalizeChildren(raw);

        // Check whether the children contain any block-level boxes (e.g. nested <p>/<div>).
        // If so, put just the marker into an AnonymousBox and keep the block children as-is,
        // so block structure is preserved. For the common case (plain text <li>) all children
        // are inline and should share the marker's row.
        bool hasBlockChild = normalized.Any(n => n is BlockBox { IsInlineBlock: false } or AnonymousBox or TableBox or FlexContainerBox or GridContainerBox);
        if (hasBlockChild)
        {
            // Marker gets its own anonymous row above the block children — acceptable fallback.
            if (markerText is not null)
            {
                var markerAnon = new AnonymousBox();
                markerAnon.Children.Add(markerBox);
                liBox.Children.Add(markerAnon);
            }
            liBox.Children.AddRange(normalized);
        }
        else
        {
            // All-inline case: combine marker + inline children into one AnonymousBox so they
            // share a single line in InlineLayoutEngine.
            var inlineRow = new AnonymousBox();
            if (markerText is not null) inlineRow.Children.Add(markerBox);
            inlineRow.Children.AddRange(normalized);
            liBox.Children.Add(inlineRow);
        }
    }

    private string? DetermineListMarker(IStyledNode liNode)
    {
        IStyledNode? listAncestor = _listAncestorStack.Count > 0 ? _listAncestorStack.Peek() : null;
        string? type = liNode.Style.GetValue("list-style-type")?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(type))
        {
            // list-style shorthand: pick the type token if present.
            string? shorthand = liNode.Style.GetValue("list-style")?.ToLowerInvariant();
            if (!string.IsNullOrEmpty(shorthand))
                type = shorthand.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault(t => t is "none" or "disc" or "circle" or "square" or "decimal"
                        or "decimal-leading-zero" or "lower-alpha" or "upper-alpha"
                        or "lower-latin" or "upper-latin" or "lower-roman" or "upper-roman");
        }
        bool ordered = string.Equals(listAncestor?.LocalName, "ol", StringComparison.OrdinalIgnoreCase);
        type ??= ordered ? "decimal" : "disc";
        if (type == "none") return null;
        int counter = 1;
        if (ordered && listAncestor is not null)
        {
            if (!_olOrdinalCounters.TryGetValue(listAncestor, out counter)) counter = 0;
            counter++;
            _olOrdinalCounters[listAncestor] = counter;
        }
        return type switch
        {
            "disc" => "\u2022 ",
            "circle" => "\u25e6 ",
            "square" => "\u25aa ",
            "decimal" => $"{counter}. ",
            "decimal-leading-zero" => $"{counter:00}. ",
            "lower-alpha" or "lower-latin" => $"{Alpha(counter).ToLowerInvariant()}. ",
            "upper-alpha" or "upper-latin" => $"{Alpha(counter)}. ",
            "lower-roman" => $"{Roman(counter).ToLowerInvariant()}. ",
            "upper-roman" => $"{Roman(counter)}. ",
            _ => ordered ? $"{counter}. " : "\u2022 ",
        };
    }

    private static string Alpha(int n)
    {
        var sb = new System.Text.StringBuilder();
        while (n > 0) { n--; sb.Insert(0, (char)('A' + n % 26)); n /= 26; }
        return sb.Length == 0 ? "A" : sb.ToString();
    }

    private static string Roman(int n)
    {
        (int Value, string Text)[] table =
            [(1000,"M"),(900,"CM"),(500,"D"),(400,"CD"),(100,"C"),(90,"XC"),(50,"L"),
             (40,"XL"),(10,"X"),(9,"IX"),(5,"V"),(4,"IV"),(1,"I")];
        var sb = new System.Text.StringBuilder();
        foreach (var (value, text) in table)
            while (n >= value) { sb.Append(text); n -= value; }
        return sb.Length == 0 ? "I" : sb.ToString();
    }

    private static IStyledNode? FindListAncestor(IStyledNode node) => null; // not used; stack approach used instead

    // Phase 18: flex children — same collect + normalize as a block container so inline siblings
    // get wrapped consistently. The flex layout algorithm (Plan 03) treats each direct child as a
    // flex item regardless of its box type.
    private void BuildChildren(IStyledNode node, FlexContainerBox parent)
    {
        var raw = BlockifyItems(CollectChildren(node));
        parent.Children = NormalizeChildren(raw);
    }

    // Phase 19: grid children — same collect + normalize as a block container so inline siblings
    // get wrapped consistently. The grid layout algorithm (Plan 03) treats each direct child as a
    // grid item regardless of its box type.
    private void BuildChildren(IStyledNode node, GridContainerBox parent)
    {
        var raw = BlockifyItems(CollectChildren(node));
        parent.Children = NormalizeChildren(raw);
    }

    // CSS Display 3 §2.7: flex and grid items are blockified, so an inline-block child is an
    // ordinary block-level item of the container, not an atomic inline.
    private static List<BoxNode> BlockifyItems(List<BoxNode> children)
    {
        foreach (BoxNode child in children)
            if (child is BlockBox { IsInlineBlock: true } item)
                item.IsInlineBlock = false;
        return children;
    }

    private void BuildChildren(IStyledNode node, TableCellBox parent)
    {
        var raw = CollectChildren(node);
        parent.Children = NormalizeChildren(raw);
    }

    private void BuildChildren(IStyledNode node, TableBox parent)
    {
        parent.Children = CollectChildren(node);
    }

    private void BuildChildren(IStyledNode node, TableRowGroupBox parent)
    {
        parent.Children = CollectChildren(node);
    }

    private void BuildChildren(IStyledNode node, TableRowBox parent)
    {
        parent.Children = CollectChildren(node);
    }

    private List<BoxNode> CollectChildren(IStyledNode node)
    {
        var children = node.Children;
        var result = new List<BoxNode>(children.Count);
        bool hasElementChild = false;
        for (int i = 0; i < children.Count; i++)
            if (!children[i].IsText) { hasElementChild = true; break; }

        IStyledNode? prevNode = null;
        BoxNode? prevBox = null;
        bool whitespaceSincePrev = false;
        for (int i = 0; i < children.Count; i++)
        {
            var child = children[i];
            // G7b: drop whitespace-only text nodes when mixed with element children (CSS inter-
            // element whitespace). Keep all non-empty text nodes; whitespace-only text between
            // block siblings is insignificant per CSS spec. Between inline siblings it still
            // separates their words, which is remembered for the glue check below.
            if (child.IsText && hasElementChild &&
                string.IsNullOrWhiteSpace(child.TextContent))
            {
                whitespaceSincePrev = true;
                continue;
            }

            var boxNode = BuildNode(child);
            if (boxNode != null)
            {
                if (prevNode != null && prevBox != null && !whitespaceSincePrev
                    && prevBox.IsInlineLevel && boxNode.IsInlineLevel
                    && EndsWithText(prevNode.TextContent) && StartsWithText(child.TextContent))
                    MarkGlued(boxNode);
                result.Add(boxNode);
                prevNode = child;
                prevBox = boxNode;
                whitespaceSincePrev = false;
            }
        }
        return result;
    }

    // CSS white space (CSS 2.1 §16.6): U+00A0 is not white space and does glue words.
    private static bool IsCssWhitespace(char c) => c is ' ' or '\t' or '\n' or '\r' or '\f';

    private static bool EndsWithText(string? text) => !string.IsNullOrEmpty(text) && !IsCssWhitespace(text[^1]);

    private static bool StartsWithText(string? text) => !string.IsNullOrEmpty(text) && !IsCssWhitespace(text[0]);

    // The glue belongs to the first word of the box: for an inline element with children, that
    // word lives in its first descendant run.
    private static void MarkGlued(BoxNode box)
    {
        box.GlueBefore = true;
        if (box is InlineBox { Text: null, Children.Count: > 0 } container)
            MarkGlued(container.Children[0]);
    }

    // Phase 15: copy the transform group onto every descendant so the writer transforms the block
    // and its text as a rigid group. Does not overwrite a descendant that established its own transform.
    private static void PropagateTransformGroup(BoxNode node, TransformGroup group)
    {
        foreach (var child in node.Children)
        {
            if (child.TransformGroup is not null)
                continue;
            child.TransformGroup = group;
            PropagateTransformGroup(child, group);
        }
    }

    // Phase 15: parse a CSS transform value into a pivot-composed 2×3 affine matrix [a,b,c,d,e,f].
    // CSS functions compose left-to-right: each function maps to a 2×3 matrix; successive multiply
    // yields one composed matrix (RESEARCH Q3 A4). The pivot is the box-center in layout coordinates,
    // but at parse time the box rect is not yet resolved, so the pivot composition is DEFERRED to the
    // writer (same as Phase 14's rotationPivots approach). This method returns the CSS-space composed
    // matrix WITHOUT pivot composition; the writer applies T(px,py)*M*T(-px,-py) when resolving
    // TransformGroup.Matrix for the cm/Tm emission.
    //
    // Note: the plan specifies storing the pivot-composed matrix at parse time (D-03), but since the
    // box rect is not available here (ResolveCssProperties receives the style, not the final rect),
    // the pivot composition is correctly deferred to the writer — matching Phase 14's approach (P5).
    // The writer's pivot loop (HasTransform: true sentinel) computes px/py in PDF coords and the
    // TransformFor function reads the raw CSS-space matrix and applies RotMatrix-equivalent math.
    // Actually: to match the plan's intent of composing at parse time, we store the CSS-space composed
    // matrix (without pivot). The writer applies the pivot + PDF y-flip exactly as Phase 14 did.
    //
    // Returns false on any unrecognized function or non-parseable args (fail-safe; policy gate is loud).
    private static bool TryParseTransformMatrix(string transform, out double[] matrix)
    {
        matrix = [1, 0, 0, 1, 0, 0]; // identity
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        var ns = System.Globalization.NumberStyles.Any;

        // Tokenize: find each name(args) function token.
        int pos = 0;
        string s = transform.Trim();
        bool anyFound = false;
        double[] composed = [1, 0, 0, 1, 0, 0];

        while (pos < s.Length)
        {
            // Skip whitespace between tokens.
            while (pos < s.Length && char.IsWhiteSpace(s[pos]))
                pos++;
            if (pos >= s.Length) break;

            // Find function name: word chars up to '('.
            int nameStart = pos;
            while (pos < s.Length && s[pos] != '(')
                pos++;
            if (pos >= s.Length)
                return false; // no opening paren → malformed

            string funcName = s[nameStart..pos].Trim();
            if (string.IsNullOrEmpty(funcName))
                return false;

            pos++; // consume '('

            // Find matching ')'.
            int argsStart = pos;
            while (pos < s.Length && s[pos] != ')')
                pos++;
            if (pos >= s.Length)
                return false; // no closing paren

            string args = s[argsStart..pos].Trim();
            pos++; // consume ')'

            // Map function name to a 2×3 matrix.
            double[] m;
            if (!TryFunctionMatrix(funcName, args, ns, ci, out m))
                return false;

            composed = Multiply(composed, m);
            anyFound = true;
        }

        if (!anyFound) return false;
        matrix = composed;
        return true;
    }

    // Maps one CSS transform function name + args string to a 2×3 matrix [a,b,c,d,e,f].
    // Returns false if the function name is unrecognized or the args cannot be parsed.
    private static bool TryFunctionMatrix(
        string name, string args,
        System.Globalization.NumberStyles ns,
        System.Globalization.CultureInfo ci,
        out double[] m)
    {
        m = [1, 0, 0, 1, 0, 0];

        // Parse comma-or-whitespace-separated numeric args, stripping CSS units.
        static bool ParseNum(string raw, System.Globalization.NumberStyles ns2,
            System.Globalization.CultureInfo ci2, out double val)
        {
            raw = raw.Trim();
            // Strip known CSS length/angle units (deg/rad/grad/turn/px/%)
            foreach (string unit in new[] { "deg", "grad", "turn", "rad", "px", "%" })
            {
                if (raw.EndsWith(unit, StringComparison.OrdinalIgnoreCase))
                {
                    raw = raw[..^unit.Length].TrimEnd();
                    break;
                }
            }
            return double.TryParse(raw, ns2, ci2, out val);
        }

        // Split args by comma (CSS transform args are comma-separated).
        string[] parts = args.Split(',');

        switch (name.ToLowerInvariant())
        {
            case "translate":
            {
                if (parts.Length < 1 || !ParseNum(parts[0], ns, ci, out double tx)) return false;
                double ty = 0;
                if (parts.Length >= 2 && !ParseNum(parts[1], ns, ci, out ty)) return false;
                m = [1, 0, 0, 1, tx, ty];
                return true;
            }
            case "translatex":
            {
                if (parts.Length < 1 || !ParseNum(parts[0], ns, ci, out double tx)) return false;
                m = [1, 0, 0, 1, tx, 0];
                return true;
            }
            case "translatey":
            {
                if (parts.Length < 1 || !ParseNum(parts[0], ns, ci, out double ty)) return false;
                m = [1, 0, 0, 1, 0, ty];
                return true;
            }
            case "scale":
            {
                if (parts.Length < 1 || !ParseNum(parts[0], ns, ci, out double sx)) return false;
                double sy = sx; // scale(s) means uniform scale
                if (parts.Length >= 2 && !ParseNum(parts[1], ns, ci, out sy)) return false;
                m = [sx, 0, 0, sy, 0, 0];
                return true;
            }
            case "scalex":
            {
                if (parts.Length < 1 || !ParseNum(parts[0], ns, ci, out double sx)) return false;
                m = [sx, 0, 0, 1, 0, 0];
                return true;
            }
            case "scaley":
            {
                if (parts.Length < 1 || !ParseNum(parts[0], ns, ci, out double sy)) return false;
                m = [1, 0, 0, sy, 0, 0];
                return true;
            }
            case "rotate":
            {
                if (parts.Length < 1 || !TryParseAngleDeg(parts[0].Trim(), ns, ci, out double angleDeg)) return false;
                double phi = angleDeg * Math.PI / 180.0; // CSS CW positive; writer negates for PDF y-up
                double cosA = Math.Cos(phi), sinA = Math.Sin(phi);
                m = [cosA, sinA, -sinA, cosA, 0, 0];
                return true;
            }
            case "skew":
            {
                if (parts.Length < 1 || !TryParseAngleDeg(parts[0].Trim(), ns, ci, out double ax)) return false;
                double ay = 0;
                if (parts.Length >= 2 && !TryParseAngleDeg(parts[1].Trim(), ns, ci, out ay)) return false;
                m = [1, Math.Tan(ay * Math.PI / 180.0), Math.Tan(ax * Math.PI / 180.0), 1, 0, 0];
                return true;
            }
            case "skewx":
            {
                if (parts.Length < 1 || !TryParseAngleDeg(parts[0].Trim(), ns, ci, out double ax)) return false;
                m = [1, 0, Math.Tan(ax * Math.PI / 180.0), 1, 0, 0];
                return true;
            }
            case "skewy":
            {
                if (parts.Length < 1 || !TryParseAngleDeg(parts[0].Trim(), ns, ci, out double ay)) return false;
                m = [1, Math.Tan(ay * Math.PI / 180.0), 0, 1, 0, 0];
                return true;
            }
            case "matrix":
            {
                if (parts.Length != 6) return false;
                double ma, mb, mc, md, me, mf;
                if (!ParseNum(parts[0], ns, ci, out ma)) return false;
                if (!ParseNum(parts[1], ns, ci, out mb)) return false;
                if (!ParseNum(parts[2], ns, ci, out mc)) return false;
                if (!ParseNum(parts[3], ns, ci, out md)) return false;
                if (!ParseNum(parts[4], ns, ci, out me)) return false;
                if (!ParseNum(parts[5], ns, ci, out mf)) return false;
                m = [ma, mb, mc, md, me, mf];
                return true;
            }
            default:
                return false; // unknown function → fail-safe (policy rejects it loud)
        }
    }

    // Parse a CSS angle value (with unit: deg/rad/grad/turn) and return degrees.
    // Returns false if unparseable.
    private static bool TryParseAngleDeg(string raw,
        System.Globalization.NumberStyles ns,
        System.Globalization.CultureInfo ci,
        out double degrees)
    {
        degrees = 0;
        raw = raw.Trim();
        if (raw.EndsWith("grad", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(raw.AsSpan(0, raw.Length - 4), ns, ci, out double g))
        { degrees = g * 0.9; return true; }
        if (raw.EndsWith("turn", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(raw.AsSpan(0, raw.Length - 4), ns, ci, out double t))
        { degrees = t * 360.0; return true; }
        if (raw.EndsWith("rad", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(raw.AsSpan(0, raw.Length - 3), ns, ci, out double r))
        { degrees = r * 180.0 / Math.PI; return true; }
        if (raw.EndsWith("deg", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(raw.AsSpan(0, raw.Length - 3), ns, ci, out double d))
        { degrees = d; return true; }
        if (double.TryParse(raw, ns, ci, out double bare))
        { degrees = bare; return true; }
        return false;
    }

    // Left-to-right 2×3 affine matrix composition (RESEARCH Q3).
    // m = [a, b, c, d, e, f] representing the homogeneous 3×3:
    //   | a c e |
    //   | b d f |
    //   | 0 0 1 |
    // Result = m1 * m2 (m1 applied first, m2 second in CSS left-to-right convention).
    private static double[] Multiply(double[] m1, double[] m2)
    {
        return [
            m1[0] * m2[0] + m1[2] * m2[1],
            m1[1] * m2[0] + m1[3] * m2[1],
            m1[0] * m2[2] + m1[2] * m2[3],
            m1[1] * m2[2] + m1[3] * m2[3],
            m1[0] * m2[4] + m1[2] * m2[5] + m1[4],
            m1[1] * m2[4] + m1[3] * m2[5] + m1[5]
        ];
    }

    // Inherited inline text properties (font-family/size/weight/style, color, line-height,
    // text-decoration, text-transform, white-space, word-break). Shared by element InlineBoxes
    // (via ResolveCssProperties) and text-node InlineBoxes, whose computed style is the
    // inherited subset of the parent element (CSS 2.1 §6.2).
    private static void ApplyInlineTextStyle(IComputedStyle style, InlineBox inline, float fontSize)
    {
        // AngleSharp's GetComputedStyle returns "" (not null) when font-family is not cascaded.
        // Guard against both null and empty so the box keeps its default "serif" in that case,
        // which the writer recognises. An empty FontFamily causes OwnedPdfWriter to silently
        // skip the element (FontFamily guard at line ~671). See BuildChildrenWithListMarker
        // for the same pattern applied to list markers.
        IReadOnlyList<string> fontFamilies = ParseFontFamilies(style.GetValue("font-family"));
        if (fontFamilies.Count > 0) inline.FontFamilies = fontFamilies;
        inline.FontSize = fontSize;

        // G18: inline.Bold was already initialised by the shared code above (which handles
        // the UA bold default for h1-h6 and explicit author declarations). Only override here
        // when the computed style provides a non-empty explicit value for this inline box
        // itself (e.g. <strong> has font-weight:bold in UA; explicit "normal" overrides UA).
        var fontWeight = style.GetValue("font-weight");
        if (!string.IsNullOrEmpty(fontWeight))
            inline.Bold = fontWeight is "bold" or "bolder"
                || (int.TryParse(fontWeight, out int weight) && weight >= 700);

        var fontStyle = style.GetValue("font-style");
        inline.Italic = fontStyle is "italic" or "oblique";

        inline.Color = style.GetValue("color");

        var verticalAlign = style.GetValue("vertical-align");
        if (!string.IsNullOrWhiteSpace(verticalAlign)) inline.VerticalAlign = verticalAlign;

        // line-height: normal/null → 1.0f; unitless → factor; px → factor relative to fontSize; % → /100.
        // Negative values are invalid (CSS 2.1 §10.8.1) and ignored, keeping 'normal'.
        var lineHeightVal = style.GetValue("line-height");
        if (!string.IsNullOrEmpty(lineHeightVal) && lineHeightVal != "normal")
        {
            ReadOnlySpan<char> lhSpan = lineHeightVal.AsSpan().Trim();
            if (lhSpan is "0" or "0px" or "0pt" or "0%")
                inline.LineHeightFactor = 0f;
            else if (lhSpan.EndsWith("px", StringComparison.Ordinal))
            {
                float px = TryParseFloat(lhSpan[..^2]);
                float ptVal = px * (float)Units.PxToPt;
                if (fontSize > 0f && ptVal > 0f) inline.LineHeightFactor = ptVal / fontSize;
            }
            else if (lhSpan.EndsWith("%", StringComparison.Ordinal))
            {
                float pct = TryParseFloat(lhSpan[..^1]);
                if (pct > 0f) inline.LineHeightFactor = pct / 100f;
            }
            else if (float.TryParse(lhSpan, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float factor) && factor > 0f)
            {
                inline.LineHeightFactor = factor;
            }
        }

        // text-decoration: only overwrite if the CSS cascade provides a non-empty value.
        // An empty string from AngleSharp's GetComputedStyle must not clear a value that was
        // set explicitly by CreateBox (e.g. for <u>, <s>, <del> elements).
        var textDecoration = style.GetValue("text-decoration");
        if (!string.IsNullOrEmpty(textDecoration))
            inline.TextDecoration = textDecoration.Trim().ToLowerInvariant();

        var textTransform = style.GetValue("text-transform")?.Trim().ToLowerInvariant();
        if (textTransform is "uppercase" or "lowercase" or "capitalize")
            inline.TextTransform = textTransform;

        var visibility = style.GetValue("visibility")?.Trim().ToLowerInvariant();
        if (visibility is "visible" or "hidden" or "collapse")
            inline.Visibility = visibility;

        var whiteSpace = style.GetValue("white-space");
        if (!string.IsNullOrEmpty(whiteSpace) && whiteSpace is "pre-wrap" or "pre-line" or "nowrap")
        {
            // Don't overwrite a CreateBox-set "nowrap" (from <nobr>) with a weaker value
            if (inline.WhiteSpace != "nowrap" || whiteSpace == "nowrap")
                inline.WhiteSpace = whiteSpace;
        }

        // Phase 12.4: parse word-break / overflow-wrap / word-wrap.
        // All three CSS properties produce character-break behavior on overflow; we
        // normalize to two values: "break-all" (always break) or "break-word" (break only
        // when a token would otherwise overflow the line). word-break has highest precedence.
        string? wb = null;
        var wordBreak = style.GetValue("word-break");
        if (!string.IsNullOrEmpty(wordBreak))
        {
            wb = wordBreak switch
            {
                "break-all" => "break-all",
                "break-word" => "break-word",
                _ => null,
            };
        }
        if (wb is null)
        {
            var overflowWrap = style.GetValue("overflow-wrap");
            if (string.IsNullOrEmpty(overflowWrap))
                overflowWrap = style.GetValue("word-wrap"); // legacy alias
            if (!string.IsNullOrEmpty(overflowWrap) && overflowWrap is "break-word" or "anywhere")
                wb = "break-word";
        }
        if (wb is not null)
            inline.WordBreak = wb;
    }

    // G18: CSS inheritance for font-weight and text-transform.
    // Walks the subtree rooted at 'node' and copies 'Bold'/'TextTransform'/'WordBreak'/'WhiteSpace'
    // onto each InlineBox descendant that has not had an explicit author override.
    // The owned cascade already inherits these properties (CSS 2.1 §6.2), so a box whose own
    // computed style carries the property keeps its value: an explicit font-weight:normal inside
    // a bold block must stay normal. Propagation only fills boxes the cascade left without one
    // (e.g. synthetic boxes, or a computed style that does not resolve the property).
    private static void PropagateInheritedTextProps(BoxNode node, bool parentBold, string? parentTextTransform, string? parentWordBreak = null, string? parentWhiteSpace = null, BoxNode? parentBox = null)
    {
        foreach (var child in node.Children)
        {
            if (child is InlineBox inlineChild)
            {
                // Apply parent's Bold only if the child still carries the default (false)
                // and its computed style has no font-weight of its own.
                if (!inlineChild.Bold && parentBold && !HasComputed(inlineChild, "font-weight"))
                    inlineChild.Bold = true;
                // Apply parent's TextTransform only if the child has none set.
                if (inlineChild.TextTransform == null && parentTextTransform != null)
                    inlineChild.TextTransform = parentTextTransform;
                // Phase 12.4b: same selective-override pattern for word-break.
                if (inlineChild.WordBreak == null && parentWordBreak != null)
                    inlineChild.WordBreak = parentWordBreak;
                // G29: same selective-override pattern for white-space (don't weaken a
                // <nobr>-set "nowrap" — only fill when the child has none).
                if (inlineChild.WhiteSpace == null && parentWhiteSpace != null
                    && !HasComputed(inlineChild, "white-space"))
                    inlineChild.WhiteSpace = parentWhiteSpace;
                if (parentBox != null)
                {
                    inlineChild.TextOverflow ??= parentBox.TextOverflow;
                    inlineChild.Overflow ??= parentBox.Overflow;
                    if (inlineChild.Orphans == 0) inlineChild.Orphans = parentBox.Orphans;
                    if (inlineChild.Widows == 0) inlineChild.Widows = parentBox.Widows;
                    inlineChild.Direction ??= parentBox.Direction;
                    inlineChild.UnicodeBidi ??= parentBox.UnicodeBidi;
                }

                // An inline element with children (nested inline styles) passes its own
                // effective values on to them.
                if (inlineChild.Children.Count > 0)
                    PropagateInheritedTextProps(inlineChild, inlineChild.Bold,
                        inlineChild.TextTransform, inlineChild.WordBreak, inlineChild.WhiteSpace, inlineChild);
            }
            else
            {
                // Recurse through anonymous boxes and nested blocks so that deeply nested
                // text-node InlineBoxes also receive the inherited values.
                // Effective inherited value for the child itself (may refine parent's):
                bool childBold = HasComputed(child, "font-weight") ? child.Bold : child.Bold || parentBold;
                string? childTextTransform = child.TextTransform ?? parentTextTransform;
                string? childWordBreak = child.WordBreak ?? parentWordBreak;
                string? childWhiteSpace = child.WhiteSpace
                    ?? (HasComputed(child, "white-space") ? null : parentWhiteSpace);
                if (parentBox != null)
                {
                    child.TextOverflow ??= parentBox.TextOverflow;
                    child.Overflow ??= parentBox.Overflow;
                    if (child.Orphans == 0) child.Orphans = parentBox.Orphans;
                    if (child.Widows == 0) child.Widows = parentBox.Widows;
                    child.Direction ??= parentBox.Direction;
                    child.UnicodeBidi ??= parentBox.UnicodeBidi;
                }
                PropagateInheritedTextProps(child, childBold, childTextTransform, childWordBreak, childWhiteSpace, child);
            }
        }
    }

    private static bool HasComputed(BoxNode box, string property) =>
        !string.IsNullOrEmpty(box.Source?.Style.GetValue(property));

    // An inline element's non-inherited decorations still paint over its descendants' text
    // (CSS 2.1 §16.3.1 text-decoration, §14.2 background of the inline box) and a link covers
    // all of its content. Copy them onto descendant runs that do not set their own.
    private static void PropagateInlineContainerProps(InlineBox container)
    {
        foreach (BoxNode child in container.Children)
        {
            if (child is InlineBox run)
            {
                if (run.TextDecoration is null or "none" && container.TextDecoration is not null)
                    run.TextDecoration = container.TextDecoration;
                run.LinkHref ??= container.LinkHref;
                run.BackgroundColor ??= container.BackgroundColor;
                if (run.Children.Count > 0)
                    PropagateInlineContainerProps(run);
            }
        }
    }

    /// <summary>
    /// Reads word-break/overflow-wrap/word-wrap from the owned computed style.
    /// Returns normalized "break-all" | "break-word" | null. word-break takes precedence;
    /// overflow-wrap and the legacy word-wrap alias collapse to "break-word" when their value
    /// is "break-word" or "anywhere".
    /// </summary>
    private static string? ResolveWordBreakWithFallback(BoxNode box, IComputedStyle style)
    {
        string? Read(string prop)
        {
            var v = style.GetValue(prop);
            return string.IsNullOrEmpty(v) ? null : v.Trim().ToLowerInvariant();
        }

        var wb = Read("word-break");
        if (wb is "break-all") return "break-all";
        if (wb is "break-word") return "break-word";

        var ow = Read("overflow-wrap") ?? Read("word-wrap");
        if (ow is "break-word" or "anywhere") return "break-word";
        return null;
    }

    // Reads white-space from the owned computed style. Only the values the inline layout engine
    // acts on are returned; anything else collapses to null (default wrapping).
    private static string? ResolveWhiteSpaceWithFallback(BoxNode box, IComputedStyle style)
    {
        var v = style.GetValue("white-space");
        v = v?.Trim().ToLowerInvariant();
        return v is "nowrap" or "pre-wrap" or "pre-line" ? v : null;
    }

    // CSS 2.1 §9.2.1: wrap inline siblings in AnonymousBox when block-level siblings are present.
    // ReplacedBox (e.g. <img>) is block-level for purposes of this normalization — otherwise an
    // <img> sibling to <p> blocks gets wrapped in AnonymousBox, dispatched to InlineLayoutEngine,
    // which cannot render ReplacedBox and emits nothing (silent drop). G26 fix (Phase 12.2).
    private static List<BoxNode> NormalizeChildren(List<BoxNode> children)
    {
        bool hasBlockLevel = false;
        foreach (var child in children)
        {
            if (child is BlockBox { IsInlineBlock: false } or AnonymousBox or TableBox or ReplacedBox or SvgBox or FlexContainerBox or GridContainerBox)
            {
                hasBlockLevel = true;
                break;
            }
        }

        if (!hasBlockLevel)
            return children;

        var result = new List<BoxNode>(children.Count);
        var pendingInline = new List<BoxNode>();

        foreach (var child in children)
        {
            if (child is BlockBox { IsInlineBlock: false } or AnonymousBox or TableBox or ReplacedBox or SvgBox or FlexContainerBox or GridContainerBox)
            {
                if (pendingInline.Count > 0)
                {
                    var anonBox = new AnonymousBox();
                    anonBox.Children.AddRange(pendingInline);
                    result.Add(anonBox);
                    pendingInline.Clear();
                }
                result.Add(child);
            }
            else
            {
                pendingInline.Add(child);
            }
        }

        if (pendingInline.Count > 0)
        {
            var anonBox = new AnonymousBox();
            anonBox.Children.AddRange(pendingInline);
            result.Add(anonBox);
        }

        return result;
    }
}
