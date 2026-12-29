namespace Muonroi.Pdf.Internal.Layout;

// Distributes PositionedElements across pages, applies counter substitution, and stamps the
// full-HTML running header/footer (Phase 13) onto every page.
//
// PITFALL 4 (RESEARCH.md): page-break-inside:avoid with element taller than a full page
// must still be placed (break anyway) to prevent an infinite loop.
internal sealed class PaginationEngine
{
    // Separator-rule thickness in points when PdfHeaderFooter.ShowLine is set.
    private const float LineThicknessPt = 0.7f;

    // Paginate body elements into pages, then stamp the rendered running header/footer.
    //
    // elements         – body positioned boxes (Y in continuous body-space)
    // pageBodyHeight   – usable body height per page (pageHeight − effectiveTop − effectiveBottom)
    // pageTopMarginPt  – EFFECTIVE top margin (max of CSS margin and header band) where body starts
    // pageBottomMarginPt – EFFECTIVE bottom margin (max of CSS margin and footer band)
    // pageWidth/pageHeight – full page dimensions in points
    // totalPages       – for counter(pages) substitution (0 in pass 1, actual count in pass 2)
    // running          – laid-out header/footer columns to stamp (null = none)
    public PositionedPageList Paginate(
        List<PositionedElement> elements,
        float pageBodyHeight,
        float pageTopMarginPt,
        float pageBottomMarginPt,
        float pageWidth,
        float pageHeight,
        int totalPages,
        RenderedRunningContent? running,
        IReadOnlyList<TableHeaderRepeatGroup>? tableHeaders = null,
        IReadOnlyList<RepeatRowBand>? repeatRows = null,
        int pageNumberOffset = 0,
        bool ownsElements = false)
    {
        var result = new PositionedPageList();

        if (elements.Count == 0)
        {
            result.Pages.Add(new PositionedPage { PageIndex = 0 });
        }
        else
        {
            PaginateBody(elements, pageBodyHeight, pageTopMarginPt, pageWidth, result,
                tableHeaders, repeatRows, ownsElements);
        }

        CollectLinkAnnotations(result);
        SubstituteBodyCounters(result, totalPages, pageNumberOffset);
        StampRunningContent(result, running, pageWidth, pageHeight, totalPages, pageNumberOffset);

        return result;
    }

    private static void PaginateBody(
        List<PositionedElement> elements,
        float pageBodyHeight,
        float pageTopMarginPt,
        float pageWidth,
        PositionedPageList result,
        IReadOnlyList<TableHeaderRepeatGroup>? tableHeaders,
        IReadOnlyList<RepeatRowBand>? repeatRows,
        bool ownsElements)
    {
        _ = pageWidth;

        // Only the elements that can be stamped again need their original Y.
        // Body positions are exclusively owned by layout, even in a table with a thead.
        HashSet<PositionedElement>? retained = null;
        if (ownsElements)
        {
            if (tableHeaders is { Count: > 0 })
                foreach (var header in tableHeaders)
                    (retained ??= new()).UnionWith(header.HeaderElements);
            if (repeatRows is { Count: > 0 })
                foreach (var band in repeatRows)
                    (retained ??= new()).UnionWith(band.Elements);
        }

        int pageIndex = 0;
        float pageBodyStart = 0f;  // Y in continuous space where current page's body starts
        float activeHeaderShiftY = 0f;

        var currentPage = new PositionedPage { PageIndex = pageIndex };
        result.Pages.Add(currentPage);

        // Body elements placed on the current page, with their continuous-space Y.
        // Used for keep-with-next/previous (break-after/before:avoid) row bands:
        // a table row is a "band" starting at its cells' Y; when the next row would
        // orphan a group-header row at the page bottom (break-after:avoid) or strand
        // a subtotal/grand-total row alone at the next page top (break-before:avoid),
        // the whole band moves to the next page with it.
        var placed = new List<(PositionedElement Element, float ContY)>();
        float bandStartY = float.NaN;
        bool bandBreakAfterAvoid = false;
        // Every row band placed on the current page, for orphan walk-back:
        // nested group headers form a chain of break-after:avoid bands and a
        // subtotal chain must move with its last detail row, not strand alone.
        var bands = new List<(float StartY, bool BreakAfterAvoid, string? Kind)>();

        // Starts a new page whose body begins at continuous Y `bodyStartY`, stamping
        // the repeating <thead> when the page begins inside a multi-page table body.
        void StartNewPage(float bodyStartY)
        {
            pageIndex++;
            pageBodyStart = bodyStartY;
            activeHeaderShiftY = 0f;
            currentPage = new PositionedPage { PageIndex = pageIndex };
            result.Pages.Add(currentPage);
            placed.Clear();
            bands.Clear();
            bandStartY = float.NaN;
            bandBreakAfterAvoid = false;

            float stampY = pageTopMarginPt;
            if (tableHeaders is { Count: > 0 })
            {
                foreach (TableHeaderRepeatGroup group in tableHeaders)
                {
                    if (bodyStartY >= group.HeaderStartY + group.HeaderHeight - 0.5f &&
                        bodyStartY < group.TableEndY &&
                        group.HeaderHeight < pageBodyHeight * 0.5f)
                    {
                        foreach (PositionedElement he in group.HeaderElements)
                        {
                            float hLocalY = (he.Position.Y - group.HeaderStartY) + stampY;
                            currentPage.Elements.Add(new PositionedElement
                            {
                                Position = new Rect(he.Position.X, hLocalY, he.Position.Width, he.Position.Height),
                                Source = he.Source,
                                RenderedText = he.RenderedText,
                                FontFamily = he.FontFamily,
                                Bold = he.Bold,
                                Italic = he.Italic,
                                PageIndex = pageIndex
                            });
                        }
                        activeHeaderShiftY = group.HeaderHeight;
                        stampY += group.HeaderHeight;
                        break;
                    }
                }
            }

            // Repeat the active group headers (outermost first) under the
            // column header, so a group spanning pages stays identified at
            // every nesting level. Skipped when the stamped block would eat
            // half the page (pathological header heights).
            List<RepeatRowBand> activeBands = ActiveBandsAt(bodyStartY, repeatRows);
            float bandsHeight = activeBands.Sum(b => b.Height);
            if (activeBands.Count > 0 &&
                activeHeaderShiftY + bandsHeight < pageBodyHeight * 0.5f)
            {
                foreach (RepeatRowBand band in activeBands)
                {
                    foreach (PositionedElement be in band.Elements)
                    {
                        float bLocalY = (be.Position.Y - band.StartY) + stampY;
                        currentPage.Elements.Add(new PositionedElement
                        {
                            Position = new Rect(be.Position.X, bLocalY, be.Position.Width, be.Position.Height),
                            Source = be.Source,
                            RenderedText = be.RenderedText,
                            FontFamily = be.FontFamily,
                            Bold = be.Bold,
                            Italic = be.Italic,
                            PageIndex = pageIndex
                        });
                    }
                    stampY += band.Height;
                }
                activeHeaderShiftY += bandsHeight;
            }
        }

        // OrderBy buffers its keys before yielding. Preserve stable ties without
        // materializing an additional list of the entire document.
        // Explicit orphans/widows: line Ys per paragraph run (same InlineBox source).
        Dictionary<BoxNode, List<float>>? paragraphLines = null;
        foreach (var e in elements)
        {
            if (e.Source is InlineBox ib && (ib.Orphans > 0 || ib.Widows > 0) && e.RenderedText != null)
            {
                paragraphLines ??= new Dictionary<BoxNode, List<float>>();
                if (!paragraphLines.TryGetValue(ib, out List<float>? ys))
                    paragraphLines[ib] = ys = new List<float>();
                if (ys.Count == 0 || Math.Abs(ys[^1] - e.Position.Y) > 0.5f)
                    ys.Add(e.Position.Y);
            }
        }
        foreach (List<float> ys in paragraphLines?.Values ?? Enumerable.Empty<List<float>>())
            ys.Sort();

        float pendingBreakAfterY = float.NaN;
        float pendingBreakAfterBottom = float.NaN;
        float lastForcedBreakY = float.NaN;
        // Text runs sort by their shared line baseline: fallback faces give
        // same-line runs different tops, and sorting by top scrambled
        // mixed-script lines out of reading order in the content stream.
        // No X tiebreak: OrderBy is stable, so same-line runs keep layout
        // (logical) order — an X sort would reverse RTL word order.
        foreach (var el in elements
                     .OrderBy(e => float.IsNaN(e.BaselineY) ? e.Position.Y : e.BaselineY))
        {
            var src = el.Source;

            bool breakBefore = string.Equals(src.PageBreakBefore, "always", StringComparison.OrdinalIgnoreCase);
            // A pending break-after fires at the first element below the leaf that
            // declared it, but not at a same-line sibling whose top is merely
            // offset within the line box (baseline-aligned text next to a taller
            // inline-block): that sibling still belongs to the broken-after line.
            bool forceBreak = breakBefore
                || (!float.IsNaN(pendingBreakAfterY) && el.Position.Y > pendingBreakAfterY + 0.5f
                    && el.Position.Y >= pendingBreakAfterBottom - 0.5f);
            // Container + leaf elements of the same forced break share ~the same Y:
            // honor it once.
            if (forceBreak && !float.IsNaN(lastForcedBreakY)
                && Math.Abs(el.Position.Y - lastForcedBreakY) <= 0.5f)
                forceBreak = false;
            if (forceBreak)
            {
                pendingBreakAfterY = float.NaN;
                pendingBreakAfterBottom = float.NaN;
                lastForcedBreakY = el.Position.Y;
            }

            float elBottom = el.Position.Y + el.Position.Height;
            // An element taller than a whole page is a container (table/block whose
            // children paginate individually): it must not force a break before
            // itself, or a multi-page table following a heading would always start
            // on a fresh page leaving the heading orphaned.
            bool naturalBreak = el.Position.Height <= pageBodyHeight &&
                (elBottom - pageBodyStart + activeHeaderShiftY) > pageBodyHeight;
            // A paragraph container with explicit orphans/widows must not break as a
            // unit: its lines paginate individually and the orphan/widow walk-back
            // below decides where the break lands.
            if (naturalBreak && src is not InlineBox && (src.Orphans > 0 || src.Widows > 0))
                naturalBreak = false;

            // A natural break is futile when this element starts no lower than the content already
            // on the page: the new page would begin at the same offset and the element would
            // overflow identically, leaving only the earlier same-Y boxes (e.g. a full-page
            // wrapper's background) behind on a blank page. Let it overflow into the margin instead.
            if (naturalBreak && placed.Count > 0 && el.Position.Y <= placed.Min(pe => pe.ContY) + 0.5f)
                naturalBreak = false;

            // Never break away from an empty page: a forced break on the first element
            // (or an element taller than a page, PITFALL 4) must land here, not leave
            // a blank page behind.
            if ((forceBreak || naturalBreak) && placed.Count > 0)
            {
                bool keepWithPrevious = !forceBreak &&
                    (bandBreakAfterAvoid ||
                     string.Equals(src.PageBreakBefore, "avoid", StringComparison.OrdinalIgnoreCase));

                // Orphans/widows walk-back for an explicit paragraph run: move the
                // paragraph lines that would strand at this page bottom (orphans) or
                // leave too few lines for the next page top (widows) with the break.
                float orphanWidowMoveY = float.NaN;
                if (!forceBreak && paragraphLines != null && src is InlineBox para
                    && paragraphLines.TryGetValue(para, out List<float>? lineYs)
                    && lineYs.Count > 1)
                {
                    int breakLine = lineYs.FindIndex(ly => Math.Abs(ly - el.Position.Y) <= 0.5f);
                    if (breakLine > 0)
                    {
                        int linesBefore = lineYs.Count(ly => ly >= pageBodyStart - 0.5f && ly < el.Position.Y - 0.5f);
                        int linesAfter = lineYs.Count - breakLine;
                        bool startsHere = lineYs[0] >= pageBodyStart - 0.5f;
                        int moveLines = 0;
                        if (para.Orphans > 0 && startsHere && linesBefore > 0 && linesBefore < para.Orphans)
                            moveLines = linesBefore;
                        else if (para.Widows > 0 && linesAfter < para.Widows && linesBefore > para.Widows - linesAfter)
                            moveLines = para.Widows - linesAfter;
                        if (moveLines > 0 && moveLines <= linesBefore)
                        {
                            float candidateY = lineYs[breakLine - moveLines];
                            bool remains = placed.Any(pe => pe.ContY < candidateY - 0.5f);
                            if (remains && elBottom - candidateY <= pageBodyHeight)
                                orphanWidowMoveY = candidateY;
                        }
                    }
                }

                // Orphan walk-back: the move starts at the earliest band of the
                // keep-together chain — consecutive break-after:avoid bands
                // (nested group headers + first detail row), extended through
                // subtotal bands when this row itself is break-before:avoid
                // (detail + inner subtotal + outer subtotal move together).
                // If the full chain cannot fit on one page, fall back to
                // moving just the last band; if that cannot move either, break
                // plainly (the repeated group headers still identify the row).
                float moveStartY = orphanWidowMoveY;
                bool suppressBreak = false;
                if (forceBreak && breakBefore)
                {
                    // The break was propagated to the container's first leaf, but
                    // same-line siblings can sort before that leaf: a taller
                    // inline-block/replaced box starts higher in the line box than
                    // baseline-aligned text, and the container's own box starts at
                    // the line top. Those elements overlap the leaf's band and
                    // belong on the new page with it; walk them back instead of
                    // stranding them (e.g. a form-field placeholder) on this page.
                    bool Overlaps(float contY, float height) =>
                        contY < elBottom - 0.5f && contY + height > el.Position.Y + 0.5f;
                    // Same-line siblings end within the line band; containers
                    // (table/wrapper boxes) extend far below it and must not be
                    // walked back with the leaf.
                    var stranded = placed
                        .Where(pe => pe.Element.Position.Height <= pageBodyHeight
                                     && Overlaps(pe.ContY, pe.Element.Position.Height)
                                     && pe.ContY + pe.Element.Position.Height
                                        <= elBottom + el.Position.Height)
                        .ToList();
                    if (stranded.Count > 0)
                    {
                        float candidateY = stranded.Min(pe => pe.ContY);
                        bool remains = placed.Any(pe => pe.ContY < candidateY - 0.5f
                            && !Overlaps(pe.ContY, pe.Element.Position.Height));
                        if (!remains)
                        {
                            // Everything on this page is part of the broken-before
                            // line: breaking would leave a blank page behind.
                            suppressBreak = true;
                        }
                        else if (elBottom - candidateY <= pageBodyHeight)
                        {
                            moveStartY = candidateY;
                        }
                    }
                }
                if (keepWithPrevious && bands.Count > 0)
                {
                    int startBand = bands.Count - 1;
                    while (startBand > 0 &&
                           (bands[startBand - 1].BreakAfterAvoid ||
                            (string.Equals(src.PageBreakBefore, "avoid", StringComparison.OrdinalIgnoreCase) &&
                             bands[startBand].Kind == "subtotal")))
                        startBand--;

                    for (int candidate = startBand; candidate < bands.Count; candidate++)
                    {
                        float candidateY = bands[candidate].StartY;
                        float headerShift = HeaderShiftFor(
                            candidateY, tableHeaders, repeatRows, pageBodyHeight);
                        bool canMove =
                            placed.Any(p => p.ContY < candidateY - 0.5f) && // not the page's first content
                            (elBottom - candidateY + headerShift) <= pageBodyHeight;
                        if (canMove)
                        {
                            moveStartY = candidateY;
                            break;
                        }
                    }
                }

                if (!float.IsNaN(moveStartY))
                {
                    var band = placed.Where(p => p.ContY >= moveStartY - 0.5f).ToList();
                    foreach ((PositionedElement bandElement, _) in band)
                        currentPage.Elements.Remove(bandElement);
                    StartNewPage(moveStartY);
                    foreach ((PositionedElement bandElement, float contY) in band)
                    {
                        bandElement.Position = new Rect(
                            bandElement.Position.X,
                            contY - pageBodyStart + activeHeaderShiftY + pageTopMarginPt,
                            bandElement.Position.Width,
                            bandElement.Position.Height);
                        bandElement.PageIndex = pageIndex;
                        currentPage.Elements.Add(bandElement);
                        placed.Add((bandElement, contY));
                        TrackBand(bandElement.Source, contY, ref bandStartY, ref bandBreakAfterAvoid, bands);
                    }
                }
                else if (!suppressBreak)
                {
                    StartNewPage(el.Position.Y);
                }
            }

            // Translate from continuous Y to page-local Y (body starts at the effective top margin).
            float localY = el.Position.Y - pageBodyStart + activeHeaderShiftY + pageTopMarginPt;

            float continuousY = el.Position.Y;
            bool reuse = ownsElements && retained?.Contains(el) != true;
            var placedElement = reuse ? el : new PositionedElement
            {
                Source = src, RenderedText = el.RenderedText,
                FontFamily = el.FontFamily, Bold = el.Bold, Italic = el.Italic
            };
            placedElement.Position = new Rect(el.Position.X, localY, el.Position.Width, el.Position.Height);
            placedElement.PageIndex = pageIndex;
            currentPage.Elements.Add(placedElement);
            placed.Add((placedElement, continuousY));
            TrackBand(src, continuousY, ref bandStartY, ref bandBreakAfterAvoid, bands);
            if (string.Equals(src.PageBreakAfter, "always", StringComparison.OrdinalIgnoreCase))
            {
                pendingBreakAfterY = continuousY;
                pendingBreakAfterBottom = continuousY + el.Position.Height;
            }
        }
    }

    // A new row band starts at each table-cell Y greater than the current band's;
    // any cell in the band may request break-after:avoid (keep with next row).
    private static void TrackBand(
        BoxNode src, float contY, ref float bandStartY, ref bool bandBreakAfterAvoid,
        List<(float StartY, bool BreakAfterAvoid, string? Kind)> bands)
    {
        if (src is not TableCellBox) return;
        if (float.IsNaN(bandStartY) || contY > bandStartY + 0.5f)
        {
            bandStartY = contY;
            bandBreakAfterAvoid = false;
            bands.Add((contY, false, src.Source?.GetAttribute("data-mr-row")));
        }
        if (string.Equals(src.PageBreakAfter, "avoid", StringComparison.OrdinalIgnoreCase))
        {
            bandBreakAfterAvoid = true;
            if (bands.Count > 0)
                bands[^1] = (bands[^1].StartY, true, bands[^1].Kind);
        }
    }

    // Group-header bands active at a page starting at continuous Y
    // `bodyStartY`: one per level (the latest opened), outermost first.
    private static List<RepeatRowBand> ActiveBandsAt(
        float bodyStartY, IReadOnlyList<RepeatRowBand>? repeatRows)
    {
        if (repeatRows is not { Count: > 0 }) return new List<RepeatRowBand>();
        return repeatRows
            .Where(b => b.IsActiveAt(bodyStartY))
            .GroupBy(b => b.Level)
            .Select(g => g.OrderByDescending(b => b.StartY).First())
            .OrderBy(b => b.Level)
            .ToList();
    }

    // Height of the repeating <thead> that would be stamped on a page starting at
    // continuous Y `bodyStartY` (0 when the page does not begin inside a table body).
    private static float HeaderShiftFor(
        float bodyStartY, IReadOnlyList<TableHeaderRepeatGroup>? tableHeaders,
        IReadOnlyList<RepeatRowBand>? repeatRows, float pageBodyHeight)
    {
        float shift = 0f;
        if (tableHeaders is { Count: > 0 })
        {
            foreach (TableHeaderRepeatGroup group in tableHeaders)
            {
                if (bodyStartY >= group.HeaderStartY + group.HeaderHeight - 0.5f &&
                    bodyStartY < group.TableEndY &&
                    group.HeaderHeight < pageBodyHeight * 0.5f)
                {
                    shift = group.HeaderHeight;
                    break;
                }
            }
        }
        float bandsHeight = ActiveBandsAt(bodyStartY, repeatRows).Sum(b => b.Height);
        if (shift + bandsHeight < pageBodyHeight * 0.5f)
            shift += bandsHeight;
        return shift;
    }

    // Collect link annotations: scan positioned elements for InlineBox.LinkHref.
    private static void CollectLinkAnnotations(PositionedPageList result)
    {
        for (int p = 0; p < result.Pages.Count; p++)
        {
            foreach (var el in result.Pages[p].Elements)
            {
                if (el.Source is InlineBox linkBox && linkBox.LinkHref != null)
                {
                    result.Pages[p].LinkAnnotations.Add(new LinkAnnotation(
                        linkBox.LinkHref,
                        el.Position.X,
                        el.Position.Y,
                        el.Position.Width,
                        el.Position.Height,
                        p));
                }
            }
        }
    }

    // Counter substitution for BODY inline text (header/footer counters are substituted at stamp time).
    // pageNumberOffset: pages preceding this layout in a merged document (RenderMultiPageAsync), so
    // counter(page) is the GLOBAL page number; 0 for a standalone document.
    private static void SubstituteBodyCounters(PositionedPageList result, int totalPages, int pageNumberOffset)
    {
        for (int p = 0; p < result.Pages.Count; p++)
        {
            int oneBased = pageNumberOffset + p + 1;
            foreach (var el in result.Pages[p].Elements)
            {
                if (el.Source is not InlineBox inlineBox) continue;
                if (string.IsNullOrEmpty(inlineBox.Text)) continue;
                if (!inlineBox.Text.Contains("counter(", StringComparison.Ordinal)) continue;

                result.HasPageCounters = true;
                inlineBox.Text = SubstituteCounters(inlineBox.Text, oneBased, totalPages) ?? inlineBox.Text;
                if (el.RenderedText is not null)
                    el.RenderedText = SubstituteCounters(el.RenderedText, oneBased, totalPages);
            }
        }
    }

    // Stamp the rendered running header/footer onto every page, cloning elements (footer translated
    // to the bottom band) and substituting page counters per page. Adds separator rules when requested.
    private static void StampRunningContent(
        PositionedPageList result,
        RenderedRunningContent? running,
        float pageWidth,
        float pageHeight,
        int totalPages,
        int pageNumberOffset)
    {
        if (running is null || (!running.HasHeader && !running.HasFooter)) return;

        result.HasPageCounters |= running.HeaderElements.Concat(running.FooterElements).Any(el =>
            el.Source is InlineBox box && box.Text?.Contains("counter(", StringComparison.Ordinal) == true);
        float lineX = running.ContentLeftPt;
        float lineW = running.ContentWidthPt > 0f ? running.ContentWidthPt : pageWidth;

        for (int p = 0; p < result.Pages.Count; p++)
        {
            var page = result.Pages[p];
            int oneBased = pageNumberOffset + p + 1;

            var band = running.ForPage?.Invoke(oneBased) ?? running;

            // Header band at top: band-local Y from the page top, lowered by the header spacing offset.
            foreach (var el in band.HeaderElements)
                page.Elements.Add(CloneStamped(el, band.HeaderOffsetPt + el.Position.Y, oneBased, totalPages, p));

            if (running.HeaderShowLine && running.HeaderBandPt > 0f)
                page.Elements.Add(SeparatorRect(lineX, (band.HeaderRuleBottomPt ?? running.HeaderBandPt) - LineThicknessPt, lineW, running.LineColor, p));

            // Footer band at bottom: translate band-local Y into [pageHeight − footerBandPt, pageHeight],
            // below the footer spacing gap when one is set.
            float footerTop = pageHeight - running.FooterBandPt + band.FooterOffsetPt;
            foreach (var el in band.FooterElements)
                page.Elements.Add(CloneStamped(el, footerTop + el.Position.Y, oneBased, totalPages, p));

            if (running.FooterShowLine && running.FooterBandPt > 0f)
                page.Elements.Add(SeparatorRect(lineX, footerTop, lineW, running.LineColor, p));
        }
    }

    private static PositionedElement CloneStamped(
        PositionedElement el, float newY, int oneBased, int totalPages, int pageIndex)
    {
        BoxNode source = el.Source;

        // GlyphCollector reads InlineBox.Text (the source text), NOT RenderedText. The stamped
        // source still holds the literal "counter(page)/counter(pages)" — with no digits — so the
        // page-number glyphs would never enter the font subset and would render blank. Clone the
        // InlineBox with the per-page substituted Text so the digits are collected for THIS family.
        if (source is InlineBox ib && ib.Text is { } t && t.Contains("counter(", StringComparison.Ordinal))
        {
            source = new InlineBox
            {
                Text = SubstituteCounters(t, oneBased, totalPages),
                FontFamilies = ib.FontFamilies,
                FontSize = ib.FontSize,
                Italic = ib.Italic,
                Color = ib.Color,
                VerticalAlign = ib.VerticalAlign,
                LineHeightFactor = ib.LineHeightFactor,
                TextDecoration = ib.TextDecoration,
                LinkHref = ib.LinkHref,
                Bold = ib.Bold,
                TextTransform = ib.TextTransform,
                WhiteSpace = ib.WhiteSpace,
                WordBreak = ib.WordBreak,
                Display = ib.Display,
            };
        }

        return new PositionedElement
        {
            // The (possibly cloned) source is never shared-mutated across pages; the per-page
            // RenderedText carries the substituted page numbers, which the writer prefers.
            Source = source,
            RenderedText = SubstituteCounters(el.RenderedText, oneBased, totalPages),
            FontFamily = el.FontFamily,
            Bold = el.Bold,
            Italic = el.Italic,
            Position = new Rect(el.Position.X, newY, el.Position.Width, el.Position.Height),
            PageIndex = pageIndex
        };
    }

    // A thin filled rectangle drawn via an empty InlineBox carrying BackgroundColor — the writer
    // fills BackgroundColor for any source box regardless of type.
    private static PositionedElement SeparatorRect(
        float x, float y, float width, string? color, int pageIndex) =>
        new()
        {
            Source = new InlineBox { Text = null, BackgroundColor = color ?? "#888888" },
            Position = new Rect(x, y, width, LineThicknessPt),
            PageIndex = pageIndex
        };

    internal static string? SubstituteCounters(string? s, int oneBased, int totalPages)
    {
        if (string.IsNullOrEmpty(s) || !s.Contains("counter(", StringComparison.Ordinal))
            return s;
        return s
            .Replace("counter(pages)", totalPages.ToString(), StringComparison.Ordinal)
            .Replace("counter(page)", oneBased.ToString(), StringComparison.Ordinal);
    }
}
