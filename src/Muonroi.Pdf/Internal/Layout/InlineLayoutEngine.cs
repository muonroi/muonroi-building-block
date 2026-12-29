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

    // Intrinsic size of a leaf InlineBox (flex/grid item whose text lives in
    // Text, not Children): BlockLayout.Layout sees an empty block and emits
    // nothing, so measure passes must size the text directly. Width is the
    // max-content single-line advance with per-codepoint fallback families.
    internal static (float Width, float Height) MeasureInlineText(InlineBox box, ITextMetrics metrics)
    {
        float width = 0f;
        if (!string.IsNullOrEmpty(box.Text))
        {
            // Itemized runs: fallback families and shaped advances (emoji ZWJ
            // sequences, Indic conjuncts) measure as they render.
            foreach (FontRun run in Itemize(box, metrics, box.Text, static s => s))
                width += run.Width;
        }
        float height = metrics.GetLineHeight(box.FontFamily, box.FontSize) * box.LineHeightFactor;
        return (width + box.PaddingLeft + box.PaddingRight + box.BorderLeft + box.BorderRight,
                height + box.PaddingTop + box.PaddingBottom + box.BorderTop + box.BorderBottom);
    }

    private static float MeasureCharacters(InlineBox box, ITextMetrics metrics, ReadOnlySpan<char> text) =>
        MeasureCharacters(box, metrics, text, box.FontFamily);

    private static float MeasureCharacters(InlineBox box, ITextMetrics metrics, ReadOnlySpan<char> text, string family)
    {
        if (ComplexTextShaper.NeedsShaping(text))
            return metrics.MeasureTextWidth(text.ToString(), family, box.FontSize,
                box.Bold, box.Italic);
        float width = 0f;
        // Scalar values, not UTF-16 code units: an astral character is one glyph.
        foreach (Rune rune in text.EnumerateRunes())
            width += metrics.GetCodepointWidth(rune.Value, family, box.FontSize, box.Bold, box.Italic);
        return width;
    }

    // One font run inside a word: text that resolved to a single family, measured with that
    // family's face. Family is null when the metrics have no coverage information (estimated
    // metrics) and the run renders in the box's first stack family.
    private readonly record struct FontRun(string Text, string? Family, float Width);

    // Codepoints that never start a new run: whitespace/format characters and combining marks
    // stay with the preceding base character's family (splitting a mark from its base would
    // break shaping, and a space has no visible glyph to fall back for).
    private static bool AttachesToPreviousRun(int codepoint) =>
        FontTextShaping.IsIgnorableForMissingGlyph(codepoint)
        || codepoint is >= 0xFE00 and <= 0xFE0F or >= 0xE0100 and <= 0xE01EF // variation selectors
        || codepoint is >= 0x1F3FB and <= 0x1F3FF // emoji skin-tone modifiers
        || codepoint is >= 0xE0020 and <= 0xE007F // tag characters (subdivision flags)
        || codepoint is >= 0x1160 and <= 0x11FF   // Hangul jungseong/jongseong jamo
        || codepoint is >= 0xD7B0 and <= 0xD7FF   // Hangul jamo Extended-B vowels/trailing
        || CharUnicodeInfo.GetUnicodeCategory(codepoint) is
            UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.EnclosingMark;

    // Detects an emoji sequence at text[index]: regional-indicator flag pair,
    // keycap, VS16 presentation, skin-tone, tag flag, or ZWJ chain. Such sequences
    // must itemize to one family as a whole (the digit of a keycap or the heart of
    // a VS16 sequence otherwise stays in the document font and never ligates).
    private static bool TryEmojiSequence(string text, int index,
        out int endIndex, out List<int> codepoints)
    {
        endIndex = index;
        codepoints = [];
        var runes = new List<(int Cp, int End)>();
        int i = index;
        while (i < text.Length && runes.Count < 16)
        {
            Rune.DecodeFromUtf16(text.AsSpan(i), out Rune rune, out int consumed);
            runes.Add((rune.Value, i + consumed));
            i += consumed;
        }
        if (runes.Count == 0)
            return false;
        int first = runes[0].Cp;
        bool firstIsEmojiBase = first >= 0x1F000 ||
            first is >= 0x203C and <= 0x3299 or 0x00A9 or 0x00AE;
        int take = 0;
        if (first is >= 0x1F1E6 and <= 0x1F1FF && runes.Count > 1 &&
            runes[1].Cp is >= 0x1F1E6 and <= 0x1F1FF)
        {
            take = 2; // flag
        }
        else if (first is '#' or '*' or >= '0' and <= '9')
        {
            int k = 1;
            if (k < runes.Count && runes[k].Cp == 0xFE0F) k++;
            if (k < runes.Count && runes[k].Cp == 0x20E3)
                take = k + 1; // keycap
        }
        else if (firstIsEmojiBase)
        {
            int k = 1;
            while (k < runes.Count && runes[k].Cp is 0xFE0F or >= 0x1F3FB and <= 0x1F3FF
                   or >= 0xE0020 and <= 0xE007F)
                k++;
            bool hasModifier = k > 1;
            while (k + 1 < runes.Count && runes[k].Cp == 0x200D)
            {
                k += 2; // ZWJ + next base
                hasModifier = true;
                while (k < runes.Count && runes[k].Cp is 0xFE0F
                       or >= 0x1F3FB and <= 0x1F3FF or >= 0xE0020 and <= 0xE007F)
                    k++;
            }
            if (hasModifier)
                take = k;
        }
        if (take < 2)
            return false;
        codepoints = runes.Take(take).Select(r => r.Cp).ToList();
        endIndex = runes[take - 1].End;
        return true;
    }

    // Split a word (or a whole nowrap segment) into font runs by glyph coverage: each
    // codepoint resolves to the first stack family covering it, then to registered fallback
    // faces. Runs of one word are glued (no inter-word space, no justify stretch, no line
    // break between them); widths are measured with the resolved family's face.
    // printedForWidth substitutes counter(page) tokens for measurement only.
    private static List<FontRun> Itemize(InlineBox box, ITextMetrics metrics, string text,
        Func<string, string> printedForWidth)
    {
        // Counter tokens are substituted after layout; splitting inside one would lose the
        // token, so keep such words in the first family (digits are covered there in practice).
        if (text.Contains("counter(", StringComparison.Ordinal))
        {
            return [new FontRun(text, null,
                MeasureCharacters(box, metrics, printedForWidth(text)))];
        }

        var runs = new List<FontRun>(1);
        string? currentFamily = null;
        int runStart = 0;
        int i = 0;
        while (i < text.Length)
        {
            // Emoji sequences resolve to one family as a whole.
            if (TryEmojiSequence(text, i, out int sequenceEnd, out List<int> sequenceCps) &&
                metrics.TryResolveSequenceFamily(box.FontFamilies, box.FontStackKey,
                    sequenceCps, box.Bold, box.Italic, out string sequenceFamily))
            {
                if (currentFamily is null)
                {
                    currentFamily = sequenceFamily;
                }
                else if (sequenceFamily != currentFamily)
                {
                    string runText = text[runStart..i];
                    runs.Add(new FontRun(runText, currentFamily,
                        MeasureCharacters(box, metrics, printedForWidth(runText),
                            currentFamily ?? box.FontFamily)));
                    runStart = i;
                    currentFamily = sequenceFamily;
                }
                i = sequenceEnd;
                continue;
            }
            Rune.DecodeFromUtf16(text.AsSpan(i), out Rune rune, out int consumed);
            int cp = rune.Value;
            string? family;
            if (AttachesToPreviousRun(cp))
            {
                family = currentFamily;
            }
            else if (metrics.TryResolveFontFamily(box.FontFamilies, box.FontStackKey, cp,
                         box.Bold, box.Italic, out string resolved))
            {
                family = resolved;
            }
            else
            {
                // No coverage information: the whole segment stays in the first family.
                return [new FontRun(text, null,
                    MeasureCharacters(box, metrics, printedForWidth(text)))];
            }

            if (family is not null && currentFamily is null)
            {
                currentFamily = family;
            }
            else if (family is not null && family != currentFamily)
            {
                string runText = text[runStart..i];
                runs.Add(new FontRun(runText, currentFamily,
                    MeasureCharacters(box, metrics, printedForWidth(runText),
                        currentFamily ?? box.FontFamily)));
                runStart = i;
                currentFamily = family;
            }
            i += consumed;
        }

        string tail = text[runStart..];
        runs.Add(new FontRun(tail, currentFamily,
            MeasureCharacters(box, metrics, printedForWidth(tail),
                currentFamily ?? box.FontFamily)));
        return runs;
    }

    // True when every codepoint resolves to the box's first family (or coverage is unknown),
    // so the plain-line fast path can emit whole words without itemization.
    private static bool IsSingleFamilyText(InlineBox box, ITextMetrics metrics, ReadOnlySpan<char> text)
    {
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (AttachesToPreviousRun(rune.Value))
                continue;
            if (!metrics.TryResolveFontFamily(box.FontFamilies, box.FontStackKey, rune.Value,
                    box.Bold, box.Italic, out string resolved))
                return true; // estimated metrics: no itemization anywhere
            if (resolved != box.FontFamily)
                return false;
        }
        return true;
    }

    // Measure and emit short, single-style lines using the same space and width
    // arithmetic as Fit and CommitLine. Never emit a partial line on fallback.
    internal static bool TryPlainLine(InlineBox run, LayoutContext context, float available,
        string? align, float x, float y, List<PositionedElement>? output, int pageIndex, out float height)
    {
        height = 0f;
        if (run.Text is not { } raw || run.VerticalAlign != "baseline" || run.LinkHref != null || !IsPlainText(run))
            return false;

        string text = FontTextShaping.ApplyTextTransform(raw, run.TextTransform);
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
        // Mixed-coverage text needs the general path, which splits words into font runs.
        if (!IsSingleFamilyText(run, metrics, text))
            return false;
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


    // Multi-line plain-text fast path for a lone single-style run (the common table-cell /
    // paragraph shape): greedy word wrap with the same space/width arithmetic, alignment
    // and line height as the general pendingWords path, but without per-word itemization
    // lists, tuple tokens or substring splits. Falls back (false, nothing emitted) for
    // mixed font coverage, counters, links and non-baseline runs.
    internal static bool TryPlainText(InlineBox run, LayoutContext context, float available,
        string? align, float x, float y, List<PositionedElement>? output, int pageIndex, out float height)
    {
        height = 0f;
        if (run.Text is not { } raw || run.VerticalAlign != "baseline" || run.LinkHref != null || !IsPlainText(run))
            return false;
        string text = FontTextShaping.ApplyTextTransform(raw, run.TextTransform);
        if (text.Contains("counter(", StringComparison.Ordinal)) return false;
        var metrics = context.TextMetrics;

        float space = metrics.GetCharWidth((char)32, run.FontFamily, run.FontSize, run.Bold, run.Italic);
        float glyphHeight = metrics.GetLineHeight(run.FontFamily, run.FontSize);
        float lineHeight = MathF.Max(0f, glyphHeight) * run.LineHeightFactor;

        // First pass: word ranges + widths + line breaks (greedy, mirroring Fit/CommitLine).
        var words = new List<(Range Range, float Width)>();
        int i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && Array.IndexOf(WordSeparators, text[i]) >= 0) i++;
            if (i >= text.Length) break;
            int start = i;
            while (i < text.Length && Array.IndexOf(WordSeparators, text[i]) < 0) i++;
            var range = new Range(start, i);
            float wordWidth = 0f;
            foreach (Rune rune in text.AsSpan(range).EnumerateRunes())
            {
                if (!AttachesToPreviousRun(rune.Value)
                    && metrics.TryResolveFontFamily(run.FontFamilies, run.FontStackKey, rune.Value,
                        run.Bold, run.Italic, out string resolved)
                    && resolved != run.FontFamily)
                    return false;
                wordWidth += metrics.GetCodepointWidth(rune.Value, run.FontFamily,
                    run.FontSize, run.Bold, run.Italic);
            }
            if (ComplexTextShaper.NeedsShaping(text.AsSpan(range)))
                wordWidth = metrics.MeasureTextWidth(text[range], run.FontFamily,
                    run.FontSize, run.Bold, run.Italic);
            words.Add((range, wordWidth));
        }
        if (words.Count == 0) return true;

        int lines = 1;
        float lineX = words[0].Width;
        for (int w = 1; w < words.Count; w++)
        {
            float needed = lineX + space + words[w].Width;
            if (needed <= available) lineX = needed;
            else { lines++; lineX = words[w].Width; }
        }
        height = lines * lineHeight;
        if (output == null) return true;

        int idx = 0;
        for (int line = 0; line < lines; line++)
        {
            int lineStart = idx;
            // Mirror CommitLine total arithmetic exactly (float association matters
            // for bit-identical positions vs the general path).
            float lineXCheck = words[idx].Width;
            idx++;
            while (idx < words.Count && lineXCheck + space + words[idx].Width <= available)
            {
                lineXCheck = lineXCheck + space + words[idx].Width;
                idx++;
            }
            float total = 0f;
            for (int w = lineStart; w < idx; w++)
            {
                total += words[w].Width;
                if (w < idx - 1) total += space;
            }
            bool isLast = line == lines - 1;
            int count = idx - lineStart;
            float offset = align switch
            {
                "right" => available - total,
                "center" => (available - total) / 2f,
                _ => 0f
            };
            float gapBonus = align == "justify" && !isLast && count > 1
                ? (available - total) / (count - 1)
                : 0f;
            float wordY = lineHeight == 0f ? y - glyphHeight / 2f : y;
            for (int w = lineStart; w < idx; w++)
            {
                output.Add(new PositionedElement
                {
                    Source = run, RenderedText = text[words[w].Range], PageIndex = pageIndex,
                    Position = new Rect(x + offset, wordY, words[w].Width, glyphHeight)
                });
                offset += w < idx - 1 ? words[w].Width + space + gapBonus : words[w].Width;
            }
            y += lineHeight;
        }
        return true;
    }


    // text-overflow:ellipsis with white-space:nowrap + overflow:hidden on a lone run:
    // collapse whitespace, then truncate at a scalar boundary so text + U+2026 fits.
    // Single-family only; mixed coverage falls back to the general nowrap path.
    internal static bool TryEllipsis(InlineBox run, LayoutContext context, float available,
        string? align, float x, float y, List<PositionedElement>? output, int pageIndex, out float height)
    {
        height = 0f;
        if (run.Text is not { } raw || run.WhiteSpace != "nowrap" || run.TextOverflow != "ellipsis"
            || run.Overflow is not ("hidden" or "scroll" or "auto")
            || run.VerticalAlign != "baseline" || run.LinkHref != null
            || run.WordBreak != null || run.Position != null
            || !string.IsNullOrEmpty(run.Source?.GetAttribute("data-mr-field")))
            return false;
        string text = FontTextShaping.ApplyTextTransform(raw, run.TextTransform);
        if (text.Contains("counter(", StringComparison.Ordinal)) return false;
        text = string.Join((char)32, text.Split(CssWhitespace, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0) return true;
        var metrics = context.TextMetrics;
        if (!IsSingleFamilyText(run, metrics, text)) return false;

        float glyphHeight = metrics.GetLineHeight(run.FontFamily, run.FontSize);
        height = MathF.Max(0f, glyphHeight) * run.LineHeightFactor;
        float fullWidth = MeasureCharacters(run, metrics, text);
        string shown = text;
        float shownWidth = fullWidth;
        if (fullWidth > available)
        {
            float ellipsisWidth = metrics.GetCodepointWidth(0x2026, run.FontFamily,
                run.FontSize, run.Bold, run.Italic);
            if (ellipsisWidth > available) return false;
            float budget = available - ellipsisWidth;
            float used = 0f;
            int cut = 0;
            foreach (Rune rune in text.EnumerateRunes())
            {
                float w = metrics.GetCodepointWidth(rune.Value, run.FontFamily,
                    run.FontSize, run.Bold, run.Italic);
                if (used + w > budget) break;
                used += w;
                cut += rune.Utf16SequenceLength;
            }
            shown = text[..cut].TrimEnd() + "\u2026";
            shownWidth = MeasureCharacters(run, metrics, shown);
        }
        if (output == null) return true;
        float offset = align switch
        {
            "right" => available - shownWidth,
            "center" => (available - shownWidth) / 2f,
            _ => 0f
        };
        float wordY = height == 0f ? y - glyphHeight / 2f : y;
        output.Add(new PositionedElement
        {
            Source = run, RenderedText = shown, PageIndex = pageIndex,
            Position = new Rect(x + offset, wordY, shownWidth, glyphHeight)
        });
        return true;
    }

    public float Layout(IEnumerable<BoxNode> inlineChildren, LayoutContext context, List<PositionedElement> output, int pageIndex, PositionedPage? page = null)
    {
        var metrics = context.TextMetrics;
        // Pagination replaces the tokens only after line layout. Reserve the
        // printed digit width for alignment, keeping the tokens for stamping.
        // Itemization splits the word into font runs by glyph coverage, each measured
        // with its resolved family's face.
        List<FontRun> ItemizeWord(InlineBox box, string word)
        {
            int pages = Math.Max(1, context.TotalPages);
            return Itemize(box, metrics, word,
                segment => PaginationEngine.SubstituteCounters(segment, pages, pages) ?? segment);
        }

        static float RunsWidth(List<FontRun> runs)
        {
            float width = 0f;
            foreach (FontRun run in runs) width += run.Width;
            return width;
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
            && (TryEllipsis(single, context, availWidth, context.TextAlign, startX, lineY, output, pageIndex, out float height)
                || TryPlainText(single, context, availWidth, context.TextAlign, startX, lineY, output, pageIndex, out height)))
            return totalHeight + height;

        // A word token: the text to render, its measured width, and the box it belongs to.
        // Height > 0 marks a sized token (data-mr-field placeholder): it takes
        // part in line layout like a replaced element instead of a text word.
        // Atomic != null marks an inline-block; Box is then its strut (font for spaces).
        // Space is false when the token is glued to the previous one (no source whitespace) —
        // in particular between font runs of one word, so CommitLine inserts no space and
        // justify does not stretch inside a word. Family is the run's resolved font family.
        var pendingWords = new List<(InlineBox Box, string Word, float Width, float Height, AtomicInline? Atomic, bool Space, string? Family)>();

        // Queue one word's font runs as glued tokens; only the first carries the word's
        // leading-space flag.
        void AddRuns(InlineBox box, List<FontRun> runs, bool firstSpace)
        {
            bool space = firstSpace;
            foreach (FontRun run in runs)
            {
                pendingWords.Add((box, run.Text, run.Width, 0f, null, space, run.Family));
                space = false;
            }
        }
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
            foreach (var (box, _, _, tokenHeight, atomic, _, family) in pendingWords)
            {
                // A fallback run's own face drives its ascender/line height (Arabic and CJK
                // faces are typically taller than the Latin stack head).
                string runFamily = family ?? box.FontFamily;
                float asc = metrics.GetAscender(runFamily, box.FontSize);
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
                float lh = MathF.Max(metrics.GetLineHeight(runFamily, box.FontSize), tokenHeight);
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
                foreach (var (box, _, _, tokenHeight, atomic, _, family) in pendingWords)
                {
                    string runFamily = family ?? box.FontFamily;
                    float bottom = atomic != null
                        ? AtomicTop(atomic, box, tokenHeight, lineAscender, lineHeight) + tokenHeight
                        : lineAscender - metrics.GetAscender(runFamily, box.FontSize)
                          + metrics.GetLineHeight(runFamily, box.FontSize);
                    if (bottom > requiredHeight) requiredHeight = bottom;
                }
                lineHeight = requiredHeight;
            }

            // Compute total line width for alignment
            float totalLineWidth = 0f;
            int wordCount = pendingWords.Count;
            for (int wi = 0; wi < wordCount; wi++)
            {
                var (box, _, wordWidth, _, _, _, _) = pendingWords[wi];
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
                var (box, word, wordWidth, tokenHeight, atomic, _, family) = pendingWords[wi];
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
                string runFamily = family ?? box.FontFamily;
                float boxHeight = tokenHeight > 0f
                    ? tokenHeight
                    : metrics.GetLineHeight(runFamily, box.FontSize);
                float boxAscender = metrics.GetAscender(runFamily, box.FontSize);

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
                    FontFamily = family,
                    Position = new Rect(wordX, wordY, wordWidth, boxHeight),
                    BaselineY = lineY + lineAscender,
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
                    pendingWords.Add((strut, string.Empty, atomicWidth, atomicHeight, atomic, atomicSpace, null));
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
                    pendingWords.Add((box, string.Empty, tokenWidth, tokenHeight, null, !box.GlueBefore, null));
                    lineX = needed;
                    continue;
                }

                string rawText = box.Text ?? string.Empty;

                // text-transform: uppercase applied at measurement time (Pitfall 5 — width must match render)
                string text = FontTextShaping.ApplyTextTransform(rawText, box.TextTransform);

                // white-space:nowrap — treat entire text as one unbreakable token. nowrap collapses
                // whitespace exactly like 'normal' (CSS 2.1 §16.6.1): source newlines/indentation
                // become single spaces and leading/trailing runs are dropped.
                if (box.WhiteSpace == "nowrap")
                {
                    text = string.Join(' ', text.Split(CssWhitespace, StringSplitOptions.RemoveEmptyEntries));
                    if (text.Length == 0) continue;
                    // One unbreakable unit, itemized into glued font runs (spaces inside stay
                    // in the preceding run, so run widths already include them).
                    List<FontRun> nobrRuns = ItemizeWord(box, text);
                    float nobrWidth = RunsWidth(nobrRuns);
                    // Place as a single token; if it overflows, it overflows (corpus use-case)
                    float nobrNeeded = Fit(nobrWidth,
                        metrics.GetCharWidth(' ', box.FontFamily, box.FontSize, box.Bold, box.Italic),
                        !box.GlueBefore, !NoWrapJoin(box));
                    AddRuns(box, nobrRuns, !box.GlueBefore);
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
                            List<FontRun> lwRuns = ItemizeWord(box, lw);
                            float lwNeeded = Fit(RunsWidth(lwRuns), swPre, firstSpace, canBreak: true);
                            AddRuns(box, lwRuns, firstSpace);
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
                    List<FontRun> wordRuns = ItemizeWord(box, word);
                    float wordWidth = RunsWidth(wordRuns);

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
                        // Chunks also split at font-family boundaries so each chunk renders in
                        // its resolved family, measured with that family's face.
                        float chunkWidth = 0f;
                        var chunkChars = new System.Text.StringBuilder(word.Length);
                        string? chunkFamily = null;
                        bool chunkSpace = space;
                        bool firstChunk = true;

                        void FlushChunk()
                        {
                            pendingWords.Add((box, chunkChars.ToString(), chunkWidth, 0f, null,
                                chunkSpace, chunkFamily));
                            lineX = lineX == 0f
                                ? chunkWidth
                                : lineX + (firstChunk ? gap : 0f) + chunkWidth;
                            chunkChars.Clear();
                            chunkWidth = 0f;
                            chunkSpace = false;
                            firstChunk = false;
                        }

                        // Break between scalar values so a surrogate pair is never split
                        // across lines (each half alone would collect/render as U+FFFD).
                        foreach (Rune rune in word.EnumerateRunes())
                        {
                            string? family = AttachesToPreviousRun(rune.Value)
                                ? chunkFamily
                                : metrics.TryResolveFontFamily(box.FontFamilies, box.FontStackKey,
                                      rune.Value, box.Bold, box.Italic, out string resolved)
                                    ? resolved
                                    : null;
                            float chW = metrics.GetCodepointWidth(rune.Value,
                                family ?? box.FontFamily, box.FontSize, box.Bold, box.Italic);
                            float trial = (lineX == 0f ? 0f : lineX + (firstChunk ? gap : 0f))
                                + chunkWidth + chW;
                            if (chunkChars.Length > 0 && family != chunkFamily)
                                FlushChunk();
                            if (trial > availWidth && (chunkChars.Length > 0 || lineX > 0f))
                            {
                                if (chunkChars.Length > 0)
                                    FlushChunk();
                                CommitLine(isLastLine: false);
                                firstChunk = true;
                                chunkSpace = false;
                            }
                            if (chunkChars.Length == 0)
                                chunkFamily = family;
                            chunkChars.Append(rune.ToString());
                            chunkWidth += chW;
                        }
                        if (chunkChars.Length > 0)
                            FlushChunk();
                        continue;
                    }

                    // Force-break after a word that is wider than the full line (prevents infinite loop)
                    AddRuns(box, wordRuns, space);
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
            contentWidth = box.SpecifiedWidthToContent(
                BoxTreeBuilder.ResolveSymbolic(widthRaw, box, lineWidth, available));
        }
        else if (box.Width > 0f)
        {
            contentWidth = box.SpecifiedWidthToContent(box.Width);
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
        if (maxWidth >= 0f) contentWidth = MathF.Min(contentWidth, box.SpecifiedWidthToContent(maxWidth));
        if (minWidth >= 0f) contentWidth = MathF.Max(contentWidth, box.SpecifiedWidthToContent(minWidth));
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
                float runBaseline = el.Position.Y + context.TextMetrics.GetAscender(
                    el.ResolvedFontFamily(run), run.FontSize);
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
