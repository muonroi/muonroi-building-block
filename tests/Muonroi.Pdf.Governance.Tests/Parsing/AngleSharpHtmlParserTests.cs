using System.Text;

namespace Muonroi.Pdf.Governance.Tests.Parsing;

public sealed class AngleSharpHtmlParserTests
{
    [Fact]
    public async Task ParseAsync_ValidHtml_ReturnsParsedDocument()
    {
        var parser = new AngleSharpHtmlParser();
        const string html = "<html><head><title>Doc</title></head><body><p>Hello</p></body></html>";

        IParsedDocument parsed = await parser.ParseAsync(html).ConfigureAwait(false);

        parsed.Should().NotBeNull();
        var cascade = new AngleSharpCascadeEngine();
        IStyledDocument styled = await cascade.CascadeAsync(parsed, null).ConfigureAwait(false);
        var ctx = (IPdfDocumentContext)styled;
        ctx.SourceHtmlBytes.Should().Be((long)html.Length * 2);
        ctx.ElementCount.Should().BeGreaterThan(0);
        ctx.MaxDepth.Should().BeGreaterThanOrEqualTo(3);
    }

    [Fact]
    public async Task ParseAsync_EmptyHtml_Succeeds()
    {
        var parser = new AngleSharpHtmlParser();

        IParsedDocument parsed = await parser.ParseAsync(string.Empty).ConfigureAwait(false);

        parsed.Should().NotBeNull();
    }

    [Fact]
    public async Task ParseAsync_HtmlExceedsMaxBytes_ThrowsPdfInputLimitException()
    {
        var parser = new AngleSharpHtmlParser();
        int charCount = (int)(PdfConfigs.PdfLimits.Defaults.MaxHtmlBytes / 2) + 1;
        string hugeHtml = new('a', charCount);

        Func<Task> act = async () => await parser.ParseAsync(hugeHtml).ConfigureAwait(false);

        PdfInputLimitException ex = (await act.Should().ThrowAsync<PdfInputLimitException>().ConfigureAwait(false)).Which;
        ex.RuleId.Should().Be("limit.max-html-bytes");
        ex.LimitName.Should().Be("MaxHtmlBytes");
        ex.ActualValue.Should().Be((long)charCount * 2);
        ex.LimitValue.Should().Be(PdfConfigs.PdfLimits.Defaults.MaxHtmlBytes);
    }

    [Fact]
    public async Task ParseAsync_DomExceedsMaxDepth_ThrowsPdfInputLimitException()
    {
        var parser = new AngleSharpHtmlParser();
        const int depth = 260;
        var sb = new StringBuilder(depth * 11 + 32);
        sb.Append("<html><body>");
        for (int i = 0; i < depth; i++)
            sb.Append("<div>");
        sb.Append("leaf");
        for (int i = 0; i < depth; i++)
            sb.Append("</div>");
        sb.Append("</body></html>");

        Func<Task> act = async () => await parser.ParseAsync(sb.ToString()).ConfigureAwait(false);

        PdfInputLimitException ex = (await act.Should().ThrowAsync<PdfInputLimitException>().ConfigureAwait(false)).Which;
        ex.RuleId.Should().Be("limit.max-dom-depth");
        ex.LimitName.Should().Be("MaxDomDepth");
        ex.ActualValue.Should().BeGreaterThan(PdfConfigs.PdfLimits.Defaults.MaxDomDepth);
        ex.LimitValue.Should().Be(PdfConfigs.PdfLimits.Defaults.MaxDomDepth);
    }

    [Fact]
    public async Task ParseAsync_DomExceedsMaxElementCount_ThrowsPdfInputLimitException()
    {
        var parser = new AngleSharpHtmlParser();
        int count = PdfConfigs.PdfLimits.Defaults.MaxElementCount + 5;
        var sb = new StringBuilder(count * 7 + 32);
        sb.Append("<html><body>");
        for (int i = 0; i < count; i++)
            sb.Append("<b></b>");
        sb.Append("</body></html>");

        Func<Task> act = async () => await parser.ParseAsync(sb.ToString()).ConfigureAwait(false);

        PdfInputLimitException ex = (await act.Should().ThrowAsync<PdfInputLimitException>().ConfigureAwait(false)).Which;
        ex.RuleId.Should().Be("limit.max-element-count");
        ex.LimitName.Should().Be("MaxElementCount");
        ex.ActualValue.Should().BeGreaterThan(PdfConfigs.PdfLimits.Defaults.MaxElementCount);
        ex.LimitValue.Should().Be(PdfConfigs.PdfLimits.Defaults.MaxElementCount);
    }
}
