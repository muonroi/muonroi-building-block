namespace Muonroi.Pdf.Internal.Layout;

internal sealed class BlockLayoutEngine
{
    internal InlineLayoutEngine InlineEngine { get; }
    private InlineLayoutEngine _inlineEngine => InlineEngine;

    public BlockLayoutEngine()
    {
        // The inline engine lays out inline-block content through this block engine.
        InlineEngine = new InlineLayoutEngine { BlockEngine = this };
    }

    // Set by LayoutEngine after TableLayoutEngine is constructed (avoids circular ctor dependency).
    internal TableLayoutEngine? TableEngine { get; set; }

    // Set by LayoutEngine after FlexLayoutEngine is constructed (same post-construction
    // pattern as TableEngine — breaks the BlockLayoutEngine ↔ FlexLayoutEngine ctor cycle).
    internal FlexLayoutEngine? FlexEngine { get; set; }

    // Set by LayoutEngine after GridLayoutEngine is constructed (same post-construction pattern as
    // FlexEngine/TableEngine — breaks the BlockLayoutEngine ↔ GridLayoutEngine ctor cycle).
    internal GridLayoutEngine? GridEngine { get; set; }

    // CSS 2.1 §8.3.1: max(positives) + min(negatives) handles mixed-sign margins.
    internal static float CollapseMargins(float a, float b)
    {
        float pos = MathF.Max(MathF.Max(a, b), 0f);
        float neg = MathF.Min(MathF.Min(a, b), 0f);
        return pos + neg;
    }

    // BFC roots prevent margin collapse across their boundary.
    internal static bool IsBfcRoot(BoxNode box)
    {
        if (box is TableCellBox) return true;
        if (box.Display == "inline-block") return true;
        // CSS 2.1 §9.5: floated elements establish a new BFC (TD3).
        if (!string.IsNullOrEmpty(box.FloatValue) && box.FloatValue != "none") return true;
        var overflow = box.Source?.Style?.GetValue("overflow");
        if (overflow is "hidden" or "scroll" or "auto") return true;
        // Root element: BlockBox at depth 0 has no parent — caller passes root directly
        return false;
    }

    /// <summary>
    /// Lay out <paramref name="box"/> in a BFC. Returns the height consumed.
    /// Appends <see cref="PositionedElement"/> entries to <paramref name="output"/>.
    /// Pass <c>widthIsBorderBox</c> when the caller has already solved the box's border-box width into
    /// <see cref="BoxNode.Width"/> (flex/grid items, floats); table cells are always treated this way.
    /// Otherwise an explicit CSS width is the content width (CSS 2.1 §10.2, content-box).
    /// </summary>
    public float Layout(BoxNode box, LayoutContext context, List<PositionedElement> output, int pageIndex,
        bool isRoot = false, bool widthIsBorderBox = false, bool heightIsBorderBox = false)
    {
        // Symbolic height (plain % or calc with %): resolves only against a
        // definite containing-block height; otherwise it computes to auto.
        if (box.HeightRaw is not null)
        {
            box.Height = context.ContainingHeight > 0f
                ? BoxTreeBuilder.ResolveSymbolic(box.HeightRaw, box, context.ContainingHeight, -1f)
                : -1f;
        }
        // widthIsBorderBox: caller pre-solved the border-box width into box.Width
        // (flex/grid/float/absolute/table cell). Otherwise ResolveWidth returns the
        // content width, honouring box-sizing for author widths.
        float availableWidth = widthIsBorderBox || box is TableCellBox
            ? box.Width > 0f
                ? MathF.Max(0f, box.Width - box.HorizontalExtras)
                : BoxTreeBuilder.IsSymbolicLength(box.WidthRaw)
                    ? ResolveWidth(box, context)
                    : MathF.Max(0f, context.AvailableWidth - box.HorizontalExtras)
            : ResolveWidth(box, context);

        // context.ContentOriginX is this box's own content-left edge when the caller positioned it
        // (block children via DispatchLayout, table cells, flex/grid items); the root falls back
        // to the page margin.
        float contentX = context.ContentOriginX > 0f
            ? context.ContentOriginX
            : context.PageMarginLeftPt + box.MarginLeft + box.BorderLeft + box.PaddingLeft;
        float contentY = context.CurrentY + box.PaddingTop + box.BorderTop;

        // A static clipping wrapper is only a fallback when no positioning ancestor exists.
        bool isContainingBlock = box.Width > 0f && box.Height > 0f &&
            (box.Position == "relative" || (context.ContainingBlockRect is null &&
                box.Overflow is "hidden" or "scroll" or "auto"));
        Rect? savedContainingBlock = context.ContainingBlockRect;

        // Empty-block collapse (CSS 2.1 §8.3.1 case 3): no children + no border/padding/min-height → height 0
        if (box.Children.Count == 0 && box.PaddingTop + box.PaddingBottom + box.BorderTop + box.BorderBottom == 0f && box.Height <= 0f && box.AspectRatio <= 0f)
            return 0f;

        float childY = contentY;
        float prevMarginBottom = 0f;
        bool firstChild = true;
        bool bfcRoot = isRoot || IsBfcRoot(box);

        var childContext = new LayoutContext
        {
            PageWidth = context.PageWidth,
            PageHeight = context.PageHeight,
            AvailableWidth = availableWidth,
            CurrentY = childY,
            CurrentPageIndex = context.CurrentPageIndex,
            TotalPages = context.TotalPages,
            TextMetrics = context.TextMetrics,
            PageMargins = context.PageMargins,
            TextAlign = box.TextAlign ?? context.TextAlign,  // inherit text-align from container
            ContainingBlockRect = context.ContainingBlockRect,  // propagate from parent by default
            ContainingHeight = box.Height > 0f
                ? heightIsBorderBox ? MathF.Max(0f, box.Height - box.VerticalExtras)
                : box.SpecifiedHeightToContent(box.Height)
                : -1f,
            ContentOriginX = context.ContentOriginX,  // Fix A2: propagate cell origin into nested blocks
            TableHeaders = context.TableHeaders,  // Share table header list so PaginationEngine sees nested <thead> groups
            RepeatRows = context.RepeatRows
        };

        // If this box is a containing block, set it on the child context now.
        if (isContainingBlock)
            childContext.ContainingBlockRect = new Rect(contentX, contentY, box.Width, box.Height);

        // Deferred abs-pos list for post-normal-flow placement (CSS 2.1 §9.6).
        var deferredAbsPos = new List<(BoxNode Child, Rect ContainingBlock, float StaticX, float Width)>();

        // Float accumulator: reset when entering a BFC root; propagate from parent otherwise.
        // A fresh formatting context owns its exclusions. Descendants share the parent list.
        if (!bfcRoot)
            childContext.Exclusions = context.Exclusions;

        // G7b: batch consecutive inline children (InlineBox / LineBreakBox) into a single
        // AnonymousBox so InlineLayoutEngine receives them as one flow, not separate calls.
        // Without batching, each InlineBox child dispatched individually produces its own
        // line — breaking mixed text+element content like <p>Mã lô: <a>X</a></p>.
        var effectiveChildren = BatchInlineChildren(box.Children);

        for (int i = 0; i < effectiveChildren.Count; i++)
        {
            var child = effectiveChildren[i];
            ResolveSymbolicBoxModel(child, availableWidth);
            float childMarginTop = child.MarginTop;

            if (firstChild && !bfcRoot)
            {
                // Case 2: parent-child collapse — parent has no top border/padding separating margins
                if (box.PaddingTop + box.BorderTop == 0f)
                    childMarginTop = 0f; // parent's own MarginTop subsumes this
            }
            else if (!firstChild)
            {
                // Case 1: adjacent sibling collapse — gap = max(prevMb, childMt), not sum
                float collapsed = CollapseMargins(prevMarginBottom, childMarginTop);
                childY += collapsed;
                childMarginTop = 0f;
            }

            // CSS 2.1 §9.5.2: clear handling — advance childY past float bottoms.
            // W7: read from FloatPlacementSolver.ClearY instead of cursor fields.
            if (child.ClearValue is "both" or "left")
                childY = MathF.Max(childY, FloatPlacementSolver.ClearY(FloatSide.Left, childContext.Exclusions));
            if (child.ClearValue is "both" or "right")
                childY = MathF.Max(childY, FloatPlacementSolver.ClearY(FloatSide.Right, childContext.Exclusions));

            childContext.CurrentY = childY + childMarginTop;
            float childHeight = DispatchLayout(child, childContext, output, pageIndex, deferredAbsPos);

            prevMarginBottom = child.MarginBottom;
            // childContext.CurrentY was advanced to (childStart + childHeight) inside DispatchLayout
            childY = childContext.CurrentY;
            firstChild = false;
        }

        // Float container height contribution: container must enclose its floated children.
        // W8: use exclusions list instead of cursor fields.
        float floatBottom = childContext.Exclusions.Count > 0
            ? childContext.Exclusions.Max(e => e.Bottom)
            : childY;
        if (floatBottom > childY) childY = floatBottom;

        // If height is explicit, use it; otherwise use computed content height. Padding and
        // border are added once, in the return below.
        float contentHeight = box.Height > 0f
            ? heightIsBorderBox ? MathF.Max(0f, box.Height - box.VerticalExtras)
              : box.SpecifiedHeightToContent(box.Height)
            : box.AspectRatio > 0f && (box.Width > 0f || BoxTreeBuilder.IsSymbolicLength(box.WidthRaw) || widthIsBorderBox)
                ? MathF.Max(childY - contentY,
                    box.IsBorderBox
                        ? MathF.Max(0f, (availableWidth + box.HorizontalExtras) / box.AspectRatio - box.VerticalExtras)
                        : availableWidth / box.AspectRatio)
            : childY - contentY;

        // min/max-height clamps (symbolic forms resolve against the
        // containing-block height; without one they do not apply).
        float maxHeight = box.MaxHeightRaw is not null && context.ContainingHeight > 0f
            ? BoxTreeBuilder.ResolveSymbolic(box.MaxHeightRaw, box, context.ContainingHeight, -1f)
            : box.MaxHeight;
        float minHeight = box.MinHeightRaw is not null && context.ContainingHeight > 0f
            ? BoxTreeBuilder.ResolveSymbolic(box.MinHeightRaw, box, context.ContainingHeight, -1f)
            : box.MinHeight;
        if (maxHeight >= 0f) contentHeight = MathF.Min(contentHeight, box.SpecifiedHeightToContent(maxHeight));
        if (minHeight >= 0f) contentHeight = MathF.Max(contentHeight, box.SpecifiedHeightToContent(minHeight));

        // Post-normal-flow: resolve deferred abs-pos children (CSS 2.1 §9.6).
        foreach (var (absChild, cb, staticX, dispatchWidth) in deferredAbsPos)
        {
            float resolvedLeft = ResolvePositionOffset(absChild.LeftRaw, cb.Width);
            float resolvedRight = ResolvePositionOffset(absChild.RightRaw, cb.Width);
            float resolvedTop = ResolvePositionOffset(absChild.TopRaw, cb.Height);
            float resolvedBottom = ResolvePositionOffset(absChild.BottomRaw, cb.Height);
            // CSS 2.1 §10.6.4: with top auto, bottom anchors the box's bottom margin edge.
            bool fromBottom = float.IsNaN(resolvedTop) && !float.IsNaN(resolvedBottom);
            float absWidth = AbsoluteWidth(absChild, cb, resolvedLeft, resolvedRight, dispatchWidth, context.TextMetrics);

            float absX = !float.IsNaN(resolvedLeft)
                ? cb.X + resolvedLeft
                : (!float.IsNaN(resolvedRight) ? cb.X + cb.Width - absWidth - resolvedRight : staticX);
            float absY = !float.IsNaN(resolvedTop) ? cb.Y + resolvedTop : cb.Y;

            // A bottom-anchored box is laid out first, then moved up by its height.
            List<PositionedElement> absOutput = fromBottom ? new List<PositionedElement>() : output;
            // The box paints its background before its content (CSS 2.1 Appendix E).
            int boxIndex = output.Count;
            float absHeight;
            if (absChild is ReplacedBox && absChild.Height > 0f)
            {
                absHeight = absChild.Height;
            }
            else if (absChild is ReplacedBox { NaturalWidth: > 0f, NaturalHeight: > 0f } image)
            {
                absHeight = absWidth * image.NaturalHeight / image.NaturalWidth;
            }
            else
            {
                // An explicit height sizes the box but its content is still laid out.
                var absCtx = new LayoutContext
                {
                    PageWidth = context.PageWidth,
                    PageHeight = context.PageHeight,
                    AvailableWidth = absWidth,
                    CurrentY = absY,
                    // The content starts inside the positioned border box, not at the page margin.
                    ContentOriginX = absX + absChild.BorderLeft + absChild.PaddingLeft,
                    TextMetrics = context.TextMetrics,
                    PageMargins = context.PageMargins
                };
                absHeight = Layout(absChild, absCtx, absOutput, pageIndex, widthIsBorderBox: true);
            }

            float boxHeight = absHeight > 0f ? absHeight : absChild.Height;
            if (fromBottom)
            {
                float dy = cb.Y + cb.Height - resolvedBottom - boxHeight - absY;
                foreach (PositionedElement placed in absOutput)
                    placed.Position = new Rect(placed.Position.X, placed.Position.Y + dy, placed.Position.Width, placed.Position.Height);
                output.AddRange(absOutput);
                absY += dy;
            }

            output.Insert(boxIndex, new PositionedElement
            {
                Source = absChild,
                Position = new Rect(absX, absY, absWidth, boxHeight),
                PageIndex = pageIndex
            });
        }

        context.ContainingBlockRect = savedContainingBlock;

        return contentHeight + box.PaddingTop + box.PaddingBottom + box.BorderTop + box.BorderBottom;
    }

    // CSS 2.1 §10.3.7: an auto-width absolute box stretches between left and right when both are
    // set, and otherwise shrinks to fit its content within the containing block. A percentage
    // width resolves against the containing block.
    private static float AbsoluteWidth(BoxNode box, Rect cb, float left, float right, float dispatchWidth, ITextMetrics metrics)
    {
        if (box is ReplacedBox || box.Width > 0f) return dispatchWidth;
        string? raw = box.WidthRaw?.Trim();
        if (raw is not null && BoxTreeBuilder.IsSymbolicLength(raw))
            return BoxTreeBuilder.ResolveSymbolic(raw, box, cb.Width, dispatchWidth);
        float available = cb.Width - (float.IsNaN(left) ? 0f : left) - (float.IsNaN(right) ? 0f : right);
        if (!float.IsNaN(left) && !float.IsNaN(right))
            return MathF.Max(0f, available - box.MarginLeft - box.MarginRight);
        var (min, pref) = TableLayoutEngine.IntrinsicWidths(box, metrics);
        float outer = MathF.Max(min, MathF.Min(pref, available));
        return MathF.Max(0f, outer - box.MarginLeft - box.MarginRight);
    }

    private float DispatchLayout(BoxNode child, LayoutContext ctx, List<PositionedElement> output, int pageIndex,
        List<(BoxNode Child, Rect ContainingBlock, float StaticX, float Width)>? deferredAbsPos = null)
    {
        int startIndex = output.Count;
        float height = DispatchLayoutInner(child, ctx, output, pageIndex, deferredAbsPos);
        // position:relative offsets shift the painted box (and descendants) without
        // affecting flow. left wins over right, top over bottom (LTR).
        if (child.Position == "relative")
        {
            float left = ResolvePositionOffset(child.LeftRaw, ctx.AvailableWidth);
            float right = ResolvePositionOffset(child.RightRaw, ctx.AvailableWidth);
            float top = ResolvePositionOffset(child.TopRaw, ctx.ContainingHeight > 0f ? ctx.ContainingHeight : ctx.AvailableWidth);
            float bottom = ResolvePositionOffset(child.BottomRaw, ctx.ContainingHeight > 0f ? ctx.ContainingHeight : ctx.AvailableWidth);
            float dx = !float.IsNaN(left) ? left : !float.IsNaN(right) ? -right : 0f;
            float dy = !float.IsNaN(top) ? top : !float.IsNaN(bottom) ? -bottom : 0f;
            if (dx != 0f || dy != 0f)
                for (int i = startIndex; i < output.Count; i++)
                {
                    PositionedElement el = output[i];
                    el.Position = new Rect(el.Position.X + dx, el.Position.Y + dy,
                        el.Position.Width, el.Position.Height);
                }
        }
        return height;
    }

    private float DispatchLayoutInner(BoxNode child, LayoutContext ctx, List<PositionedElement> output, int pageIndex,
        List<(BoxNode Child, Rect ContainingBlock, float StaticX, float Width)>? deferredAbsPos = null)
    {
        float childWidth = ResolveWidth(child, ctx);
        float startY = ctx.CurrentY;

        // CSS 2.1 §9.6: abs-pos handling — deferred to post-normal-flow pass.
        if (child.Position == "absolute")
        {
            var cb = ctx.ContainingBlockRect ?? new Rect(ctx.PageMarginLeftPt, 0f, ctx.AvailableWidth, ctx.PageHeight);
            // Keep the static origin when neither horizontal inset is specified.
            // Replaced elements retain their intrinsic ratio and width constraints.
            float staticX = ctx.ContentOriginX > 0f ? ctx.ContentOriginX : cb.X;
            float width = child is ReplacedBox ? childWidth + child.HorizontalExtras
                : child.Width > 0f || BoxTreeBuilder.IsSymbolicLength(child.WidthRaw)
                    ? childWidth + child.HorizontalExtras
                    : cb.Width;
            deferredAbsPos?.Add((child, cb, staticX, width));
            return 0f;
        }

        // CSS 2.1 §9.5: float handling — removed from normal flow, placed at left or right edge.
        if (child.FloatValue != null && child is BlockBox floatBlock)
        {
            float floatContentWidth = ResolveWidth(floatBlock, ctx);
            float floatWidth = floatContentWidth + floatBlock.HorizontalExtras;

            // G19/G21 fix: mark the float width as already resolved so the inner Layout call
            // does NOT re-apply WidthRaw (e.g. "30%") against the narrowed measureCtx.AvailableWidth.
            // Without this, "30%" would be resolved twice: once against the page width here
            // (correct, ≈161pt) and once inside Layout against floatWidth (wrong, ≈48pt).
            // Setting Width=floatWidth and clearing WidthRaw=null causes ResolveWidth inside
            // Layout to take the explicit-Width branch instead of the %-branch.
            floatBlock.Width = floatWidth;
            floatBlock.WidthRaw = null;

            float savedY = ctx.CurrentY;
            float floatY = savedY;

            if (child.FloatValue == "left")
            {
                // W9: use FloatPlacementSolver.AvoidCollisions to determine float X (and Y).
                // Step 1: measure float height with a temporary layout pass (height needed by solver).
                float originX = ctx.ContentOriginX > 0f ? ctx.ContentOriginX : ctx.PageMarginLeftPt;
                var measureCtx = new LayoutContext
                {
                    PageWidth        = ctx.PageWidth,
                    PageHeight       = ctx.PageHeight,
                    AvailableWidth   = floatWidth,
                    CurrentY         = savedY,
                    CurrentPageIndex = ctx.CurrentPageIndex,
                    TotalPages       = ctx.TotalPages,
                    TextMetrics      = ctx.TextMetrics,
                    PageMargins      = ctx.PageMargins,
                    ContentOriginX   = originX,
                };
                var measureOutput = new List<PositionedElement>();
                float floatHeight = Layout(floatBlock, measureCtx, measureOutput, pageIndex, widthIsBorderBox: true);

                // Step 2: ask solver for placement — may advance Y if collisions found.
                var cb = new ContainingBlock(originX, ctx.AvailableWidth);
                var (solvedX, solvedY, _) = FloatPlacementSolver.AvoidCollisions(
                    savedY, floatWidth, floatHeight, FloatSide.Left, cb, ctx.Exclusions);
                float floatX = solvedX + floatBlock.MarginLeft;
                floatY = solvedY;

                // Step 3: if solver advanced Y, re-measure at new Y; otherwise use initial measurement.
                if (solvedY > savedY)
                {
                    var remeasureCtx = new LayoutContext
                    {
                        PageWidth        = ctx.PageWidth,
                        PageHeight       = ctx.PageHeight,
                        AvailableWidth   = floatWidth,
                        CurrentY         = solvedY,
                        CurrentPageIndex = ctx.CurrentPageIndex,
                        TotalPages       = ctx.TotalPages,
                        TextMetrics      = ctx.TextMetrics,
                        PageMargins      = ctx.PageMargins,
                        ContentOriginX   = floatX + floatBlock.PaddingLeft + floatBlock.BorderLeft,
                    };
                    floatHeight = Layout(floatBlock, remeasureCtx, output, pageIndex, widthIsBorderBox: true);
                }
                else
                {
                    // Offset measured output to final floatX position
                    float xDelta = floatX - originX;
                    foreach (var pe in measureOutput)
                        output.Add(new PositionedElement
                        {
                            Source = pe.Source,
                            RenderedText = pe.RenderedText,
                            FontFamily = pe.FontFamily,
                            Bold = pe.Bold,
                            Italic = pe.Italic,
                            Position = new Rect(pe.Position.X + xDelta, pe.Position.Y, pe.Position.Width, pe.Position.Height),
                            PageIndex = pe.PageIndex
                        });
                }
                ctx.CurrentY = savedY;  // restore — float does not advance normal flow

                output.Add(new PositionedElement
                {
                    Source = floatBlock,
                    Position = new Rect(floatX, floatY, floatWidth, floatHeight),
                    PageIndex = pageIndex
                });
                ctx.Exclusions.Add(new FloatExclusion(floatX, floatY, floatX + floatWidth, floatY + floatHeight, FloatSide.Left));  // W9/W10: mirror into exclusions list
            }
            else // "right"
            {
                // W11: use FloatPlacementSolver.AvoidCollisions to determine right-float X (and Y).
                // Step 1: measure float height with a temporary layout pass.
                float originX = ctx.ContentOriginX > 0f ? ctx.ContentOriginX : ctx.PageMarginLeftPt;
                var measureCtx = new LayoutContext
                {
                    PageWidth        = ctx.PageWidth,
                    PageHeight       = ctx.PageHeight,
                    AvailableWidth   = floatWidth,
                    CurrentY         = savedY,
                    CurrentPageIndex = ctx.CurrentPageIndex,
                    TotalPages       = ctx.TotalPages,
                    TextMetrics      = ctx.TextMetrics,
                    PageMargins      = ctx.PageMargins,
                    ContentOriginX   = originX + ctx.AvailableWidth - floatWidth,
                };
                var measureOutput = new List<PositionedElement>();
                float floatHeight = Layout(floatBlock, measureCtx, measureOutput, pageIndex, widthIsBorderBox: true);

                // Step 2: ask solver for placement.
                var cb = new ContainingBlock(originX, ctx.AvailableWidth);
                var (solvedX, solvedY, _) = FloatPlacementSolver.AvoidCollisions(
                    savedY, floatWidth, floatHeight, FloatSide.Right, cb, ctx.Exclusions);
                float floatX = solvedX - floatBlock.MarginRight;
                floatY = solvedY;

                // Step 3: if solver advanced Y, re-measure at new Y; otherwise use initial measurement.
                if (solvedY > savedY)
                {
                    var remeasureCtx = new LayoutContext
                    {
                        PageWidth        = ctx.PageWidth,
                        PageHeight       = ctx.PageHeight,
                        AvailableWidth   = floatWidth,
                        CurrentY         = solvedY,
                        CurrentPageIndex = ctx.CurrentPageIndex,
                        TotalPages       = ctx.TotalPages,
                        TextMetrics      = ctx.TextMetrics,
                        PageMargins      = ctx.PageMargins,
                        ContentOriginX   = floatX + floatBlock.PaddingLeft + floatBlock.BorderLeft,
                    };
                    floatHeight = Layout(floatBlock, remeasureCtx, output, pageIndex, widthIsBorderBox: true);
                }
                else
                {
                    // Offset measured output to final floatX position
                    float xDelta = floatX - (originX + ctx.AvailableWidth - floatWidth);
                    foreach (var pe in measureOutput)
                        output.Add(new PositionedElement
                        {
                            Source = pe.Source,
                            RenderedText = pe.RenderedText,
                            FontFamily = pe.FontFamily,
                            Bold = pe.Bold,
                            Italic = pe.Italic,
                            Position = new Rect(pe.Position.X + xDelta, pe.Position.Y, pe.Position.Width, pe.Position.Height),
                            PageIndex = pe.PageIndex
                        });
                }
                ctx.CurrentY = savedY;  // restore — float does not advance normal flow

                output.Add(new PositionedElement
                {
                    Source = floatBlock,
                    Position = new Rect(floatX, floatY, floatWidth, floatHeight),
                    PageIndex = pageIndex
                });
                ctx.Exclusions.Add(new FloatExclusion(floatX, floatY, floatX + floatWidth, floatY + floatHeight, FloatSide.Right));  // W11/W12: mirror into exclusions list
            }

            // Float is removed from normal flow: do NOT advance ctx.CurrentY.
            return 0f;
        }

        switch (child)
        {
            case HrBox hr:
            {
                float hrHeight = hr.MarginTopHr + hr.Thickness + hr.MarginBottomHr;
                float hrY = startY + hr.MarginTopHr;
                // Fix F2 (phase 8.8): respect ContentOriginX when inside a float child or table cell.
                float hrOriginX = ctx.ContentOriginX > 0f ? ctx.ContentOriginX : ctx.PageMarginLeftPt;
                output.Add(new PositionedElement
                {
                    Source = hr,
                    Position = new Rect(hrOriginX, hrY, ctx.AvailableWidth, hr.Thickness),
                    PageIndex = pageIndex
                });
                ctx.CurrentY = startY + hrHeight;
                return hrHeight;
            }

            case BlockBox { IsInlineBlock: true }:
            {
                // An inline-block alone in its parent still sits on a line box of its own.
                float h = _inlineEngine.Layout(new List<BoxNode> { child }, ctx, output, pageIndex);
                ctx.CurrentY = startY + h;
                return h;
            }

            case BlockBox blockChild:
            {
                // Propagate text-align from this block's context into its child context
                if (blockChild.TextAlign == null && ctx.TextAlign != null)
                    blockChild.TextAlign = ctx.TextAlign;

                // CSS 2.1 §9.5: non-floated block children start after any left-float edge.
                // Fix A2: use ContentOriginX as the left baseline when inside a table cell
                // (ContentOriginX > 0 means we are inside a cell, not page normal flow).
                // W13: read startX from FloatPlacementSolver (Exclusions list).
                float xOrigin = ctx.ContentOriginX > 0f ? ctx.ContentOriginX : ctx.PageMarginLeftPt;
                var cbW13 = new ContainingBlock(xOrigin, ctx.AvailableWidth);
                var (floatStartX, besideFloats) = FloatPlacementSolver.AvailableWidthAtY(startY, 0f, cbW13, ctx.Exclusions);
                // Floats that leave no room do not push the block out of its containing block;
                // its line boxes move below them instead (CSS 2.1 §9.5).
                float blockStartX = besideFloats >= FloatPlacementSolver.MinLineRoomPt ? floatStartX : xOrigin;
                float borderBoxWidth = childWidth + blockChild.PaddingLeft + blockChild.PaddingRight
                    + blockChild.BorderLeft + blockChild.BorderRight;
                float blockX = blockStartX + blockChild.MarginLeft
                    + AutoMarginOffset(blockChild, ctx.AvailableWidth - (blockStartX - xOrigin), borderBoxWidth);

                // CSS 2.1 §8.1: the children's containing block is this box's content edge, inside
                // its margin, border and padding. Layout reads it from ContentOriginX; the shared
                // sibling context is restored afterwards.
                float savedOriginX = ctx.ContentOriginX;
                ctx.ContentOriginX = blockX + blockChild.BorderLeft + blockChild.PaddingLeft;
                float h;
                try
                {
                    h = Layout(blockChild, ctx, output, pageIndex);
                }
                finally
                {
                    ctx.ContentOriginX = savedOriginX;
                }
                // Fix G8 (Phase 8.9): Do not emit a PositionedElement for the body-root box when
                // it has no visual rendering (no background-color, no background-image). The body
                // element's explicit CSS height (e.g. `height:148mm` on HSLA_E) can equal the full
                // page height, making elBottom exceed pageBodyHeight in PaginationEngine and
                // triggering a spurious page break that pushes all content to page 2. The body
                // container is a layout boundary; its children are paginated independently.
                // Guard: if the body root HAS a background-color or background-image, emit normally
                // so the fill/image renders correctly.
                bool suppressBodyBox = blockChild.IsBodyRoot
                    && blockChild.BackgroundColor == null
                    && blockChild.BackgroundImageSrc == null
                    && blockChild.BackgroundGradient == null;

                if (!suppressBodyBox)
                {
                    // The element rect is the border box: background and border paint over the
                    // padding too (CSS 2.1 §14.2, background-clip: border-box).
                    output.Add(new PositionedElement
                    {
                        Source = blockChild,
                        Position = new Rect(blockX, startY, borderBoxWidth, h),
                        PageIndex = pageIndex
                    });
                }

                // Do NOT add MarginBottom here — the parent loop handles margin collapsing separately.
                ctx.CurrentY = startY + h;
                return h;
            }

            case AnonymousBox anonChild:
            case InlineBox:
            {
                IEnumerable<BoxNode> inlines = child is AnonymousBox anon ? anon.Children : [child];
                float h = _inlineEngine.Layout(inlines, ctx, output, pageIndex);
                ctx.CurrentY = startY + h;
                return h;
            }

            case ReplacedBox replacedChild:
            {
                // CSS 2.1 §10.5: explicit CSS height (author stylesheet) takes priority over
                // intrinsic NaturalHeight. NaturalHeight is the fallback for un-styled <img>.
                // Line-height is last resort when the image fails to decode (NaturalHeight=0).
                // G16: G14 fix had this inverted — NaturalHeight (stub 4px) beat CSS height:100px.
                // CSS 2.1 §10.6.2: height auto on an image with an intrinsic ratio follows its used
                // width (author width, percentage or max-width clamp), not the natural height.
                float h = replacedChild.Height > 0f
                    ? replacedChild.SpecifiedHeightToContent(replacedChild.Height)
                    : replacedChild is { NaturalWidth: > 0f, NaturalHeight: > 0f }
                        ? childWidth * replacedChild.NaturalHeight / replacedChild.NaturalWidth
                        : ctx.TextMetrics.GetLineHeight("serif", 12f);
                // Fix G2 (phase 8.8): respect ContentOriginX for block-level images inside float
                // children or table cells (same pattern as HrBox Fix F2).
                float imgOriginX = ctx.ContentOriginX > 0f ? ctx.ContentOriginX : ctx.PageMarginLeftPt;
                // Replaced elements are dispatched separately from the text run.
                // Inline images still follow their containing line's alignment.
                if (replacedChild.Display is "inline" or "inline-block")
                {
                    float space = ctx.AvailableWidth - childWidth - replacedChild.MarginLeft - replacedChild.MarginRight;
                    imgOriginX += ctx.TextAlign switch
                    {
                        "center" => space / 2f,
                        "right" => space,
                        _ => 0f
                    };
                }
                output.Add(new PositionedElement
                {
                    Source = replacedChild,
                    Position = new Rect(imgOriginX + replacedChild.MarginLeft, startY, childWidth, h),
                    PageIndex = pageIndex
                });
                ctx.CurrentY = startY + h;
                return h;
            }

            case TableBox tableChild:
            {
                float h = TableEngine != null
                    ? TableEngine.Layout(tableChild, ctx, output, pageIndex, out childWidth)
                    : (tableChild.Height > 0f ? tableChild.Height : 100f);
                // Fix G2-table (phase 8.8): respect ContentOriginX for tables inside float children.
                float tableOriginX = ctx.ContentOriginX > 0f ? ctx.ContentOriginX : ctx.PageMarginLeftPt;
                output.Add(new PositionedElement
                {
                    Source = tableChild,
                    Position = new Rect(tableOriginX + tableChild.MarginLeft, startY, childWidth, h),
                    PageIndex = pageIndex
                });
                ctx.CurrentY = startY + h;
                return h;
            }

            case FlexContainerBox flexChild:
            {
                // Mirror the TableBox case: FlexEngine.Layout emits the per-item PositionedElements
                // into `output`; here we emit the CONTAINER element and advance CurrentY.
                // The engine lays items inside the container CONTENT box: auto width
                // stretches to the containing block (childWidth already resolved
                // margins/padding/border), origin at the content edge.
                float flexOriginX = ctx.ContentOriginX > 0f ? ctx.ContentOriginX : ctx.PageMarginLeftPt;
                float savedFlexOriginX = ctx.ContentOriginX;
                float savedFlexAvailable = ctx.AvailableWidth;
                ctx.ContentOriginX = flexOriginX + flexChild.MarginLeft + flexChild.BorderLeft + flexChild.PaddingLeft;
                ctx.AvailableWidth = childWidth;
                ctx.CurrentY = startY + flexChild.BorderTop + flexChild.PaddingTop;
                float h;
                try
                {
                    h = FlexEngine != null
                        ? FlexEngine.Layout(flexChild, ctx, output, pageIndex)
                        : (flexChild.Height > 0f ? flexChild.SpecifiedHeightToContent(flexChild.Height) : 0f);
                    h += flexChild.VerticalExtras;
                }
                finally
                {
                    ctx.ContentOriginX = savedFlexOriginX;
                    ctx.AvailableWidth = savedFlexAvailable;
                }
                ctx.CurrentY = startY + h;
                output.Add(new PositionedElement
                {
                    Source = flexChild,
                    Position = new Rect(flexOriginX + flexChild.MarginLeft, startY, childWidth + flexChild.PaddingLeft + flexChild.PaddingRight + flexChild.BorderLeft + flexChild.BorderRight, h),
                    PageIndex = pageIndex
                });
                ctx.CurrentY = startY + h;
                return h;
            }

            case GridContainerBox gridChild:
            {
                // Mirror the FlexContainerBox case: GridEngine.Layout emits the per-item
                // PositionedElements into `output`; here we emit the CONTAINER element and advance CurrentY.
                // Auto width stretches to the containing block: childWidth is the
                // resolved content width, origin at the content edge.
                float gridOriginX = ctx.ContentOriginX > 0f ? ctx.ContentOriginX : ctx.PageMarginLeftPt;
                float savedGridOriginX = ctx.ContentOriginX;
                float savedGridAvailable = ctx.AvailableWidth;
                ctx.ContentOriginX = gridOriginX + gridChild.MarginLeft + gridChild.BorderLeft + gridChild.PaddingLeft;
                ctx.AvailableWidth = childWidth;
                ctx.CurrentY = startY + gridChild.BorderTop + gridChild.PaddingTop;
                float h;
                try
                {
                    h = GridEngine != null
                        ? GridEngine.Layout(gridChild, ctx, output, pageIndex)
                        : (gridChild.Height > 0f ? gridChild.SpecifiedHeightToContent(gridChild.Height) : 0f);
                    h += gridChild.VerticalExtras;
                }
                finally
                {
                    ctx.ContentOriginX = savedGridOriginX;
                    ctx.AvailableWidth = savedGridAvailable;
                }
                ctx.CurrentY = startY + h;
                output.Add(new PositionedElement
                {
                    Source = gridChild,
                    Position = new Rect(gridOriginX + gridChild.MarginLeft, startY, childWidth + gridChild.PaddingLeft + gridChild.PaddingRight + gridChild.BorderLeft + gridChild.BorderRight, h),
                    PageIndex = pageIndex
                });
                ctx.CurrentY = startY + h;
                return h;
            }

            case SvgBox svgChild:
            {
                float w = svgChild.StretchToContainer ? childWidth
                    : svgChild.Width > 0f ? svgChild.Width
                    : (svgChild.IntrinsicWidthPt > 0f ? MathF.Min(svgChild.IntrinsicWidthPt, childWidth) : childWidth);
                float h = svgChild.Height > 0f ? svgChild.Height
                    : (svgChild.IntrinsicHeightPt > 0f && svgChild.IntrinsicWidthPt > 0f
                        ? svgChild.IntrinsicHeightPt * (w / svgChild.IntrinsicWidthPt)
                        : (svgChild.IntrinsicHeightPt > 0f ? svgChild.IntrinsicHeightPt : 100f));
                float svgOriginX = ctx.ContentOriginX > 0f ? ctx.ContentOriginX : ctx.PageMarginLeftPt;
                output.Add(new PositionedElement
                {
                    Source = svgChild,
                    Position = new Rect(svgOriginX + svgChild.MarginLeft, startY, w, h),
                    PageIndex = pageIndex
                });
                ctx.CurrentY = startY + h;
                return h;
            }

            default:
            {
                ctx.CurrentY = startY;
                return 0f;
            }
        }
    }

    /// <summary>
    /// Resolves a raw CSS position offset string to a float value in points.
    /// Returns <see cref="float.NaN"/> when the value is null/empty (not specified).
    /// Percentage values are resolved against <paramref name="containerDimension"/>.
    /// </summary>
    internal static float ResolvePositionOffset(string? raw, float containerDimension)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "auto")
            return float.NaN;

        ReadOnlySpan<char> span = raw.AsSpan().Trim();

        if (span.EndsWith("%", StringComparison.Ordinal))
        {
            if (float.TryParse(span[..^1], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out float pct))
                return pct / 100f * containerDimension;
            return float.NaN;
        }

        if (span.EndsWith("px", StringComparison.Ordinal))
        {
            if (float.TryParse(span[..^2], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out float px))
                return px * (float)Units.PxToPt;
            return float.NaN;
        }

        if (span.EndsWith("pt", StringComparison.Ordinal))
        {
            if (float.TryParse(span[..^2], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out float pt))
                return pt;
            return float.NaN;
        }

        if (span.EndsWith("mm", StringComparison.Ordinal))
        {
            if (float.TryParse(span[..^2], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out float mm))
                return mm * (float)Units.MmToPt;
            return float.NaN;
        }

        // bare number → px
        if (float.TryParse(span, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float bare))
            return bare * (float)Units.PxToPt;

        return float.NaN;
    }

    /// <summary>
    /// G7b: Groups consecutive inline children (InlineBox / LineBreakBox) that are NOT
    /// already inside an AnonymousBox into a single AnonymousBox so they flow on the same
    /// line through one InlineLayoutEngine call.  Non-inline children (BlockBox, TableBox,
    /// etc.) are passed through unchanged.  If all children are already separated by block-
    /// level siblings the list is returned as-is (no unnecessary wrapping).
    /// </summary>
    private static IReadOnlyList<BoxNode> BatchInlineChildren(IReadOnlyList<BoxNode> children)
    {
        // Fast path: 0 or 1 child — nothing to batch.
        if (children.Count <= 1)
            return children;

        // Scan for consecutive inline runs of length >= 2.
        bool needsBatching = false;
        int runLength = 0;
        foreach (var c in children)
        {
            if (c.IsInlineLevel)
            {
                runLength++;
                if (runLength >= 2) { needsBatching = true; break; }
            }
            else
            {
                runLength = 0;
            }
        }

        if (!needsBatching)
            return children;

        var result = new List<BoxNode>(children.Count);
        var pendingInline = new List<BoxNode>();

        foreach (var c in children)
        {
            if (c.IsInlineLevel)
            {
                pendingInline.Add(c);
            }
            else
            {
                if (pendingInline.Count == 1)
                {
                    result.Add(pendingInline[0]);
                }
                else if (pendingInline.Count > 1)
                {
                    var anon = new AnonymousBox();
                    anon.Children.AddRange(pendingInline);
                    result.Add(anon);
                }
                pendingInline.Clear();
                result.Add(c);
            }
        }

        if (pendingInline.Count == 1)
        {
            result.Add(pendingInline[0]);
        }
        else if (pendingInline.Count > 1)
        {
            var anon = new AnonymousBox();
            anon.Children.AddRange(pendingInline);
            result.Add(anon);
        }

        return result;
    }

    /// <summary>
    /// Resolves symbolic margin/padding (plain % or calc with %) against the
    /// containing-block width. Mutates the box; re-resolving with the same
    /// base is idempotent, and measure/place passes share the base.
    /// </summary>
    internal static void ResolveSymbolicBoxModel(BoxNode box, float containingWidth)
    {
        if (box.MarginTopRaw is not null)
            box.MarginTop = BoxTreeBuilder.ResolveSymbolic(box.MarginTopRaw, box, containingWidth, box.MarginTop);
        if (box.MarginRightRaw is not null)
            box.MarginRight = BoxTreeBuilder.ResolveSymbolic(box.MarginRightRaw, box, containingWidth, box.MarginRight);
        if (box.MarginBottomRaw is not null)
            box.MarginBottom = BoxTreeBuilder.ResolveSymbolic(box.MarginBottomRaw, box, containingWidth, box.MarginBottom);
        if (box.MarginLeftRaw is not null)
            box.MarginLeft = BoxTreeBuilder.ResolveSymbolic(box.MarginLeftRaw, box, containingWidth, box.MarginLeft);
        if (box.PaddingTopRaw is not null)
            box.PaddingTop = MathF.Max(0f, BoxTreeBuilder.ResolveSymbolic(box.PaddingTopRaw, box, containingWidth, box.PaddingTop));
        if (box.PaddingRightRaw is not null)
            box.PaddingRight = MathF.Max(0f, BoxTreeBuilder.ResolveSymbolic(box.PaddingRightRaw, box, containingWidth, box.PaddingRight));
        if (box.PaddingBottomRaw is not null)
            box.PaddingBottom = MathF.Max(0f, BoxTreeBuilder.ResolveSymbolic(box.PaddingBottomRaw, box, containingWidth, box.PaddingBottom));
        if (box.PaddingLeftRaw is not null)
            box.PaddingLeft = MathF.Max(0f, BoxTreeBuilder.ResolveSymbolic(box.PaddingLeftRaw, box, containingWidth, box.PaddingLeft));
    }

    // CSS 2.1 §10.3.3: when a block has a width, auto horizontal margins share the free space
    // of the containing block (both auto → centred, one auto → it takes all). An auto width
    // fills the line, so its auto margins resolve to 0.
    private static float AutoMarginOffset(BoxNode box, float containingWidth, float borderBoxWidth)
    {
        if (!box.MarginLeftAuto) return 0f;
        bool hasWidth = box.Width > 0f || BoxTreeBuilder.IsSymbolicLength(box.WidthRaw);
        if (!hasWidth) return 0f;
        float free = containingWidth - borderBoxWidth - box.MarginLeft - box.MarginRight;
        if (free <= 0f) return 0f;
        return box.MarginRightAuto ? free / 2f : free;
    }

    private static float ResolveWidth(BoxNode box, LayoutContext ctx)
    {
        float width;

        if (BoxTreeBuilder.IsSymbolicLength(box.WidthRaw))
        {
            // Plain % or calc()/min()/max()/clamp() containing %: resolve
            // against the containing-block width.
            width = BoxTreeBuilder.ResolveSymbolic(
                box.WidthRaw, box, ctx.AvailableWidth, ctx.AvailableWidth);
        }
        else if (box.Width > 0f)
        {
            // Fix C2: clamp body element explicit width to available page content area.
            // A <body style="width:210mm"> on an A5-landscape page has CSS width = full
            // page width (595pt) but ctx.AvailableWidth = page - margins (≈538pt).  Per
            // CSS 2.1 §10.3.3 explicit widths are normally honoured for arbitrary blocks,
            // but we conservatively clamp the root body to prevent content from rendering
            // outside the page boundaries.  Non-body blocks with explicit fixed widths
            // are left unchanged (overflow is intentional, e.g. fixed-width banners).
            width = (box.IsBodyRoot && box.Width > ctx.AvailableWidth)
                ? ctx.AvailableWidth
                : box.Width;
        }
        else if (box.AspectRatio > 0f && box.Height > 0f)
        {
            // aspect-ratio + definite height derives the specified width.
            width = box.Height * box.AspectRatio;
            return box.SpecifiedWidthToContent(width);
        }
        else if (box is ReplacedBox { NaturalWidth: > 0f } replaced)
        {
            // G24: <img> with no CSS width — use intrinsic pixel→pt size instead of
            // stretching to the full container width (CSS 2.1 §10.3.2 replaced elements).
            // NaturalWidth is seeded by BoxTreeBuilder from DecodedImage.Width * Units.PxToPt.
            // max-width/min-width clamps below still apply (e.g. max-width:200pt constrains it).
            // CSS 2.1 §10.3.2: with an author height, the auto width follows the intrinsic ratio.
            width = replaced.Height > 0f && replaced.NaturalHeight > 0f
                ? replaced.Height * replaced.NaturalWidth / replaced.NaturalHeight
                : replaced.NaturalWidth;
        }
        else
        {
            // auto width: available minus horizontal margins/padding/border
            width = ctx.AvailableWidth - box.MarginLeft - box.MarginRight
                    - box.PaddingLeft - box.PaddingRight
                    - box.BorderLeft - box.BorderRight;
        }

        // CSS 2.1 §10.4 + box-sizing: width/min/max-width are specified sizes.
        // Clamp in specified terms, then convert to the content width layout uses.
        // Auto/replaced widths above are already content widths; their specified
        // equivalent adds the extras back under border-box.
        bool specified = BoxTreeBuilder.IsSymbolicLength(box.WidthRaw) || box.Width > 0f;
        float specifiedWidth = specified || !box.IsBorderBox ? width : width + box.HorizontalExtras;
        float maxWidth = box.MaxWidthRaw is not null
            ? BoxTreeBuilder.ResolveSymbolic(box.MaxWidthRaw, box, ctx.AvailableWidth, -1f)
            : box.MaxWidth;
        float minWidth = box.MinWidthRaw is not null
            ? BoxTreeBuilder.ResolveSymbolic(box.MinWidthRaw, box, ctx.AvailableWidth, -1f)
            : box.MinWidth;
        if (maxWidth >= 0f && specifiedWidth > maxWidth)
            specifiedWidth = maxWidth;
        if (minWidth >= 0f && specifiedWidth < minWidth)
            specifiedWidth = minWidth;

        return box.SpecifiedWidthToContent(specifiedWidth);
    }

}
