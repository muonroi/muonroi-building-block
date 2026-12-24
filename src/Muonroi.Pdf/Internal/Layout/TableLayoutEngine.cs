namespace Muonroi.Pdf.Internal.Layout;

// CSS 2.1 §17.5.2: column sizing + colspan/rowspan.
// PITFALL 3 (RESEARCH.md): non-spanning cells sized first, then spanning cells in ascending colspan order.
internal sealed class TableLayoutEngine
{
    private readonly BlockLayoutEngine _blockEngine;
    private readonly InlineLayoutEngine _inlineEngine;

    internal TableLayoutEngine(BlockLayoutEngine blockEngine, InlineLayoutEngine inlineEngine)
    {
        _blockEngine = blockEngine;
        _inlineEngine = inlineEngine;
    }

    public float Layout(TableBox table, LayoutContext context, List<PositionedElement> output, int pageIndex)
    {
        // CSS 2.1 §10.2: a percentage width resolves against the containing block.
        float tableWidth = TryParsePercent(table.WidthRaw, out float tablePct)
            ? context.AvailableWidth * tablePct / 100f
            : table.Width > 0f ? table.Width : context.AvailableWidth;
        float borderSpacing = table.BorderSpacing;
        if (string.Equals(table.BorderCollapse, "collapse", StringComparison.OrdinalIgnoreCase))
            borderSpacing = 0f;
        float startY = context.CurrentY;
        // A table nested in a cell (or any positioned block) starts at that container's content
        // edge, the same origin BlockLayoutEngine uses for the TableBox element itself.
        float tableX = (context.ContentOriginX > 0f ? context.ContentOriginX : context.PageMarginLeftPt)
            + table.MarginLeft;

        var rows = CollectRows(table, out int headerRowCount, out var rowBoxes);
        if (rows.Count == 0) return 0f;

        int columnCount = ComputeColumnCount(rows);
        if (columnCount == 0) return 0f;

        // Assign column indices before computing widths (width calc needs ColumnIndex for spanning).
        AssignColumnIndices(rows, columnCount);

        float[] colWidths = string.Equals(table.TableLayout, "fixed", StringComparison.OrdinalIgnoreCase)
            ? ComputeFixedColumnWidths(rows, columnCount, tableWidth, borderSpacing)
            : ComputeAutoColumnWidths(rows, columnCount, tableWidth, borderSpacing, context.TextMetrics);

        // Absolute X start of each column.
        float[] colX = new float[columnCount];
        colX[0] = tableX + borderSpacing;
        for (int c = 1; c < columnCount; c++)
            colX[c] = colX[c - 1] + colWidths[c - 1] + borderSpacing;

        // Pass 1: measure row heights from non-spanning cells.
        float[] rowHeights = new float[rows.Count];
        for (int r = 0; r < rows.Count; r++)
        {
            foreach (var cell in rows[r])
            {
                if (cell.Rowspan != 1) continue;
                float cellWidth = CellWidth(cell.ColumnIndex, cell.Colspan, colWidths, borderSpacing);
                rowHeights[r] = MathF.Max(rowHeights[r], MeasureCell(cell, cellWidth, context));
            }
        }

        // Pass 2: distribute excess height from spanning cells across their rows.
        for (int r = 0; r < rows.Count; r++)
        {
            foreach (var cell in rows[r])
            {
                if (cell.Rowspan <= 1) continue;
                float cellWidth = CellWidth(cell.ColumnIndex, cell.Colspan, colWidths, borderSpacing);
                float needed = MeasureCell(cell, cellWidth, context);

                int lastRow = Math.Min(r + cell.Rowspan - 1, rows.Count - 1);
                float spanned = SpannedHeight(rowHeights, r, lastRow, borderSpacing);

                if (needed > spanned)
                {
                    float excess = needed - spanned;
                    int span = lastRow - r + 1;
                    for (int sr = r; sr <= lastRow; sr++)
                        rowHeights[sr] += excess / span;
                }
            }
        }

        // Row Y positions in continuous layout space.
        float[] rowY = new float[rows.Count];
        rowY[0] = startY + borderSpacing;
        for (int r = 1; r < rows.Count; r++)
            rowY[r] = rowY[r - 1] + rowHeights[r - 1] + borderSpacing;

        // Final pass: lay out each cell for real and emit PositionedElements.
        List<PositionedElement>? headerElements = headerRowCount > 0 ? new List<PositionedElement>() : null;
        // Per-row elements for repeatable group-header rows (data-mr-repeat-group).
        var repeatRowElements = new Dictionary<int, List<PositionedElement>>();
        for (int r = 0; r < rows.Count; r++)
        {
            foreach (var cell in rows[r])
            {
                // Defense-in-depth: skip any cell whose ColumnIndex is out of the grid.
                if (cell.ColumnIndex < 0 || cell.ColumnIndex >= colX.Length) continue;

                int lastRow = Math.Min(r + cell.Rowspan - 1, rows.Count - 1);
                float cellHeight = SpannedHeight(rowHeights, r, lastRow, borderSpacing);
                float cellX = colX[cell.ColumnIndex];
                float cellWidth = CellWidth(cell.ColumnIndex, cell.Colspan, colWidths, borderSpacing);
                float cellY = rowY[r];

                float contentHeight = MeasureCell(cell, cellWidth, context);
                float vAlignOffset = cell.VerticalAlign switch
                {
                    "middle" => MathF.Max(0f, (cellHeight - contentHeight) / 2f),
                    "bottom" => MathF.Max(0f, cellHeight - contentHeight - cell.PaddingBottom),
                    _ => 0f  // "top" is default
                };
                float cellContentOriginX = cellX + cell.PaddingLeft + cell.BorderLeft;
                var cellCtx = CellContext(context, cellWidth, cellY + cell.PaddingTop + vAlignOffset,
                    cell: cell, cellOriginX: cellContentOriginX, cellHeight: cellHeight,
                    shareRepeatLists: true);
                var cellOut = new List<PositionedElement>();
                var savedWidthRaw = cell.WidthRaw;
                float savedWidth = cell.Width;
                cell.Width = cellWidth;
                cell.WidthRaw = null;
                _blockEngine.Layout(cell, cellCtx, cellOut, pageIndex);
                // Restore the author width: a nested table is laid out again on every measuring
                // pass of its ancestors and must size its columns from CSS, not the last pass.
                cell.WidthRaw = savedWidthRaw;
                cell.Width = savedWidth;

                var cellElement = new PositionedElement
                {
                    Position = new Rect(cellX, cellY, cellWidth, cellHeight),
                    Source = cell,
                    PageIndex = pageIndex
                };
                output.Add(cellElement);
                output.AddRange(cellOut);

                if (headerElements is not null && r < headerRowCount)
                {
                    headerElements.Add(cellElement);
                    headerElements.AddRange(cellOut);
                }

                if (RowAttr(rowBoxes[r], "data-mr-repeat-group") is not null)
                {
                    if (!repeatRowElements.TryGetValue(r, out List<PositionedElement>? rowEls))
                        repeatRowElements[r] = rowEls = new List<PositionedElement>();
                    rowEls.Add(cellElement);
                    rowEls.AddRange(cellOut);
                }
            }
        }

        float tableHeight = borderSpacing;
        foreach (float h in rowHeights)
            tableHeight += h + borderSpacing;

        if (headerElements is { Count: > 0 } && headerRowCount < rows.Count)
        {
            float headerStartY = rowY[0];
            float headerEndY = rowY[headerRowCount];
            float headerHeight = headerEndY - headerStartY;
            if (headerHeight > 0f)
            {
                context.TableHeaders.Add(new TableHeaderRepeatGroup
                {
                    TableStartY = startY,
                    TableEndY = startY + tableHeight,
                    HeaderStartY = headerStartY,
                    HeaderHeight = headerHeight,
                    HeaderElements = headerElements
                });
            }
        }

        RecordRepeatRowBands(context, rowBoxes, rowY, rowHeights,
            repeatRowElements, tableEndY: startY + tableHeight);

        context.CurrentY = startY + tableHeight;
        return tableHeight;
    }

    private static string? RowAttr(TableRowBox row, string name) =>
        row.Source?.GetAttribute(name);

    private static int RowLevel(TableRowBox row) =>
        int.TryParse(RowAttr(row, "data-mr-level"),
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out int level)
            ? level
            : 0;

    // Build the active-span of every repeatable group-header row. A band opens
    // at its header row and closes at the subtotal row of the same level
    // (inclusive: a page starting on the subtotal still shows its group), or —
    // when subtotals are hidden — at the next header of the same/shallower
    // level, the grand-total row, or the table end (all exclusive).
    private static void RecordRepeatRowBands(
        LayoutContext context,
        List<TableRowBox> rowBoxes,
        float[] rowY,
        float[] rowHeights,
        Dictionary<int, List<PositionedElement>> repeatRowElements,
        float tableEndY)
    {
        if (repeatRowElements.Count == 0) return;

        var open = new List<RepeatRowBand>();
        void Close(int minLevel, float untilY, bool inclusive)
        {
            for (int i = open.Count - 1; i >= 0; i--)
            {
                if (open[i].Level < minLevel) continue;
                open[i].ActiveUntilY = untilY;
                open[i].ActiveUntilInclusive = inclusive;
                open.RemoveAt(i);
            }
        }

        for (int r = 0; r < rowBoxes.Count; r++)
        {
            string? kind = RowAttr(rowBoxes[r], "data-mr-row");
            switch (kind)
            {
                case "group" when repeatRowElements.TryGetValue(r, out List<PositionedElement>? els):
                {
                    int level = RowLevel(rowBoxes[r]);
                    Close(level, rowY[r], inclusive: false);
                    var band = new RepeatRowBand
                    {
                        Level = level,
                        StartY = rowY[r],
                        Height = rowHeights[r],
                        ActiveUntilY = tableEndY,
                        Elements = els,
                    };
                    open.Add(band);
                    context.RepeatRows.Add(band);
                    break;
                }
                case "subtotal":
                    Close(RowLevel(rowBoxes[r]), rowY[r], inclusive: true);
                    break;
                case "grand":
                    Close(0, rowY[r], inclusive: false);
                    break;
            }
        }
        Close(0, tableEndY, inclusive: false);
    }

    // Measure cell content height without emitting output.
    // cellOriginX is 0 for measurement passes (X doesn't affect height calculation).
    private float MeasureCell(TableCellBox cell, float cellWidth, LayoutContext ctx)
    {
        var mc = CellContext(ctx, cellWidth, ctx.CurrentY, cell: cell, cellOriginX: 0f);
        // G23b: prevent double-application of WidthRaw % inside BlockLayoutEngine.
        // Column solver has already resolved cell.Width from WidthRaw; clear WidthRaw
        // so ResolveWidth inside Layout does not reapply the % against the column width.
        var savedWidthRaw = cell.WidthRaw;
        float savedWidth = cell.Width;
        cell.Width = cellWidth;
        cell.WidthRaw = null;
        float height = _blockEngine.Layout(cell, mc, new List<PositionedElement>(), 0);
        cell.WidthRaw = savedWidthRaw;  // restore defensively for any subsequent reads
        cell.Width = savedWidth;
        return height;
    }

    // Fix A2: cellOriginX is the absolute X of the cell's content-left edge (colX + borderLeft + paddingLeft).
    // Passing it as ContentOriginX into the child LayoutContext ensures inline and block content
    // inside the cell uses the cell's column X as the left baseline, not the page left margin.
    // Without this, all cell content renders at PageMarginLeftPt regardless of which column it is in.
    //
    // G9 (phase 8.11a): also set ContainingBlockRect to the cell's rect so that abs-pos
    // descendants inside the cell are anchored to the cell, not to the page. Per CSS 2.1 §10.1
    // table cells always establish a containing block for their abs-pos descendants.
    // G23h: cell parameter added so TextAlign from the cell box can be seeded into the child
    // LayoutContext. Without this the cell boundary silently drops text-align even when
    // BoxTreeBuilder correctly resolved it via class-rule or UA default.
    // shareRepeatLists: only the real (final) cell layout shares the parent's
    // thead/repeat-band lists; measurement passes get fresh lists so a nested
    // table measured at a provisional Y never records duplicate bands.
    private static LayoutContext CellContext(LayoutContext parent, float cellWidth, float startY,
        TableCellBox? cell = null, float cellOriginX = 0f, float cellHeight = 0f,
        bool shareRepeatLists = false) => new()
    {
        PageWidth = parent.PageWidth,
        PageHeight = parent.PageHeight,
        AvailableWidth = cellWidth,
        CurrentY = startY,
        CurrentPageIndex = parent.CurrentPageIndex,
        TotalPages = parent.TotalPages,
        TextMetrics = parent.TextMetrics,
        PageMargins = parent.PageMargins,
        ContentOriginX = cellOriginX,  // Fix A2: cell absolute column X
        // G9: cell establishes containing block for abs-pos children (CSS 2.1 §10.1).
        // Only set when we have real dimensions (non-measurement pass where cellOriginX > 0).
        ContainingBlockRect = cellOriginX > 0f && (cellWidth > 0f || cellHeight > 0f)
            ? new Rect(cellOriginX, startY, cellWidth, cellHeight)
            : null,
        // G23h: propagate cell's text-align into child context; fall back to parent's alignment.
        TextAlign = cell?.TextAlign ?? parent.TextAlign,
        TableHeaders = shareRepeatLists ? parent.TableHeaders : new List<TableHeaderRepeatGroup>(),
        RepeatRows = shareRepeatLists ? parent.RepeatRows : new List<RepeatRowBand>(),
    };

    private static float CellWidth(int colIndex, int colspan, float[] colWidths, float borderSpacing)
    {
        float w = 0f;
        int end = Math.Min(colIndex + colspan, colWidths.Length);
        for (int c = colIndex; c < end; c++)
        {
            w += colWidths[c];
            if (c < end - 1) w += borderSpacing;
        }
        return w;
    }

    private static float SpannedHeight(float[] rowHeights, int from, int to, float borderSpacing)
    {
        float h = 0f;
        for (int r = from; r <= to; r++)
        {
            h += rowHeights[r];
            if (r < to) h += borderSpacing;
        }
        return h;
    }

    // Collect all TableRowBox children from row groups (header → body → footer).
    private static List<List<TableCellBox>> CollectRows(
        TableBox table, out int headerRowCount, out List<TableRowBox> rowBoxes)
    {
        var headers = new List<TableRowGroupBox>();
        var bodies = new List<TableRowGroupBox>();
        var footers = new List<TableRowGroupBox>();

        foreach (var child in table.Children)
        {
            if (child is not TableRowGroupBox g) continue;
            switch (g.GroupType)
            {
                case TableRowGroupType.Header: headers.Add(g); break;
                case TableRowGroupType.Footer: footers.Add(g); break;
                default: bodies.Add(g); break;
            }
        }

        headerRowCount = 0;
        var result = new List<List<TableCellBox>>();
        rowBoxes = new List<TableRowBox>();
        foreach (var group in headers)
        {
            foreach (var child in group.Children)
            {
                if (child is not TableRowBox row) continue;
                var cells = row.Children.OfType<TableCellBox>().ToList();
                if (cells.Count > 0)
                {
                    result.Add(cells);
                    rowBoxes.Add(row);
                    headerRowCount++;
                }
            }
        }
        foreach (var group in bodies.Concat(footers))
        {
            foreach (var child in group.Children)
            {
                if (child is not TableRowBox row) continue;
                var cells = row.Children.OfType<TableCellBox>().ToList();
                if (cells.Count > 0)
                {
                    result.Add(cells);
                    rowBoxes.Add(row);
                }
            }
        }
        return result;
    }

    // Max cells per row accounting for colspan.
    private static int ComputeColumnCount(List<List<TableCellBox>> rows)
    {
        int max = 0;
        foreach (var row in rows)
        {
            int cols = row.Sum(c => c.Colspan);
            if (cols > max) max = cols;
        }
        return max;
    }

    // PITFALL 3: track occupied slots for rowspan cells to find next free column.
    private static void AssignColumnIndices(List<List<TableCellBox>> rows, int columnCount)
    {
        bool[,] occupied = new bool[rows.Count, columnCount];

        for (int r = 0; r < rows.Count; r++)
        {
            int col = 0;
            foreach (var cell in rows[r])
            {
                while (col < columnCount && occupied[r, col])
                    col++;

                // Gap 6: col can equal columnCount after skipping occupied slots or after
                // col += cell.Colspan advances past the grid boundary. Skip remaining cells.
                if (col >= columnCount) break;

                cell.ColumnIndex = col;

                for (int dc = 0; dc < cell.Colspan && col + dc < columnCount; dc++)
                for (int dr = 0; dr < cell.Rowspan && r + dr < rows.Count; dr++)
                    occupied[r + dr, col + dc] = true;

                col += cell.Colspan;
            }
        }
    }

    // Fixed: explicit widths from first row, equal distribution for auto columns.
    private static float[] ComputeFixedColumnWidths(List<List<TableCellBox>> rows, int columnCount,
        float tableWidth, float borderSpacing)
    {
        float[] widths = new float[columnCount];
        float spacingTotal = borderSpacing * (columnCount + 1);
        float available = MathF.Max(0f, tableWidth - spacingTotal);

        if (rows.Count > 0)
        {
            foreach (var cell in rows[0])
            {
                if (cell.ColumnIndex < columnCount && cell.Colspan == 1)
                {
                    if (cell.Width > 0f)
                    {
                        widths[cell.ColumnIndex] = cell.Width;
                    }
                    else if (TryParsePercent(cell.WidthRaw, out float pct))
                    {
                        // G20 fix (fixed-mode): resolve WidthRaw % against table width when
                        // Width=-1f (the % sentinel). CSS 2.1 §17.5.1: in fixed table layout
                        // percentage widths are resolved against the table's width.
                        widths[cell.ColumnIndex] = tableWidth * pct / 100f;
                    }
                }
            }
        }

        int autoCols = 0;
        float assigned = 0f;
        for (int c = 0; c < columnCount; c++)
        {
            if (widths[c] > 0f) assigned += widths[c];
            else autoCols++;
        }

        float autoWidth = autoCols > 0 ? MathF.Max(0f, (available - assigned) / autoCols) : 0f;
        for (int c = 0; c < columnCount; c++)
            if (widths[c] <= 0f) widths[c] = autoWidth;

        // G23e + Phase 12.3 (G27b/G30/G31/G32): CSS 2.1 §17.5.2.1 — when all columns have
        // declared widths and their sum differs from available, scale proportionally to fit.
        // Original G23e only handled scale-up (sum < available). Real templates (e.g. TCIS
        // HBCX_F with header widths summing to 108%) also need scale-DOWN to prevent the
        // rightmost columns overflowing the table container. Chrome's PDF render normalizes
        // both directions; we now mirror that.
        if (autoCols == 0 && assigned > 0f && MathF.Abs(assigned - available) > 0.5f)
        {
            float scale = available / assigned;
            for (int c = 0; c < columnCount; c++)
                if (widths[c] > 0f) widths[c] *= scale;
        }

        return widths;
    }

    // Auto: CSS 2.1 §17.5.2 — preferred/min content widths, distributed proportionally.
    // PITFALL 3: non-spanning first, then spanning in ascending colspan order.
    private static float[] ComputeAutoColumnWidths(List<List<TableCellBox>> rows, int columnCount,
        float tableWidth, float borderSpacing, ITextMetrics metrics)
    {
        float[] minW = new float[columnCount];
        float[] prefW = new float[columnCount];
        bool[] pctCol = new bool[columnCount];

        // Step A: non-spanning cells.
        foreach (var row in rows)
        foreach (var cell in row)
        {
            if (cell.Colspan != 1) continue;
            int c = cell.ColumnIndex;
            if (c >= columnCount) continue;
            (float mn, float pf) = ContentWidths(cell, metrics);
            // G20 fix (auto-mode): honor cell.WidthRaw % as a preferred-width hint.
            // CSS 2.1 §17.5.2: percentage widths on td/th are treated as percentages of
            // the table width. Use max(content-preferred, declared%) so min-content is
            // still the floor and declared% acts as a preferred-width minimum.
            if (TryParsePercent(cell.WidthRaw, out float pct))
            {
                float declared = tableWidth * pct / 100f;
                pf = MathF.Max(pf, declared);
                mn = MathF.Max(mn, declared);
                pctCol[c] = true;
            }
            if (mn > minW[c]) minW[c] = mn;
            if (pf > prefW[c]) prefW[c] = pf;
        }

        // Step B: spanning cells in ascending colspan order.
        var spanning = rows.SelectMany(r => r)
            .Where(c => c.Colspan > 1)
            .OrderBy(c => c.Colspan);

        foreach (var cell in spanning)
        {
            int s = cell.ColumnIndex;
            int e = Math.Min(s + cell.Colspan - 1, columnCount - 1);
            if (s >= columnCount) continue;

            (float mn, float pf) = ContentWidths(cell, metrics);

            float sumMin = 0f, sumPref = 0f;
            for (int c = s; c <= e; c++) { sumMin += minW[c]; sumPref += prefW[c]; }
            sumMin += borderSpacing * (e - s);
            sumPref += borderSpacing * (e - s);

            if (mn > sumMin)
            {
                float each = (mn - sumMin) / (e - s + 1);
                for (int c = s; c <= e; c++) minW[c] += each;
            }
            if (pf > sumPref)
            {
                float each = (pf - sumPref) / (e - s + 1);
                for (int c = s; c <= e; c++) prefW[c] += each;
            }
        }

        // Step C: distribute available width.
        float spacing = borderSpacing * (columnCount + 1);
        float avail = MathF.Max(0f, tableWidth - spacing);
        float totalMin = minW.Sum();
        float totalPref = prefW.Sum();
        float[] result = new float[columnCount];

        int autoCols = pctCol.Count(p => !p);
        if (totalPref <= avail && autoCols > 0 && autoCols < columnCount)
        {
            // Percentage columns keep their declared width; the spare width goes to the auto
            // columns in proportion to their max-content width (as browsers do), so a
            // `<td style="width:20%">` next to an auto title column stays at 20%.
            float spare = avail - totalPref;
            float autoPref = 0f;
            for (int c = 0; c < columnCount; c++)
                if (!pctCol[c]) autoPref += prefW[c];
            for (int c = 0; c < columnCount; c++)
            {
                float share = pctCol[c] ? 0f
                    : autoPref > 0f ? spare * prefW[c] / autoPref : spare / autoCols;
                result[c] = prefW[c] + share;
            }
        }
        else if (totalPref <= avail)
        {
            float bonus = columnCount > 0 ? (avail - totalPref) / columnCount : 0f;
            for (int c = 0; c < columnCount; c++)
                result[c] = prefW[c] + bonus;
        }
        else if (totalMin <= avail)
        {
            float range = totalPref - totalMin;
            float scale = range > 0f ? (avail - totalMin) / range : 1f;
            for (int c = 0; c < columnCount; c++)
                result[c] = minW[c] + (prefW[c] - minW[c]) * scale;
        }
        else
        {
            float scale = totalMin > 0f ? avail / totalMin : 1f;
            for (int c = 0; c < columnCount; c++)
                result[c] = minW[c] * scale;
        }

        return result;
    }

    // CSS 2.1 §17.5.2.2: a cell's min-content (narrowest without overflow) and max-content
    // (preferred, no wrapping) widths, including the cell's own padding and border.
    private static (float min, float preferred) ContentWidths(TableCellBox cell, ITextMetrics metrics) =>
        IntrinsicWidths(cell, metrics);

    /// <summary>
    /// Min-content and max-content widths of <paramref name="box"/> including its padding and
    /// border (and its margins, except for table cells). Also the shrink-to-fit basis of
    /// inline-blocks (CSS 2.1 §10.3.9).
    /// </summary>
    internal static (float Min, float Pref) IntrinsicWidths(BoxNode box, ITextMetrics metrics)
    {
        switch (box)
        {
            case InlineBox inline when inline.Text != null || inline.Children.Count == 0:
                return TextWidths(inline, metrics);
            case ReplacedBox img:
            {
                // An image is atomic: it neither wraps nor shrinks below its used width.
                float w = img.Width > 0f ? img.Width
                    : img.NaturalWidth > 0f
                        ? (img.Height > 0f && img.NaturalHeight > 0f
                            ? img.Height * img.NaturalWidth / img.NaturalHeight
                            : img.NaturalWidth)
                        : 0f;
                if (img.MaxWidth >= 0f && w > img.MaxWidth) w = img.MaxWidth;
                w += HorizontalExtras(img) + img.MarginLeft + img.MarginRight;
                return (w, w);
            }
            case TableRowBox row:
            {
                // Cells of a nested table's row sit side by side.
                float rowMin = 0f, rowPref = 0f;
                foreach (BoxNode cell in row.Children)
                {
                    (float cMin, float cPref) = IntrinsicWidths(cell, metrics);
                    rowMin += cMin;
                    rowPref += cPref;
                }
                return (rowMin, rowPref);
            }
        }

        float min = 0f, pref = 0f, line = 0f;
        InlineBox? lineFont = null;
        bool lineStarted = false;
        // Under white-space:nowrap/pre the inline siblings of a line cannot wrap apart, so the
        // whole line is also the minimum.
        string? whiteSpace = box.WhiteSpace ?? box.Source?.Style.GetValue("white-space");
        bool noWrap = whiteSpace is "nowrap" or "pre";
        foreach (BoxNode child in box.Children)
        {
            (float cMin, float cPref) = IntrinsicWidths(child, metrics);
            if (cMin > min) min = cMin;
            if (child.IsInlineLevel && child is not LineBreakBox)
            {
                // Inline siblings share a line in the max-content layout, separated by the
                // inter-word space the inline layout puts between them.
                InlineBox? font = child as InlineBox ?? (child as BlockBox)?.InlineStrut;
                if (lineStarted && cPref > 0f && !child.GlueBefore && (lineFont ?? font) is { } spaceFont)
                    line += metrics.GetCharWidth(' ', spaceFont.FontFamily, spaceFont.FontSize, spaceFont.Bold, spaceFont.Italic);
                if (cPref > 0f)
                {
                    line += cPref;
                    lineStarted = true;
                    lineFont = font ?? lineFont;
                }
            }
            else
            {
                if (line > pref) pref = line;
                if (noWrap && line > min) min = line;
                line = 0f;
                lineStarted = false;
                if (child is not LineBreakBox && cPref > pref) pref = cPref;
            }
        }
        if (line > pref) pref = line;
        if (noWrap && line > min) min = line;
        if (pref < min) pref = min;

        // CSS 2.1 §10.4: min-width raises both contributions of a non-cell box.
        if (box is not TableCellBox && box.MinWidth > 0f)
        {
            if (box.MinWidth > min) min = box.MinWidth;
            if (box.MinWidth > pref) pref = box.MinWidth;
        }

        // An author length width (percentages resolve later, against the table) fixes the
        // box's contribution; content wider than it still sets the minimum.
        if (box.Width > 0f)
        {
            if (box.Width > min) min = box.Width;
            pref = box is TableCellBox ? MathF.Max(min, box.Width) : box.Width;
        }

        float extras = HorizontalExtras(box) + (box is TableCellBox ? 0f : box.MarginLeft + box.MarginRight);
        return (min + extras, pref + extras);
    }

    private static float HorizontalExtras(BoxNode box) =>
        box.PaddingLeft + box.PaddingRight + box.BorderLeft + box.BorderRight;

    // Min = longest unbreakable word (the whole text under white-space:nowrap); pref = full line.
    private static (float Min, float Pref) TextWidths(InlineBox inline, ITextMetrics metrics)
    {
        if (string.IsNullOrEmpty(inline.Text)) return (0f, 0f);
        bool preserve = inline.WhiteSpace is "pre" or "pre-wrap";
        float min = 0f, wordW = 0f, lineW = 0f;
        bool prevSpace = true; // leading whitespace collapses away (CSS 2.1 §16.6.1)
        bool pendingSpace = false; // trailing whitespace collapses away too
        foreach (char c in inline.Text)
        {
            if (c is ' ' or '\t' or '\n' or '\r')
            {
                if (wordW > min) min = wordW;
                wordW = 0f;
                if (preserve)
                {
                    lineW += metrics.GetCharWidth(' ', inline.FontFamily, inline.FontSize, inline.Bold, inline.Italic);
                    continue;
                }
                // A run of source whitespace renders as one space between words.
                if (!prevSpace) pendingSpace = true;
                prevSpace = true;
                continue;
            }
            if (pendingSpace)
            {
                lineW += metrics.GetCharWidth(' ', inline.FontFamily, inline.FontSize, inline.Bold, inline.Italic);
                pendingSpace = false;
            }
            prevSpace = false;
            float cw = metrics.GetCharWidth(c, inline.FontFamily, inline.FontSize, inline.Bold, inline.Italic);
            wordW += cw;
            lineW += cw;
        }
        if (wordW > min) min = wordW;
        if (inline.WhiteSpace is "nowrap" or "pre") min = lineW;
        return (min, lineW);
    }

    // G20: parse a CSS percentage string (e.g. "16%", " 16% ") into a float value 0-100.
    // Returns false (no-op) for null, empty, non-numeric prefix, or bare "%".
    private static bool TryParsePercent(string? raw, out float percent)
    {
        percent = 0f;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        ReadOnlySpan<char> span = raw.AsSpan().Trim();
        if (span.IsEmpty || span[^1] != '%') return false;
        span = span[..^1].TrimEnd();
        if (span.IsEmpty) return false;
        if (!float.TryParse(span, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out float val)) return false;
        percent = val;
        return true;
    }
}
