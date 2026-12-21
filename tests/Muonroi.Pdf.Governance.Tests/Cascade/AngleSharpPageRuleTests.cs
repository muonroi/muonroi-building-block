namespace Muonroi.Pdf.Governance.Tests.Cascade;

public sealed class AngleSharpPageRuleTests
{
    private static async Task<IStyledDocument> ParseAndCascadeAsync(string html, string? userCss = null)
    {
        var parser = new AngleSharpHtmlParser();
        IParsedDocument parsed = await parser.ParseAsync(html).ConfigureAwait(false);
        var engine = new AngleSharpCascadeEngine();
        return await engine.CascadeAsync(parsed, userCss).ConfigureAwait(false);
    }

    [Fact]
    public async Task PageRule_NoPageAtRule_ReturnsNull()
    {
        IStyledDocument doc = await ParseAndCascadeAsync(
            "<html><head><style>div { color: red; }</style></head><body><div>hi</div></body></html>")
            .ConfigureAwait(false);

        doc.PageRule.Should().BeNull();
    }

    [Fact]
    public async Task PageRule_WithSizeAndMarginShorthand_1_2_3_4_Values()
    {
        // 1 value (mm)
        IStyledDocument d1 = await ParseAndCascadeAsync(
            "<html><head><style>body { color: #000; } @page { size: A4; margin: 15mm; }</style></head><body></body></html>")
            .ConfigureAwait(false);
        d1.PageRule.Should().NotBeNull();
        // Owned CSS parser preserves @page size cleanly (fixing AngleSharp.Css beta drop).
        d1.PageRule!.Size.Should().Be("A4");
        d1.PageRule.Margins.Should().Be(PdfMargins.Uniform(15));
        d1.PageRule.HasTopMarginBoxes.Should().BeFalse();
        d1.PageRule.HasBottomMarginBoxes.Should().BeFalse();

        // 2 values (cm, pt)
        IStyledDocument d2 = await ParseAndCascadeAsync(
            "<html><head><style>@page { margin: 2cm 72pt; }</style></head><body></body></html>")
            .ConfigureAwait(false);
        d2.PageRule!.Size.Should().BeNull();
        d2.PageRule.Margins.TopMm.Should().BeApproximately(20.0, 0.01);
        d2.PageRule.Margins.BottomMm.Should().BeApproximately(20.0, 0.01);
        d2.PageRule.Margins.RightMm.Should().BeApproximately(72 * 0.352778, 0.01);
        d2.PageRule.Margins.LeftMm.Should().BeApproximately(72 * 0.352778, 0.01);

        // 3 values (mm, px, cm)
        IStyledDocument d3 = await ParseAndCascadeAsync(
            "<html><head><style>@page { margin: 5mm 100px 1.5cm; }</style></head><body></body></html>")
            .ConfigureAwait(false);
        d3.PageRule!.Margins.TopMm.Should().BeApproximately(5.0, 0.01);
        d3.PageRule.Margins.RightMm.Should().BeApproximately(100 * 0.264583, 0.01);
        d3.PageRule.Margins.LeftMm.Should().BeApproximately(100 * 0.264583, 0.01);
        d3.PageRule.Margins.BottomMm.Should().BeApproximately(15.0, 0.01);

        // 4 values
        IStyledDocument d4 = await ParseAndCascadeAsync(
            "<html><head><style>@page { margin: 4mm 8mm 12mm 16mm; }</style></head><body></body></html>")
            .ConfigureAwait(false);
        d4.PageRule!.Margins.Should().Be(new PdfMargins(4, 8, 12, 16));
    }

    [Fact]
    public async Task PageRule_IndividualMarginsAndFallbacks()
    {
        IStyledDocument doc = await ParseAndCascadeAsync(
            "<html><head><style>@page { margin-top: 12mm; margin-right: 1cm; margin-bottom: 20pt; margin-left: 40px; }</style></head><body></body></html>")
            .ConfigureAwait(false);

        doc.PageRule.Should().NotBeNull();
        doc.PageRule!.Margins.TopMm.Should().BeApproximately(12.0, 0.01);
        doc.PageRule.Margins.RightMm.Should().BeApproximately(10.0, 0.01);
        doc.PageRule.Margins.BottomMm.Should().BeApproximately(20 * 0.352778, 0.01);
        doc.PageRule.Margins.LeftMm.Should().BeApproximately(40 * 0.264583, 0.01);

        // Inches are supported (2in = 50.8mm); unsupported units fall back to 10mm
        IStyledDocument inchDoc = await ParseAndCascadeAsync(
            "<html><head><style>@page { margin-top: 2in; }</style></head><body></body></html>")
            .ConfigureAwait(false);
        inchDoc.PageRule.Should().NotBeNull();
        inchDoc.PageRule!.Margins.TopMm.Should().BeApproximately(50.8, 0.01);

        IStyledDocument empty = await ParseAndCascadeAsync(
            "<html><head><style>@page { margin-top: 2vw; }</style></head><body></body></html>")
            .ConfigureAwait(false);
        empty.PageRule.Should().NotBeNull();
        empty.PageRule!.Margins.Should().Be(PdfMargins.Default10mm);
    }

    [Fact]
    public async Task PageRule_AllSixMarginBoxes_QuotedEscapedAndCounters()
    {
        const string css = """
            @page {
                margin: 20mm;
                @top-left-corner { content: "ignored corner"; }
                @top-left { content: "Left \"Quote\""; }
                @top-center { content: 'Center \'Single\''; }
                @top-right { content: "Page " counter(page) " of " counter(pages); }
                @bottom-left { /* content */ content: "Footer Left" }
                @bottom-center { font-size: 9pt; content: counter(page) "/" counter(pages); }
                @bottom-right { content: "Right \\ Backslash"; }
            }
            """;

        IStyledDocument doc = await ParseAndCascadeAsync(
            $"<html><head><style>{css}</style></head><body><p>Body</p></body></html>")
            .ConfigureAwait(false);

        IPageRule rule = doc.PageRule!;
        rule.Should().NotBeNull();
        rule.HasTopMarginBoxes.Should().BeTrue();
        rule.HasBottomMarginBoxes.Should().BeTrue();
        rule.TopLeftHtml.Should().Be("Left \"Quote\"");
        rule.TopCenterHtml.Should().Be("Center 'Single'");
        rule.TopRightHtml.Should().Be("Page counter(page) of counter(pages)");
        rule.BottomLeftHtml.Should().Be("Footer Left");
        rule.BottomCenterHtml.Should().Be("counter(page)/counter(pages)");
        rule.BottomRightHtml.Should().Be("Right \\ Backslash");
    }

    [Fact]
    public async Task PageRule_IndividualTopAndBottomBoxFlags()
    {
        // Only @top-center
        IStyledDocument tc = await ParseAndCascadeAsync(
            "<html><head><style>@page { @top-center { content: \"TC\"; } }</style></head><body></body></html>")
            .ConfigureAwait(false);
        tc.PageRule!.HasTopMarginBoxes.Should().BeTrue();
        tc.PageRule.HasBottomMarginBoxes.Should().BeFalse();

        // Only @top-right
        IStyledDocument tr = await ParseAndCascadeAsync(
            "<html><head><style>@page { @top-right { content: \"TR\"; } }</style></head><body></body></html>")
            .ConfigureAwait(false);
        tr.PageRule!.HasTopMarginBoxes.Should().BeTrue();
        tr.PageRule.HasBottomMarginBoxes.Should().BeFalse();

        // Only @bottom-center
        IStyledDocument bc = await ParseAndCascadeAsync(
            "<html><head><style>@page { @bottom-center { content: \"BC\"; } }</style></head><body></body></html>")
            .ConfigureAwait(false);
        bc.PageRule!.HasTopMarginBoxes.Should().BeFalse();
        bc.PageRule.HasBottomMarginBoxes.Should().BeTrue();

        // Only @bottom-right
        IStyledDocument br = await ParseAndCascadeAsync(
            "<html><head><style>@page { @bottom-right { content: \"BR\"; } }</style></head><body></body></html>")
            .ConfigureAwait(false);
        br.PageRule!.HasTopMarginBoxes.Should().BeFalse();
        br.PageRule.HasBottomMarginBoxes.Should().BeTrue();
    }

    [Fact]
    public async Task PageRule_EmptyContentAndNoContentProperty_ReturnsNullSlots()
    {
        const string css = """
            @page {
                margin: 10mm;
                @top-left { color: red; }
                @top-center { content: "   "; }
                @top-right { font-family: content; }
                @bottom-left { content: ""; }
            }
            """;

        IStyledDocument doc = await ParseAndCascadeAsync(
            $"<html><head><style>{css}</style></head><body></body></html>")
            .ConfigureAwait(false);

        IPageRule rule = doc.PageRule!;
        rule.TopLeftHtml.Should().BeNull();
        rule.TopCenterHtml.Should().BeNull();
        rule.TopRightHtml.Should().BeNull();
        rule.BottomLeftHtml.Should().BeNull();
        rule.HasTopMarginBoxes.Should().BeFalse();
        rule.HasBottomMarginBoxes.Should().BeFalse();
    }

    [Fact]
    public async Task PageRule_MalformedUnclosedBraces_DoesNotThrow()
    {
        // Unclosed inner box brace inside @page
        IStyledDocument doc1 = await ParseAndCascadeAsync(
            "<html><head><style>@page { margin: 10mm; @top-left { content: \"unclosed\" </style></head><body></body></html>")
            .ConfigureAwait(false);
        // AngleSharp may still parse @page or drop it; either way it must not throw
        if (doc1.PageRule is not null)
        {
            doc1.PageRule.TopLeftHtml.Should().BeNull();
        }
    }
}
