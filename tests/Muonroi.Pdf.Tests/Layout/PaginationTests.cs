namespace Muonroi.Pdf.Tests.Layout;

public sealed class PaginationTests
{
    // SC4: page-break-before:always forces the element to start on a new page
    [Fact]
    public void PageBreakBeforeAlways_SecondBlock_IsOnPageIndex1()
    {
        var root = new FakeStyledNode("div", new() { ["display"] = "block" });
        var block1 = new FakeStyledNode("p", new() { ["display"] = "block" });
        var textNode1 = new FakeStyledNode("span") { IsText = true, TextContent = "Page 1 content" };
        block1.ChildList.Add(textNode1);

        var block2 = new FakeStyledNode("p", new()
        {
            ["display"] = "block",
            ["page-break-before"] = "always",
        });
        var textNode2 = new FakeStyledNode("span") { IsText = true, TextContent = "Page 2 content" };
        block2.ChildList.Add(textNode2);

        root.ChildList.Add(block1);
        root.ChildList.Add(block2);

        var doc = new FakeStyledDocument(root);
        var engine = new LayoutEngine();
        var result = (PositionedPageList)engine.Layout(
            doc, new PdfRenderOptions(), new PdfConfigs.PdfLimits(), CancellationToken.None);

        result.PageCount.Should().Be(2,
            because: "page-break-before:always forces the second block to start on a new page");
        result.Pages[1].Elements.Should().NotBeEmpty(
            because: "the second page should contain the forced-break element");
    }

    // SC5: counter(pages) is replaced with the total page count after two-pass layout
    [Fact]
    public void CounterPages_ResolvesToCorrectTotalAfterTwoPassLayout()
    {
        // Single-page document with an inline text node containing "counter(pages)"
        var root = new FakeStyledNode("div", new() { ["display"] = "block" });
        var counterText = new FakeStyledNode("span")
        {
            IsText = true,
            TextContent = "counter(pages)"
        };
        root.ChildList.Add(counterText);

        var doc = new FakeStyledDocument(root);
        var engine = new LayoutEngine();
        var result = (PositionedPageList)engine.Layout(
            doc, new PdfRenderOptions(), new PdfConfigs.PdfLimits(), CancellationToken.None);

        // After two-pass layout the counter(pages) placeholder is replaced with the actual count
        var counterEl = result.Pages[0].Elements
            .First(e => e.Source is InlineBox);
        var inlineText = ((InlineBox)counterEl.Source).Text;

        inlineText.Should().NotContain("counter(",
            because: "the counter() placeholder must be replaced after two-pass layout");
        inlineText.Should().Be(result.PageCount.ToString(),
            because: "counter(pages) resolves to the total number of pages in the document");
    }

    // SC5: counter(page) is replaced with the 1-based page number
    [Fact]
    public void CounterPage_ResolvesToOneBased_PageNumber()
    {
        var root = new FakeStyledNode("div", new() { ["display"] = "block" });
        var counterText = new FakeStyledNode("span")
        {
            IsText = true,
            TextContent = "counter(page)"
        };
        root.ChildList.Add(counterText);

        var doc = new FakeStyledDocument(root);
        var engine = new LayoutEngine();
        var result = (PositionedPageList)engine.Layout(
            doc, new PdfRenderOptions(), new PdfConfigs.PdfLimits(), CancellationToken.None);

        var counterEl = result.Pages[0].Elements.First(e => e.Source is InlineBox);
        var inlineText = ((InlineBox)counterEl.Source).Text;

        inlineText.Should().Be("1",
            because: "counter(page) on page 0 (index) resolves to 1 (one-based)");
    }

    // MaxPages: exceeding 1000 pages throws PdfInputLimitException
    [Fact]
    public void MaxPages_Exceeded_ThrowsPdfInputLimitException()
    {
        // Build 1001 blocks each with page-break-before:always (except the first)
        var root = new FakeStyledNode("div", new() { ["display"] = "block" });
        for (int i = 0; i < 1002; i++)
        {
            var styles = new Dictionary<string, string> { ["display"] = "block" };
            if (i > 0) styles["page-break-before"] = "always";
            var block = new FakeStyledNode("p", styles);
            var t = new FakeStyledNode("span") { IsText = true, TextContent = $"p{i}" };
            block.ChildList.Add(t);
            root.ChildList.Add(block);
        }

        var doc = new FakeStyledDocument(root);
        var engine = new LayoutEngine();

        Action act = () => engine.Layout(
            doc, new PdfRenderOptions(), new PdfConfigs.PdfLimits(), CancellationToken.None);

        act.Should().Throw<PdfInputLimitException>(
            because: "documents exceeding 1000 pages must throw PdfInputLimitException");
    }

    // Real TCIS template GTND_F: a full-page <table> and its <body> wrapper both start at y=6 and
    // overflow the 538.587pt body by ~5.7pt. Breaking before the second box cannot help (the new
    // page starts at the same offset and overflows identically) and used to leave the table's
    // background alone on a blank page 1 with ALL content on page 2. The content must instead
    // start on page 1; only what genuinely overflows (the last line) continues on page 2.
    [Fact]
    public void SameStartBoxes_SlightlyTallerThanPage_DoNotLeaveBlankFirstPage()
    {
        var elements = new List<PositionedElement>
        {
            new() { Source = new TableBox { BackgroundColor = "#ffffff" }, Position = new Rect(0, 6f, 500, 538.243f) },
            new() { Source = new BlockBox { BackgroundColor = "#ffffff" }, Position = new Rect(0, 6f, 500, 538.243f) },
            new() { Source = new InlineBox { Text = "top" }, RenderedText = "top", Position = new Rect(10, 8f, 40, 12) },
            new() { Source = new InlineBox { Text = "bottom" }, RenderedText = "bottom", Position = new Rect(10, 530f, 40, 11.2f) },
        };

        var pages = new PaginationEngine().Paginate(
            elements, pageBodyHeight: 538.587f, pageTopMarginPt: 28.35f, pageBottomMarginPt: 28.35f,
            pageWidth: 842f, pageHeight: 595.28f, totalPages: 1, running: null);

        pages.Pages[0].Elements.Should().Contain(e => e.RenderedText == "top",
            because: "a break before a box that starts at the same Y as the page's content is futile, " +
                     "so the content is not pushed off page 1");
        pages.Pages.Should().HaveCount(2, because: "the last line (530 + 11.2 > 538.587) really overflows");
        pages.Pages[1].Elements.Should().Contain(e => e.RenderedText == "bottom");
    }

    [Fact]
    public void LaterBox_OverflowingPage_StillBreaks()
    {
        // Guard: the futile-break rule must not suppress ordinary breaks.
        var elements = new List<PositionedElement>
        {
            new() { Source = new InlineBox { Text = "a" }, RenderedText = "a", Position = new Rect(10, 0f, 40, 12) },
            new() { Source = new InlineBox { Text = "b" }, RenderedText = "b", Position = new Rect(10, 95f, 40, 12) },
        };

        var pages = new PaginationEngine().Paginate(
            elements, pageBodyHeight: 100f, pageTopMarginPt: 20f, pageBottomMarginPt: 20f,
            pageWidth: 420f, pageHeight: 140f, totalPages: 2, running: null);

        pages.Pages.Should().HaveCount(2);
        pages.Pages[1].Elements.Should().Contain(e => e.RenderedText == "b");
    }
}
