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
}
