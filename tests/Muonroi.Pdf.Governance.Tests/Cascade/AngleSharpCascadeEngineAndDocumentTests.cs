using Muonroi.Core.Abstractions.Exceptions;
using NSubstitute;

namespace Muonroi.Pdf.Governance.Tests.Cascade;

public sealed class AngleSharpCascadeEngineAndDocumentTests
{
    private static async Task<IStyledDocument> ParseAndCascadeAsync(string html, string? userCss = null)
    {
        var parser = new AngleSharpHtmlParser();
        IParsedDocument parsed = await parser.ParseAsync(html).ConfigureAwait(false);
        var engine = new AngleSharpCascadeEngine();
        return await engine.CascadeAsync(parsed, userCss).ConfigureAwait(false);
    }

    [Fact]
    public async Task CascadeAsync_NonAngleSharpParsedDocument_ThrowsMArgumentException()
    {
        var engine = new AngleSharpCascadeEngine();
        IParsedDocument foreignDoc = Substitute.For<IParsedDocument>();

        Func<Task> act = async () => await engine.CascadeAsync(foreignDoc, null).ConfigureAwait(false);

        await act.Should().ThrowAsync<MArgumentException>().ConfigureAwait(false);
    }

    [Fact]
    public async Task CascadeAsync_WithUserStyleSheet_InjectsStyleIntoHead()
    {
        const string html = "<html><head></head><body><p id='p1'>hello</p></body></html>";

        IStyledDocument doc = await ParseAndCascadeAsync(html, "#p1 { color: #123456; }").ConfigureAwait(false);
        var ctx = (IPdfDocumentContext)doc;

        ctx.TotalStylesheetBytes.Should().BeGreaterThan(0);

        IStyledNode body = doc.Root.Children.Single(c => c.LocalName == "body");
        IStyledNode p = body.Children.Single(c => c.LocalName == "p");
        p.Style.GetValue("color").Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task CascadeAsync_WithNullOrEmptyUserStyleSheet_DoesNotInjectStyle()
    {
        const string html = "<html><head></head><body><p>hello</p></body></html>";

        IStyledDocument docNull = await ParseAndCascadeAsync(html, null).ConfigureAwait(false);
        ((IPdfDocumentContext)docNull).TotalStylesheetBytes.Should().Be(0);

        IStyledDocument docEmpty = await ParseAndCascadeAsync(html, string.Empty).ConfigureAwait(false);
        ((IPdfDocumentContext)docEmpty).TotalStylesheetBytes.Should().Be(0);
    }

    [Fact]
    public async Task StyledDocument_ExtractsAndDeduplicatesFontFaces()
    {
        const string css = """
            @font-face { font-family: 'Inter'; font-weight: normal; font-style: normal; }
            @font-face { font-family: "Inter"; font-weight: normal; font-style: normal; }
            @font-face { font-family: 'Roboto'; font-weight: bold; font-style: italic; }
            @font-face { font-family: 'Mono'; font-weight: 600; font-style: oblique; }
            @font-face { font-family: 'Fallback'; font-weight: 999; }
            @font-face { font-family: Plain; }
            """;

        IStyledDocument doc = await ParseAndCascadeAsync(
            $"<html><head><style>{css}</style></head><body></body></html>")
            .ConfigureAwait(false);

        doc.FontFaces.Should().HaveCount(5);
        doc.FontFaces.Should().Contain(new FontFaceDeclaration("Inter", FontWeight.Normal, FontStyle.Normal));
        doc.FontFaces.Should().Contain(new FontFaceDeclaration("Roboto", FontWeight.Bold, FontStyle.Italic));
        doc.FontFaces.Should().Contain(new FontFaceDeclaration("Mono", FontWeight.SemiBold, FontStyle.Oblique));
        doc.FontFaces.Should().Contain(new FontFaceDeclaration("Fallback", FontWeight.Normal, FontStyle.Normal));
        doc.FontFaces.Should().Contain(new FontFaceDeclaration("Plain", FontWeight.Normal, FontStyle.Normal));
    }

    [Fact]
    public async Task OwnedStyledNode_ElementTextAndCommentHandling_AndCaching()
    {
        const string html = "<html><head></head><body><!-- comment --><div data-role='box'>Hello</div></body></html>";

        IStyledDocument doc = await ParseAndCascadeAsync(html).ConfigureAwait(false);

        doc.Root.LocalName.Should().Be("html");
        doc.Root.IsElement.Should().BeTrue();
        doc.Root.IsText.Should().BeFalse();

        IStyledNode body = doc.Root.Children.Single(c => c.LocalName == "body");
        // Comment node is skipped; only the <div> element appears
        body.Children.Should().ContainSingle(c => c.LocalName == "div");

        IStyledNode div = body.Children.Single(c => c.LocalName == "div");
        div.GetAttribute("data-role").Should().Be("box");
        div.GetAttribute("non-existent").Should().BeNull();
        div.TextContent.Should().Be("Hello");

        // Style is cached across repeated accesses
        IComputedStyle styleFirst = div.Style;
        IComputedStyle styleSecond = div.Style;
        styleFirst.Should().BeSameAs(styleSecond);
        styleFirst.HasProperty("display").Should().BeTrue();
        styleFirst.HasProperty("not-set-prop").Should().BeFalse();
        styleFirst.GetValue("not-set-prop").Should().BeNull();

        // Text child node uses OwnedComputedStyle.Empty
        IStyledNode textNode = div.Children.Single();
        textNode.IsText.Should().BeTrue();
        textNode.IsElement.Should().BeFalse();
        textNode.LocalName.Should().Be("#text");
        textNode.TextContent.Should().Be("Hello");
        textNode.GetAttribute("id").Should().BeNull();
        textNode.Style.GetValue("color").Should().BeNull();
        textNode.Style.HasProperty("color").Should().BeFalse();
        // Repeated access returns cached empty style
        textNode.Style.Should().BeSameAs(textNode.Style);
    }
}
