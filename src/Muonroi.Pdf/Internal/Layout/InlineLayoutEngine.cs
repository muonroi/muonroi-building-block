namespace Muonroi.Pdf.Internal.Layout;

internal sealed class InlineLayoutEngine
{
    // Lays out the block content of atomic inline-blocks. Set by the owning BlockLayoutEngine;
    // a standalone engine (unit tests) creates its own on first use.
    private BlockLayoutEngine? _blockEngine;

    internal BlockLayoutEngine BlockEngine
    {
        get => _blockEngine ??= new BlockLayoutEngine();
        set => _blockEngine = value;
    }

    // An inline-block laid out at a reference origin: its elements are shifted onto the line
    // once the line box is committed (CSS 2.1 §10.8.1). Baseline is measured from the top
    // margin edge.
    private sealed class AtomicInline
    {
        public required BlockBox Box { get; init; }
        public required List<PositionedElement> Elements { get; init; }
        public float RefX { get; init; }
        public float Baseline { get; init; }
    }

    // CSS white space (CSS 2.1 §16.6): collapsed by white-space normal/nowrap. Excludes U+200B,
    // which is a break opportunity, not white space, and must not become a visible space.
    private static readonly char[] CssWhitespace = { ' ', '\t', '\n', '\r', '\f' };
    // Separators that mark word boundaries in inline text content.
    private static readonly char[] WordSeparators = { ' ', '\t', '\n', '\r', '​' };

    private static bool IsPlainText(InlineBox run) =>
        run is { Source.IsText: true, Text.Length: > 0, FontSize: > 0f,
                 WordBreak: null, WhiteSpace: null, Position: null, MarginTop: 0f }
        && string.IsNullOrEmpty(run.Source.GetAttribute("data-mr-field"));

    internal static bool IsSingleWord(InlineBox run) =>
        IsPlainText(run) && run.Text.AsSpan().IndexOfAny(WordSeparators) < 0;

    internal static float SingleLineHeight(InlineBox run, ITextMetrics metrics) =>
        MathF.Max(0f, metrics.GetLineHeight(run.FontFamily, run.FontSize)) * run.LineHeightFactor;

    private static float MeasureCharacters(InlineBox box, ITextMetrics metrics, ReadOnlySpan<char> text)
    {
        float width = 0f;
        foreach (char ch in text)
            width += metrics.GetCharWidth(ch, box.FontFamily, box.FontSize, box.Bold, box.Italic);
        return width;
    }

    // Measure and emit short, single-style lines using the same space and width
    // arithmetic as Fit and CommitLine. Never emit a partial line on fallback.
    internal static bool TryPlainLine(InlineBox run, LayoutContext context, float available,
        string? align, float x, float y, List<PositionedElement>? output, int pageIndex, out float height)
    {
        height = 0f;
        if (run.Text is not { } raw || run.VerticalAlign != "baseline" || run.LinkHref != null || !IsPlainText(run))
            return false;

        string text = run.TextTransform == "uppercase" ? raw.ToUpperInvariant() : raw;
        if (text.Contains("counter(", StringComparison.Ordinal)) return false;

        const int maxWords = 8;
        Span<Range> words = stackalloc Range[maxWords + 1];
        int count = 1;
        words[0] = Range.All;
        if (text.AsSpan().IndexOfAny(WordSeparators) >= 0)
        {
            count = text.AsSpan().SplitAny(words, WordSeparators, StringSplitOptions.RemoveEmptyEntries);
            if (count is 0 or > maxWords) return false;
        }

        var metrics = context.TextMetrics;
        float space = count == 1 ? 0f : metrics.GetCharWidth(' ', run.FontFamily, run.FontSize, run.Bold, run.Italic);
        Span<float> widths = stackalloc float[maxWords];
        float total = 0f;
        for (int i = 0; i < count; i++)
        {
            widths[i] = MeasureCharacters(run, metrics, text.AsSpan(words[i]));
            if (i != 0 && (total == 0f || total >= available)) return false;
            if (i != 0) total += space;
            total += widths[i];
            if (i != 0 && total > available) return false;
        }

        float glyphHeight = metrics.GetLineHeight(run.FontFamily, run.FontSize);
        height = MathF.Max(0f, glyphHeight) * run.LineHeightFactor;
        if (output == null) return true;

        float offset = align switch
        {
            "right" => available - total,
            "center" => (available - total) / 2f,
            _ => 0f
        };
        if (height == 0f) y -= glyphHeight / 2f;
        for (int i = 0; i < count; i++)
        {
            output.Add(new PositionedElement
            {
                Source = run, RenderedText = text[words[i]], PageIndex = pageIndex,
                Position = new Rect(x + offset, y, widths[i], glyphHeight)
            });
            offset += widths[i] + space;
        }
        return true;
    }

    public float Layout(IEnumerable<BoxNode> inlineChildren, LayoutContext context, List<PositionedElement> output, int pageIndex, PositionedPage? page = null)
    {
        var metrics = context.TextMetrics;
        // Pagination replaces the tokens only after line layout. Reserve the
        // printed digit width for alignment, keeping the tokens for stamping.
        float MeasureWord(InlineBox box, string word)
        {
            int pages = Math.Max(1, context.TotalPages);
            string printed = PaginationEngine.SubstituteCounters(word, pages, pages) ?? word;
            return MeasureCharacters(box, metrics, printed);
        }

        // CSS 2.1 §9.5: inline content must be narrowed by any active floats in the same BFC.
        // Fix A2: use ContentOriginX as the left baseline inside table cells (ContentOriginX > 0
        // means the enclosing CellContext has set an absolute cell column X as the origin).
        // W14: use FloatPlacementSolver.AvailableWidthAtY for line-box X/width instead of cursor fields.
        // 8.12a: pass estimated line-height to the pre-check so float exclusion bands are detected
        // correctly. Use the dominant font's GetLineHeight from the first inline box; fall back to
        // 12pt (InlineBox default font size) when no inline box precedes the loop.
        float xOrigin = context.ContentOriginX > 0f ? context.ContentOriginX : context.PageMarginLeftPt;
        var cbInline = new ContainingBlock(xOrigin, context.AvailableWidth);
        // Peek at the first InlineBox to derive the estimated line height for the pre-check.
        // Most paragraphs and cells start with a leaf run. Avoid walking that tree
        // twice, but keep nested formatting and forced breaks on the normal path.
        InlineBox? firstInlineBox = inlineChildren is IReadOnlyList<BoxNode> { Count: > 0 } nodes
            && nodes[0] is InlineBox { Text: not null } leaf
            ? leaf
            : inlineChildren.SelectMany(FlattenInline).OfType<InlineBox>().FirstOrDefault();
        float estimatedLineHeight = firstInlineBox != null
            ? metrics.GetLineHeight(firstInlineBox.FontFamily, firstInlineBox.FontSize)
            : 12f; // conservative default — InlineBox.FontSize default is 12pt
        float lineY = context.CurrentY;
        var (solvedStartX, solvedAvailWidth) = FloatPlacementSolver.AvailableWidthAtY(lineY, estimatedLineHeight, cbInline, context.Exclusions);
        // CSS 2.1 §9.5: a line box with no room beside the floats moves down until a float ends.
        while (solvedAvailWidth < FloatPlacementSolver.MinLineRoomPt
            && FloatPlacementSolver.NextBottom(lineY, estimatedLineHeight, context.Exclusions) is float below && below > lineY)
        {
            lineY = below;
            (solvedStartX, solvedAvailWidth) = FloatPlacementSolver.AvailableWidthAtY(lineY, estimatedLineHeight, cbInline, context.Exclusions);
        }
        bool roomBesideFloats = solvedAvailWidth >= FloatPlacementSolver.MinLineRoomPt;
        float startX = roomBesideFloats ? solvedStartX : xOrigin;
        float availWidth = roomBesideFloats ? solvedAvailWidth : context.AvailableWidth; // safety: degenerate float state
        // The space skipped below the floats belongs to this inline content's height.
        float totalHeight = lineY - context.CurrentY;

        if (inlineChildren is IReadOnlyList<BoxNode> runs && runs is [InlineBox single]
            && TryPlainLine(single, context, availWidth, context.TextAlign, startX, lineY, output, pageIndex, out float height))
            return totalHeight + height;

        // A word token: the text to render, its measured width, and the box it belongs to.
        // Height > 0 marks a sized token (data-mr-field placeholder): it takes
        // part in line layout like a replaced element instead of a text word.
        // Atomic != null marks an inline-block; Box is then its strut (font for spaces).
        // Space is false when the token is glued to the previous one (no source whitespace).
        var pendingWords = new List<(InlineBox Box, string Word, float Width, float Height, AtomicInline? Atomic, bool Space)>();
        float lineX = 0f;

        // CSS 2.1 §16.6: white-space:nowrap suppresses the break opportunity between two
        // adjacent nowrap runs too, not only inside one run (e.g. a label and its value inside
        // a nowrap inline-block).
        bool NoWrapJoin(InlineBox next) =>
            next.WhiteSpace == "nowrap" && pendingWords.Count > 0 && pendingWords[^1].Box.WhiteSpace == "nowrap";

        // Line width once a token of 'width' is placed. When it does not fit, the line is
        // committed first; a token glued to the previous one takes its whole glued run to the
        // next line, because there is no break opportunity inside it (CSS 2.1 §16.6.1). A line
        // that is one glued run overflows instead.
        float Fit(float width, float spaceWidth, bool space, bool canBreak)
        {
            float needed = lineX == 0f ? width : lineX + (space ? spaceWidth : 0f) + width;
            if (needed <= availWidth || lineX == 0f || !canBreak)
                return needed;
            if (space)
            {
                CommitLine(isLastLine: false);
                return width;
            }
            int runStart = pendingWords.Count - 1;
            while (runStart > 0 && !pendingWords[runStart].Space)
                runStart--;
            if (runStart == 0)
                return needed;
            var carried = pendingWords.GetRange(runStart, pendingWords.Count - runStart);
            pendingWords.RemoveRange(runStart, carried.Count);
            CommitLine(isLastLine: false);
            float carriedWidth = 0f;
            for (int ci = 0; ci < carried.Count; ci++)
            {
                var token = carried[ci];
                if (ci > 0 && token.Space)
                    carriedWidth += metrics.GetCharWidth(' ', token.Box.FontFamily, token.Box.FontSize, token.Box.Bold, token.Box.Italic);
                carriedWidth += token.Width;
                pendingWords.Add(token);
            }
            lineX = carriedWidth;
            return carriedWidth + width;
        }

        void CommitLine(bool isLastLine)
        {
            if (pendingWords.Count == 0) return;

            float lineAscender = 0f;
            float lineHeight = 0f;
            InlineBox? dominantBox = null;
            float dominantFontSize = 0f;
            bool hasAtomic = false;
            foreach (var (box, _, _, tokenHeight, atomic, _) in pendingWords)
            {
                float asc = metrics.GetAscender(box.FontFamily, box.FontSize);
                if (atomic != null)
                {
                    // The strut keeps a text line's height; the box's baseline may sit lower.
                    hasAtomic = true;
                    asc = MathF.Max(asc, atomic.Baseline);
                    if (asc > lineAscender) lineAscender = asc;
                    float strutHeight = metrics.GetLineHeight(box.FontFamily, box.FontSize);
                    if (strutHeight > lineHeight) lineHeight = strutHeight;
                    continue;
                }
                float lh = MathF.Max(metrics.GetLineHeight(box.FontFamily, box.FontSize), tokenHeight);
                if (asc > lineAscender) lineAscender = asc;
                if (lh > lineHeight) lineHeight = lh;
                if (box.FontSize > dominantFontSize)
                {
                    dominantFontSize = box.FontSize;
                    dominantBox = box;
                }
            }

            // Scale line height by dominant box's LineHeightFactor
            if (dominantBox != null && dominantBox.LineHeightFactor != 1.0f)
                lineHeight *= dominantBox.LineHeightFactor;

            // With an inline-block on the line the shared baseline can sit below a text run's
            // ascender, so the line box must reach the bottom of every token below it.
            if (hasAtomic)
            {
                float requiredHeight = lineHeight;
                foreach (var (box, _, _, tokenHeight, atomic, _) in pendingWords)
                {
                    float bottom = atomic != null
                        ? AtomicTop(atomic, box, tokenHeight, lineAscender, lineHeight) + tokenHeight
                        : lineAscender - metrics.GetAscender(box.FontFamily, box.FontSize)
                          + metrics.GetLineHeight(box.FontFamily, box.FontSize);
                    if (bottom > requiredHeight) requiredHeight = bottom;
                }
                lineHeight = requiredHeight;
            }

            // Compute total line width for alignment
            float totalLineWidth = 0f;
            int wordCount = pendingWords.Count;
            for (int wi = 0; wi < wordCount; wi++)
            {
                var (box, _, wordWidth, _, _, _) = pendingWords[wi];
                totalLineWidth += wordWidth;
                if (wi < wordCount - 1 && pendingWords[wi + 1].Space)
                {
                    float sw = metrics.GetCharWidth(' ', box.FontFamily, box.FontSize, box.Bold, box.Italic);
                    totalLineWidth += sw;
                }
            }

            // Compute x-offset based on text-align
            string? textAlign = context.TextAlign;
            float wordOffsetX = textAlign switch
            {
                "right" => availWidth - totalLineWidth,
                "center" => (availWidth - totalLineWidth) / 2f,
                "justify" when !isLastLine && wordCount > 1 => 0f, // gap distributed below
                _ => 0f // left (default)
            };

            // For justify: compute gap bonus per inter-word space
            // Only real spaces stretch; glued tokens stay together.
            float gapBonus = 0f;
            int spaceCount = 0;
            for (int wi = 1; wi < wordCount; wi++)
                if (pendingWords[wi].Space) spaceCount++;
            if (textAlign == "justify" && !isLastLine && spaceCount > 0)
            {
                float extraSpace = availWidth - totalLineWidth;
                gapBonus = extraSpace / spaceCount;
            }

            float currentX = wordOffsetX;
            for (int wi = 0; wi < wordCount; wi++)
            {
                var (box, word, wordWidth, tokenHeight, atomic, _) = pendingWords[wi];
                bool spaceAfter = wi + 1 < wordCount && pendingWords[wi + 1].Space;
                if (atomic != null)
                {
                    float atomicY = lineY + AtomicTop(atomic, box, tokenHeight, lineAscender, lineHeight);
                    PlaceAtomic(atomic, startX + currentX, atomicY, pageIndex, output);
                    currentX += spaceAfter
                        ? wordWidth + metrics.GetCharWidth(' ', box.FontFamily, box.FontSize, box.Bold, box.Italic) + gapBonus
                        : wordWidth;
                    continue;
                }
                float boxHeight = tokenHeight > 0f
                    ? tokenHeight
                    : metrics.GetLineHeight(box.FontFamily, box.FontSize);
                float boxAscender = metrics.GetAscender(box.FontFamily, box.FontSize);

                float yOffset = tokenHeight > 0f
                    ? 0f // sized placeholder token: top-aligned in the line box
                    : box.VerticalAlign switch
                    {
                        "top" => 0f,
                        "middle" => (lineHeight - boxHeight) / 2f,
                        "bottom" => lineHeight - boxHeight,
                        _ => lineAscender - boxAscender // "baseline" default
                    };

                float wordX = startX + currentX;
                // A zero-height line still paints glyphs centered on its baseline band.
                float wordY = lineHeight == 0f ? lineY - boxHeight / 2f : lineY + yOffset;

                output.Add(new PositionedElement
                {
                    Source = box,
                    RenderedText = word,
                    Position = new Rect(wordX, wordY, wordWidth, boxHeight),
                    PageIndex = pageIndex
                });

                // Collect link annotation if this word has a link href
                if (box.LinkHref != null && page != null)
                {
                    page.LinkAnnotations.Add(new LinkAnnotation(
                        box.LinkHref, wordX, wordY, wordWidth, boxHeight, pageIndex));
                }

                float spaceWidth = metrics.GetCharWidth(' ', box.FontFamily, box.FontSize, box.Bold, box.Italic);
                currentX += spaceAfter ? wordWidth + spaceWidth + gapBonus : wordWidth;
            }

            lineY += lineHeight;
            totalHeight += lineHeight;
            pendingWords.Clear();
            lineX = 0f;
        }

        foreach (var node in inlineChildren)
        {
            foreach (var flat in FlattenInline(node))
            {
                // A forced line break, at the top level or inside an inline element.
                if (flat is LineBreakBox)
                {
                    CommitLine(isLastLine: false);
                    continue;
                }

                // Atomic inline-block: one unbreakable token as wide as its margin box.
                if (flat is BlockBox { IsInlineBlock: true } inlineBlock)
                {
                    InlineBox strut = inlineBlock.InlineStrut ?? firstInlineBox ?? new InlineBox();
                    var (atomic, atomicWidth, atomicHeight) = LayoutAtomic(inlineBlock, context, availWidth, pageIndex);
                    bool atomicSpace = !inlineBlock.GlueBefore;
                    float atomicNeeded = Fit(atomicWidth,
                        metrics.GetCharWidth(' ', strut.FontFamily, strut.FontSize, strut.Bold, strut.Italic),
                        atomicSpace, !NoWrapJoin(strut));
                    pendingWords.Add((strut, string.Empty, atomicWidth, atomicHeight, atomic, atomicSpace));
                    lineX = atomicNeeded;
                    continue;
                }

                if (flat is not InlineBox box) continue;

                // AcroForm placeholder element (<span data-mr-field="key">):
                // lay out as a sized empty token so the field anchor resolver
                // can read its exact page/rectangle after pagination. Any text
                // inside the placeholder is not rendered.
                if (!string.IsNullOrEmpty(box.Source?.GetAttribute("data-mr-field")))
                {
                    float tokenWidth = box.Width > 0f
                        ? box.Width
                        : BoxTreeBuilder.IsSymbolicLength(box.WidthRaw)
                            ? BoxTreeBuilder.ResolveSymbolic(box.WidthRaw, box, availWidth, 120f)
                            : 120f;
                    float tokenHeight = box.Height > 0f
                        ? box.Height
                        : metrics.GetLineHeight(box.FontFamily, box.FontSize);
                    float needed = Fit(tokenWidth,
                        metrics.GetCharWidth(' ', box.FontFamily, box.FontSize, box.Bold, box.Italic),
                        !box.GlueBefore, canBreak: true);
                    pendingWords.Add((box, string.Empty, tokenWidth, tokenHeight, null, !box.GlueBefore));
                    lineX = needed;
                    continue;
                }

                string rawText = box.Text ?? string.Empty;

                // text-transform: uppercase applied at measurement time (Pitfall 5 — width must match render)
                string text = box.TextTransform == "uppercase" ? rawText.ToUpperInvariant() : rawText;

                // white-space:nowrap — treat entire text as one unbreakable token. nowrap collapses
                // whitespace exactly like 'normal' (CSS 2.1 §16.6.1): source newlines/indentation
                // become single spaces and leading/trailing runs are dropped.
                if (box.WhiteSpace == "nowrap")
                {
                    text = string.Join(' ', text.Split(CssWhitespace, StringSplitOptions.RemoveEmptyEntries));
                    if (text.Length == 0) continue;
                    float nobrWidth = MeasureWord(box, text);
                    // Place as a single token; if it overflows, it overflows (corpus use-case)
                    float nobrNeeded = Fit(nobrWidth,
                        metrics.GetCharWidth(' ', box.FontFamily, box.FontSize, box.Bold, box.Italic),
                        !box.GlueBefore, !NoWrapJoin(box));
                    pendingWords.Add((box, text, nobrWidth, 0f, null, !box.GlueBefore));
                    lineX = nobrNeeded;
                    continue;
                }

                // white-space:pre-wrap/pre-line — split on '\n' to get logical lines
                // Only the box's first word can be glued to the previous box.
                bool firstSpace = !box.GlueBefore;

                if (box.WhiteSpace is "pre-wrap" or "pre-line")
                {
                    string[] logicalLines = text.Split('\n');
                    for (int li = 0; li < logicalLines.Length; li++)
                    {
                        string logLine = logicalLines[li];
                        // pre-line: collapse spaces; pre-wrap: preserve spaces (include as tokens)
                        string[] lineWords = box.WhiteSpace == "pre-line"
                            ? logLine.Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries)
                            : logLine.Split(' ');  // pre-wrap: keep spaces as separate tokens

                        float swPre = metrics.GetCharWidth(' ', box.FontFamily, box.FontSize, box.Bold, box.Italic);
                        foreach (var lw in lineWords)
                        {
                            if (lw.Length == 0) continue;
                            float lwWidth = MeasureWord(box, lw);
                            float lwNeeded = Fit(lwWidth, swPre, firstSpace, canBreak: true);
                            pendingWords.Add((box, lw, lwWidth, 0f, null, firstSpace));
                            firstSpace = true;
                            lineX = lwNeeded;
                        }
                        // Each '\n' in the source forces a CommitLine (except after the last segment)
                        if (li < logicalLines.Length - 1)
                            CommitLine(isLastLine: false);
                    }
                    continue;
                }

                if (text.Length == 0) continue;
                ReadOnlySpan<string> words = text.AsSpan().IndexOfAny(WordSeparators) < 0
                    ? [text]
                    : text.Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries);
                if (words.IsEmpty) continue;

                float spaceWidth = metrics.GetCharWidth(' ', box.FontFamily, box.FontSize, box.Bold, box.Italic);

                foreach (var word in words)
                {
                    float wordWidth = MeasureWord(box, word);

                    // Would adding this word (plus an inter-word space if not first on line) exceed
                    // the line width? Fit commits the line (with any glued run) when it would.
                    bool space = firstSpace;
                    firstSpace = true;
                    float neededWidth = Fit(wordWidth, spaceWidth, space, canBreak: true);
                    float gap = space ? spaceWidth : 0f;

                    // Phase 12.4: word-break / overflow-wrap support.
                    // If the word alone is still wider than availWidth and the box requests
                    // character-level breaking (break-all always; break-word only when the
                    // token would otherwise overflow — both conditions are true here), split
                    // the word at character boundaries so cells don't bleed into neighbors.
                    bool charBreakAll = box.WordBreak == "break-all";
                    bool charBreakOnOverflow = box.WordBreak == "break-word" && wordWidth > availWidth;
                    if (charBreakAll || charBreakOnOverflow)
                    {
                        // Emit per-character chunks, committing each line at availWidth.
                        // For break-all we re-measure from scratch ignoring the prior word commit;
                        // for break-word the token was placed on a fresh line by the guard above.
                        float chunkWidth = 0f;
                        var chunkChars = new System.Text.StringBuilder(word.Length);
                        foreach (char ch in word)
                        {
                            float chW = metrics.GetCharWidth(ch, box.FontFamily, box.FontSize, box.Bold, box.Italic);
                            float trial = lineX == 0f
                                ? chunkWidth + chW
                                : (chunkChars.Length == 0 ? lineX + gap + chW : lineX + chW);
                            if (trial > availWidth && (chunkChars.Length > 0 || lineX > 0f))
                            {
                                if (chunkChars.Length > 0)
                                {
                                    pendingWords.Add((box, chunkChars.ToString(), chunkWidth, 0f, null, space));
                                    lineX = lineX == 0f ? chunkWidth : lineX + gap + chunkWidth;
                                    chunkChars.Clear();
                                    chunkWidth = 0f;
                                }
                                CommitLine(isLastLine: false);
                            }
                            chunkChars.Append(ch);
                            chunkWidth += chW;
                        }
                        if (chunkChars.Length > 0)
                        {
                            pendingWords.Add((box, chunkChars.ToString(), chunkWidth, 0f, null, space));
                            lineX = lineX == 0f ? chunkWidth : lineX + gap + chunkWidth;
                        }
                        continue;
                    }

                    // Force-break after a word that is wider than the full line (prevents infinite loop)
                    pendingWords.Add((box, word, wordWidth, 0f, null, space));
                    lineX = neededWidth;

                    if (lineX >= availWidth && pendingWords.Count > 0)
                        CommitLine(isLastLine: false);
                }
            }
        }

        CommitLine(isLastLine: true);
        return totalHeight;
    }

    // The inline stream in document order: text runs, forced breaks and atomic inline-blocks.
    // Inline elements with children (nested inline styles) are opened up into their content.
    private static IEnumerable<BoxNode> FlattenInline(BoxNode node)
    {
        if (node is LineBreakBox or BlockBox { IsInlineBlock: true }
            || node is InlineBox inline && (inline.Text != null || inline.Children.Count == 0))
        {
            yield return node;
            yield break;
        }
        foreach (var child in node.Children)
        foreach (var box in FlattenInline(child))
            yield return box;
    }

    // Top of an inline-block's margin box inside the line box, from its vertical-align
    // (CSS 2.1 §10.8.1); 'baseline' aligns its last line's baseline with the line's baseline.
    private static float AtomicTop(AtomicInline atomic, InlineBox strut, float height, float lineAscender, float lineHeight) =>
        strut.VerticalAlign switch
        {
            "top" => 0f,
            "middle" => (lineHeight - height) / 2f,
            "bottom" => lineHeight - height,
            _ => lineAscender - atomic.Baseline,
        };

    // CSS 2.1 §10.3.9: an inline-block's width is its author width or, when auto, shrink-to-fit:
    // min(max(min-content, available), max-content). Its content is laid out as a block at a
    // reference origin and moved onto the line by PlaceAtomic once the line box is committed.
    private (AtomicInline Atomic, float Width, float Height) LayoutAtomic(
        BlockBox box, LayoutContext context, float lineWidth, int pageIndex)
    {
        const float RefX = 1f;
        float horizontal = box.PaddingLeft + box.PaddingRight + box.BorderLeft + box.BorderRight;
        float available = MathF.Max(0f, lineWidth - box.MarginLeft - box.MarginRight - horizontal);

        BlockLayoutEngine.ResolveSymbolicBoxModel(box, lineWidth);
        horizontal = box.PaddingLeft + box.PaddingRight + box.BorderLeft + box.BorderRight;
        available = MathF.Max(0f, lineWidth - box.MarginLeft - box.MarginRight - horizontal);

        float contentWidth;
        string? widthRaw = box.WidthRaw?.Trim();
        if (BoxTreeBuilder.IsSymbolicLength(widthRaw))
        {
            contentWidth = BoxTreeBuilder.ResolveSymbolic(widthRaw, box, lineWidth, available);
        }
        else if (box.Width > 0f)
        {
            contentWidth = box.Width;
        }
        else
        {
            var (min, pref) = TableLayoutEngine.IntrinsicWidths(box, context.TextMetrics);
            float outer = horizontal + box.MarginLeft + box.MarginRight;
            // A hair of slack so rounding in the summed max-content width cannot wrap the
            // last word of a line that was measured to fit.
            contentWidth = MathF.Min(MathF.Max(min - outer, available), pref - outer + 0.01f);
        }
        float maxWidth = box.MaxWidthRaw is not null
            ? BoxTreeBuilder.ResolveSymbolic(box.MaxWidthRaw, box, lineWidth, -1f) : box.MaxWidth;
        float minWidth = box.MinWidthRaw is not null
            ? BoxTreeBuilder.ResolveSymbolic(box.MinWidthRaw, box, lineWidth, -1f) : box.MinWidth;
        if (maxWidth >= 0f && contentWidth > maxWidth) contentWidth = maxWidth;
        if (minWidth >= 0f && contentWidth < minWidth) contentWidth = minWidth;
        contentWidth = MathF.Max(0f, contentWidth);

        var elements = new List<PositionedElement>();
        var atomicContext = new LayoutContext
        {
            PageWidth = context.PageWidth,
            PageHeight = context.PageHeight,
            AvailableWidth = contentWidth,
            CurrentY = 0f,
            CurrentPageIndex = context.CurrentPageIndex,
            TotalPages = context.TotalPages,
            TextMetrics = context.TextMetrics,
            PageMargins = context.PageMargins,
            TextAlign = box.TextAlign ?? context.TextAlign,
            ContentOriginX = RefX + box.BorderLeft + box.PaddingLeft,
            TableHeaders = context.TableHeaders,
            RepeatRows = context.RepeatRows,
        };

        // Layout reads the used width from the box; restore the author values afterwards.
        float savedWidth = box.Width;
        string? savedWidthRaw = box.WidthRaw;
        float height;
        try
        {
            box.Width = contentWidth;
            box.WidthRaw = null;
            height = BlockEngine.Layout(box, atomicContext, elements, pageIndex);
        }
        finally
        {
            box.Width = savedWidth;
            box.WidthRaw = savedWidthRaw;
        }

        float borderBoxWidth = contentWidth + horizontal;
        elements.Add(new PositionedElement
        {
            Source = box,
            Position = new Rect(RefX, 0f, borderBoxWidth, height),
            PageIndex = pageIndex,
        });

        // Baseline: the last line box's baseline inside the box, else its bottom margin edge.
        float baseline = height;
        float lastBaseline = float.NegativeInfinity;
        foreach (PositionedElement el in elements)
        {
            if (el.Source is InlineBox run && el.RenderedText is { Length: > 0 })
            {
                float runBaseline = el.Position.Y + context.TextMetrics.GetAscender(run.FontFamily, run.FontSize);
                if (runBaseline > lastBaseline) lastBaseline = runBaseline;
            }
        }
        if (!float.IsNegativeInfinity(lastBaseline))
            baseline = lastBaseline;

        var atomic = new AtomicInline
        {
            Box = box,
            Elements = elements,
            RefX = RefX,
            Baseline = box.MarginTop + baseline,
        };
        return (atomic, box.MarginLeft + borderBoxWidth + box.MarginRight,
            box.MarginTop + height + box.MarginBottom);
    }

    private static void PlaceAtomic(AtomicInline atomic, float marginLeftX, float marginTopY, int pageIndex,
        List<PositionedElement> output)
    {
        float dx = marginLeftX + atomic.Box.MarginLeft - atomic.RefX;
        float dy = marginTopY + atomic.Box.MarginTop;
        foreach (PositionedElement el in atomic.Elements)
        {
            el.Position = new Rect(el.Position.X + dx, el.Position.Y + dy, el.Position.Width, el.Position.Height);
            el.PageIndex = pageIndex;
            output.Add(el);
        }
    }
}
