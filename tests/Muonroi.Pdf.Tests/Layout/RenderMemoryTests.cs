namespace Muonroi.Pdf.Tests.Layout;

public sealed class RenderMemoryTests
{
    [Theory]
    [InlineData("left", 0f, "abc")]
    [InlineData("center", 1.2f, "counter(pages)")]
    [InlineData("right", 1.5f, "mã-đơn")]
    [InlineData("justify", 1f, "long-unbroken-token")]
    public void SingleWordMatchesGeneralLayout(string align, float factor, string text)
    {
        var run = new InlineBox
        {
            Source = new FakeStyledNode("#text") { IsText = true, IsElement = false },
            Text = text, TextTransform = "uppercase", LineHeightFactor = factor
        };
        var context = new LayoutContext
        {
            AvailableWidth = 12, ContentOriginX = 50, CurrentY = 125.25f,
            TotalPages = 11, TextAlign = align
        };
        var engine = new InlineLayoutEngine();
        var fast = new List<PositionedElement>();
        var normal = new List<PositionedElement>();
        var runs = new BoxNode[] { run };
        InlineLayoutEngine.IsSingleWord(run).Should().BeTrue();
        float height = engine.Layout(runs, context, fast, 2);
        // An iterator forces the general line builder for the same input.
        float expected = engine.Layout(runs.Where(_ => true), context, normal, 2);
        height.Should().Be(expected);
        fast.Single().Position.Should().Be(normal.Single().Position);
        fast.Single().RenderedText.Should().Be(normal.Single().RenderedText);
        fast.Single().PageIndex.Should().Be(2);
    }

    [Theory]
    [InlineData("two words", null)]
    [InlineData("soft\u200Bbreak", null)]
    [InlineData("wrapped", "break-word")]
    [InlineData("wrapped", "break-all")]
    public void PossibleLineBreaksRequireNormalMeasurement(string text, string? wordBreak)
    {
        var run = new InlineBox
        {
            Source = new FakeStyledNode("#text") { IsText = true, IsElement = false },
            Text = text, WordBreak = wordBreak
        };
        InlineLayoutEngine.IsSingleWord(run).Should().BeFalse();
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public void PaginationPreservesBorrowedAndRepeatingPositions(bool owned, bool repeat, bool reused)
    {
        var element = new PositionedElement
        {
            Source = new InlineBox { Text = "Title" },
            Position = new Rect(5, 10, 12, 15)
        };
        var headers = new List<TableHeaderRepeatGroup>();
        if (repeat)
            headers.Add(new TableHeaderRepeatGroup { HeaderElements = [element], HeaderHeight = 15 });
        var pages = new PaginationEngine().Paginate([element], 100, 20, 20, 300, 140, 1,
            null, tableHeaders: headers, ownsElements: owned);
        var placed = pages.Pages.Single().Elements.Single();
        ReferenceEquals(placed, element).Should().Be(reused);
        placed.Position.Y.Should().Be(30);
        element.Position.Y.Should().Be(reused ? 30 : 10);
    }

    [Theory]
    [InlineData("  Port\tcode  A ", "center", 240f, true)]
    [InlineData("H\u1ea3i Ph\u00f2ng", "right", 170f, true)]
    [InlineData("LOT\u200B42", "left", 180f, true)]
    [InlineData("A B C D E F G H", "justify", 300f, true)]
    [InlineData("A B C D E F G H I", "center", 300f, false)]
    [InlineData("too wide", "left", 12f, false)]
    [InlineData("page counter(pages)", "right", 180f, false)]
    [InlineData(" \t \r\n ", "left", 180f, false)]
    public void PlainLineMatchesGeneralLayoutAndFallsBackAtomically(string text, string align, float width, bool fits)
    {
        var run = new InlineBox
        {
            Source = new FakeStyledNode("#text") { IsText = true, IsElement = false },
            Text = text, FontSize = 11.3f, LineHeightFactor = 1.2f
        };
        var context = new LayoutContext
        {
            AvailableWidth = width, ContentOriginX = 42.3f, CurrentY = 125.25f, TotalPages = 17, TextAlign = align
        };
        var engine = new InlineLayoutEngine();
        var actual = new List<PositionedElement>();
        var expected = new List<PositionedElement>();
        var band = FloatPlacementSolver.AvailableWidthAtY(context.CurrentY, 12,
            new ContainingBlock(context.ContentOriginX, width), context.Exclusions);
        InlineLayoutEngine.TryPlainLine(run, context, band.AvailableWidth, align, band.StartX, context.CurrentY,
            actual, 2, out float height).Should().Be(fits);
        if (!fits)
        {
            actual.Should().BeEmpty();
            height = engine.Layout([run], context, actual, 2);
        }
        height.Should().Be(engine.Layout(Enumerable.Repeat<BoxNode>(run, 1).Where(_ => true), context, expected, 2));
        actual.Select(e => (e.RenderedText, e.Position, e.PageIndex))
            .Should().Equal(expected.Select(e => (e.RenderedText, e.Position, e.PageIndex)));
    }

    [Theory]
    [InlineData("middle", 160f)]
    [InlineData("bottom", 45f)]
    [InlineData("top", 210f)]
    [InlineData("top", 242.85f)]
    public void CellCoordinatesMatchBlockLayout(string alignment, float width)
    {
        List<PositionedElement> LayoutCell(bool textNode)
        {
            var block = new BlockLayoutEngine();
            var engine = new TableLayoutEngine(block, block.InlineEngine);
            var run = new InlineBox
            {
                Source = new FakeStyledNode("#text") { IsText = textNode, IsElement = !textNode },
                Text = "Port 01", FontSize = 10.5f, TextTransform = "uppercase", LineHeightFactor = 1.25f
            };
            var cell = new TableCellBox
            {
                Children = [run], VerticalAlign = alignment, TextAlign = "right", Height = 51.3f,
                PaddingTop = 1.25f, PaddingLeft = 3.25f, PaddingRight = 2.1f, BorderRight = .75f
            };
            var group = new TableRowGroupBox { Children = [new TableRowBox { Children = [cell] }] };
            var table = new TableBox { TableLayout = "fixed", Children = [group] };
            var result = new List<PositionedElement>();
            engine.Layout(table, new LayoutContext { CurrentY = 120033.6f, ContentOriginX = 38.3f, AvailableWidth = width }, result, 1);
            return result;
        }
        var expected = LayoutCell(false);
        expected.Count.Should().Be(3);
        LayoutCell(true).Select(e => (e.RenderedText, e.Position)).Should()
            .Equal(expected.Select(e => (e.RenderedText, e.Position)));
    }

    [Fact]
    public void OnlyRepeatedPositionsArePreservedWhenLayoutTransfersOwnership()
    {
        static PositionedElement At(float y) => new()
        {
            Position = new Rect(2, y, 20, 10), Source = new InlineBox { Text = "test" }
        };
        var header = At(0);
        var group = At(15);
        var body = At(30);
        var next = At(102);
        var pages = new PaginationEngine().Paginate([header, group, body, next], 100, 20, 20, 300, 140, 2, null,
            tableHeaders: [new TableHeaderRepeatGroup { HeaderElements = [header], HeaderHeight = 10, TableEndY = 200 }],
            repeatRows: [new RepeatRowBand { Elements = [group], StartY = 15, Height = 10, ActiveUntilY = 200 }],
            ownsElements: true);
        pages.Pages.Count.Should().Be(2);
        header.Position.Y.Should().Be(0);
        group.Position.Y.Should().Be(15);
        pages.Pages[0].Elements.Last().Should().BeSameAs(body);
        pages.Pages[1].Elements.Select(e => e.Position.Y).Should().Equal(20f, 30f, 40f);
        pages.Pages[1].Elements.Last().Should().BeSameAs(next);
    }
}
