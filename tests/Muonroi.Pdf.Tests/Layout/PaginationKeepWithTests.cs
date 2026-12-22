namespace Muonroi.Pdf.Tests.Layout;

/// <summary>
/// Paginator keep-with-next/previous row bands (master-detail reports):
/// a group-header row (break-after:avoid) must not be orphaned at a page
/// bottom, a subtotal row (break-before:avoid) must not be stranded alone at
/// the next page top, the repeating thead is stamped on the continuation
/// page, and a forced break on the first element leaves no blank page.
/// </summary>
public sealed class PaginationKeepWithTests
{
    private static PositionedElement Cell(float y, float height, string? breakAfter = null,
        string? breakBefore = null) => new()
    {
        Position = new Rect(0, y, 100, height),
        Source = new TableCellBox { PageBreakAfter = breakAfter, PageBreakBefore = breakBefore },
    };

    private static PositionedPageList Paginate(
        List<PositionedElement> elements, float pageBodyHeight = 100f,
        IReadOnlyList<TableHeaderRepeatGroup>? headers = null) =>
        new PaginationEngine().Paginate(
            elements, pageBodyHeight, pageTopMarginPt: 0, pageBottomMarginPt: 0,
            pageWidth: 200, pageHeight: pageBodyHeight, totalPages: 0,
            running: null, tableHeaders: headers);

    [Fact]
    public void GroupHeaderRow_MovesWithFirstDetailRow()
    {
        // Rows: detail(0..40), detail(40..80), group header(80..95, fits),
        // detail(95..115, overflows) → header must move to page 2 with it.
        var elements = new List<PositionedElement>
        {
            Cell(0, 40), Cell(40, 40),
            Cell(80, 15, breakAfter: "avoid"),
            Cell(95, 20),
        };

        PositionedPageList result = Paginate(elements);

        result.PageCount.Should().Be(2);
        result.Pages[0].Elements.Should().HaveCount(2);
        result.Pages[1].Elements.Should().HaveCount(2);
        result.Pages[1].Elements[0].Position.Y.Should().Be(0); // group header at top
    }

    [Fact]
    public void SubtotalRow_KeepsWithPrecedingDetailRow()
    {
        // detail(0..40), detail(40..85), subtotal(85..105, overflows,
        // break-before:avoid) → preceding detail row moves with the subtotal.
        var elements = new List<PositionedElement>
        {
            Cell(0, 40), Cell(40, 45),
            Cell(85, 20, breakBefore: "avoid"),
        };

        PositionedPageList result = Paginate(elements);

        result.PageCount.Should().Be(2);
        result.Pages[0].Elements.Should().ContainSingle();
        result.Pages[1].Elements.Should().HaveCount(2);
    }

    [Fact]
    public void MovedBand_ContinuationPage_GetsRepeatedTableHeader()
    {
        var headerCell = Cell(0, 10);
        var headers = new[]
        {
            new TableHeaderRepeatGroup
            {
                TableStartY = 0, TableEndY = 500,
                HeaderStartY = 0, HeaderHeight = 10,
                HeaderElements = new List<PositionedElement> { headerCell },
            },
        };
        var elements = new List<PositionedElement>
        {
            Cell(0, 10),               // thead row itself
            Cell(10, 60),              // detail
            Cell(70, 15, breakAfter: "avoid"), // group header fits (70..85)
            Cell(85, 30),              // detail overflows (85..115 > 100)
        };

        PositionedPageList result = Paginate(elements, headers: headers);

        result.PageCount.Should().Be(2);
        // Page 2: repeated thead + moved group header + detail row.
        result.Pages[1].Elements.Should().HaveCount(3);
        result.Pages[1].Elements[0].Position.Y.Should().Be(0);   // stamped thead
        result.Pages[1].Elements[1].Position.Y.Should().Be(10);  // group header below it
    }

    [Fact]
    public void ForcedBreakOnFirstElement_LeavesNoBlankPage()
    {
        var elements = new List<PositionedElement>
        {
            Cell(0, 20, breakBefore: "always"),
            Cell(20, 20),
        };

        PositionedPageList result = Paginate(elements);

        result.PageCount.Should().Be(1);
        result.Pages[0].Elements.Should().HaveCount(2);
    }

    [Fact]
    public void TallerThanPageContainer_DoesNotForceBreakBeforeItself()
    {
        // Heading, then a multi-page table container (height > page) whose rows
        // paginate individually: the table must start on the heading's page.
        var elements = new List<PositionedElement>
        {
            Cell(0, 20),
            new()
            {
                Position = new Rect(0, 20, 100, 500),
                Source = new BlockBox(),
            },
            Cell(20, 30), Cell(50, 30), Cell(80, 30),
        };

        PositionedPageList result = Paginate(elements);

        result.Pages[0].Elements.Should().HaveCount(4); // heading + container + 2 rows
        result.PageCount.Should().Be(2);
    }

    [Fact]
    public void OversizedFirstElement_LandsOnFirstPage()
    {
        var elements = new List<PositionedElement> { Cell(0, 250), Cell(250, 20) };

        PositionedPageList result = Paginate(elements);

        result.Pages[0].Elements.Should().ContainSingle();
        result.PageCount.Should().Be(2);
    }
}
