namespace Muonroi.Pdf.Internal.Layout;

internal sealed class LayoutContext
{
    public float PageWidth { get; set; }
    public float PageHeight { get; set; }
    public float AvailableWidth { get; set; }

    /// <summary>
    /// Containing-block height in points for percentage heights, or -1 when
    /// the containing block height is not definite (CSS 2.1 §10.5: a %
    /// height then computes to auto).
    /// </summary>
    public float ContainingHeight { get; set; } = -1f;
    public float CurrentY { get; set; }
    public int CurrentPageIndex { get; set; }
    public int TotalPages { get; set; }
    public ITextMetrics TextMetrics { get; set; } = EstimatedTextMetrics.Instance;
    public PdfMargins PageMargins { get; set; } = PdfMargins.Default10mm;

    public float PageMarginTopPt => (float)(PageMargins.TopMm * Units.MmToPt);
    public float PageMarginBottomPt => (float)(PageMargins.BottomMm * Units.MmToPt);
    public float PageMarginLeftPt => (float)(PageMargins.LeftMm * Units.MmToPt);
    public float PageMarginRightPt => (float)(PageMargins.RightMm * Units.MmToPt);

    public float RemainingHeight => PageHeight - CurrentY;

    /// <summary>
    /// CSS text-align value for the current block context.
    /// Null or "left" = default left alignment.
    /// </summary>
    public string? TextAlign { get; set; }

    // ContainingBlock for CSS position:absolute resolution.
    // Set by BlockLayoutEngine when entering a position:relative box with explicit dimensions.
    // Null = no positioned ancestor (abs-pos falls back to page coordinates).
    public Rect? ContainingBlockRect { get; set; }

    // A2: Content origin X for table cells — absolute X of the cell's content area left edge.
    // Default 0f means "use PageMarginLeftPt" (page-level normal flow).
    // Set by TableLayoutEngine.CellContext to the cell's column X so inline/block content
    // inside cells renders at the correct column position, not at the page left margin.
    public float ContentOriginX { get; set; }

    /// <summary>
    /// Placed floats in the current BFC. Populated by BlockLayoutEngine float placement;
    /// queried by FloatPlacementSolver for every subsequent float or line box.
    /// Lifecycle: cleared when entering a BFC root (same reset point as the four old cursor fields).
    /// Per-phase scope: single BFC per RunLayout call — nested BFC stacks deferred to Phase 8.9.
    /// </summary>
    private List<FloatExclusion>? _exclusions;
    public List<FloatExclusion> Exclusions
    {
        get => _exclusions ??= new();
        set => _exclusions = value;
    }

    /// <summary>
    /// Multi-page table header groups (<c>&lt;thead&gt;</c>) recorded during table layout so
    /// <see cref="PaginationEngine"/> can repeat headers at the top of continuation pages.
    /// </summary>
    private List<TableHeaderRepeatGroup>? _tableHeaders;
    public List<TableHeaderRepeatGroup> TableHeaders
    {
        get => _tableHeaders ??= new();
        set => _tableHeaders = value;
    }

    /// <summary>
    /// Repeatable group-header row bands (<c>data-mr-repeat-group</c> rows, e.g.
    /// nested report group headers) recorded during table layout so
    /// <see cref="PaginationEngine"/> can re-stamp the active headers under the
    /// column header on continuation pages.
    /// </summary>
    private List<RepeatRowBand>? _repeatRows;
    public List<RepeatRowBand> RepeatRows
    {
        get => _repeatRows ??= new();
        set => _repeatRows = value;
    }
}

internal sealed class TableHeaderRepeatGroup
{
    public float TableStartY { get; init; }
    public float TableEndY { get; init; }
    public float HeaderStartY { get; init; }
    public float HeaderHeight { get; init; }
    public required List<PositionedElement> HeaderElements { get; init; }
}

/// <summary>
/// One repeatable group-header row: active from its own Y until
/// <see cref="ActiveUntilY"/> (the subtotal row that closes the group,
/// inclusive, or the next header of the same/shallower level / table end,
/// exclusive). While active, a page starting inside the group re-stamps this
/// row under the repeating column header.
/// </summary>
internal sealed class RepeatRowBand
{
    public int Level { get; init; }
    public float StartY { get; init; }
    public float Height { get; init; }
    public float ActiveUntilY { get; set; }
    public bool ActiveUntilInclusive { get; set; }
    public required List<PositionedElement> Elements { get; init; }

    public bool IsActiveAt(float bodyStartY) =>
        StartY < bodyStartY - 0.5f &&
        (ActiveUntilInclusive
            ? bodyStartY <= ActiveUntilY + 0.5f
            : bodyStartY < ActiveUntilY - 0.5f);
}
