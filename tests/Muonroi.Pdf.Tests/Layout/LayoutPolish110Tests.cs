using Muonroi.Pdf.Enterprise.Designer;
using Muonroi.Pdf.Governance.Policies;
using Muonroi.Pdf.Manipulation;

namespace Muonroi.Pdf.Tests.Layout;

public sealed class LayoutPolish110Tests
{
    private static async Task<string> RenderTextAsync(string html, PdfRenderOptions? options = null)
    {
        var svc = MPdf.Create(c => c.Policy.AllowModernLayout = true);
        var (bytes, _) = await svc.RenderToBytesAsync(html, options ?? new PdfRenderOptions
        {
            Policy = new DesignerPrintPolicy(),
        });
        var pages = await PdfManipulator.ExtractTextAsync(bytes);
        return string.Join("\n---PAGE---\n", pages);
    }

    [Fact]
    public async Task DesignerPolicy_AllowsBorderCollapseFlexGrid_StillBlocksScript()
    {
        var policy = new DesignerPrintPolicy();
        policy.Id.Should().Be("designer-print-v1");
        policy.Limits.Should().Be(PdfPolicyLimits.Strict);

        const string ok = "<html><head><style>table{border-collapse:collapse}.r{display:flex}.g{display:grid}</style></head>"
            + "<body><div class='r'><span>a</span></div><table><tr><td>x</td></tr></table></body></html>";
        string text = await RenderTextAsync(ok);
        text.Should().Contain("x");

        const string bad = "<html><body><script>alert(1)</script><p>x</p></body></html>";
        var svc = MPdf.Create(c => c.Policy.AllowModernLayout = true);
        Func<Task> act = async () => await svc.RenderToBytesAsync(bad,
            new PdfRenderOptions { Policy = new DesignerPrintPolicy() });
        await act.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task DesignerRenderer_DefaultPolicy_RendersBorderCollapseTemplate()
    {
        var renderer = new PdfTemplateRenderer(
            MPdf.Create(c => c.Policy.AllowModernLayout = true),
            AlwaysAllowFeatureGate.Instance);
        const string template = "<html><head><style>table{width:100%;border-collapse:collapse}"
            + "td{border:1px solid #999;padding:4px}.row{display:flex;justify-content:space-between}</style></head>"
            + "<body><div class='row'><span>{{title}}</span><b>VIP</b></div>"
            + "<table><tr><td>Item</td><td>100</td></tr></table></body></html>";
        var result = await renderer.RenderAsync(template,
            new Dictionary<string, object?> { ["title"] = "Invoice" });
        result.Pdf.Length.Should().BeGreaterThan(1000);
        result.Render.PageCount.Should().Be(1);
    }

    [Fact]
    public async Task Ellipsis_NowrapOverflowHidden_TruncatesWithEllipsis()
    {
        const string html = "<html><head><style>.c{width:120px;white-space:nowrap;overflow:hidden;"
            + "text-overflow:ellipsis;font-size:12px}</style></head><body>"
            + "<div class='c'>Alpha bravo charlie delta echo foxtrot golf hotel india</div></body></html>";
        string text = await RenderTextAsync(html);
        text.Should().Contain("…");
        text.Should().Contain("Alpha");
        text.Should().NotContain("india");
    }

    [Fact]
    public async Task Ellipsis_InTableCell_Truncates()
    {
        const string html = "<html><head><style>table{width:200px;border-collapse:collapse;table-layout:fixed}"
            + "td{white-space:nowrap;overflow:hidden;text-overflow:ellipsis;font-size:12px}</style></head><body>"
            + "<table><tr><td>Alpha bravo charlie delta echo foxtrot golf</td><td>ok</td></tr></table></body></html>";
        string text = await RenderTextAsync(html);
        text.Should().Contain("…");
        text.Should().NotContain("foxtrot");
    }

    [Fact]
    public async Task Orphans_ParagraphAtPageBottom_MovesToNextPage()
    {
        // Fill most of page 1, then a paragraph whose first line alone would strand
        // at the bottom: orphans:3 must move the whole paragraph start to page 2.
        string filler = string.Concat(Enumerable.Repeat(
            "<p style='font-size:12px;line-height:14px;margin:0'>filler line of text here</p>", 62));
        string para = "<p style='font-size:12px;line-height:14px;margin:0;orphans:3'>"
            + string.Join(" ", Enumerable.Repeat("orphanword", 60)) + "</p>";
        string text = await RenderTextAsync($"<html><body>{filler}{para}</body></html>");
        string[] pages = text.Split("---PAGE---");
        pages.Length.Should().BeGreaterThan(1);
        pages[0].Should().NotContain("orphanword");
        pages[1].Should().Contain("orphanword");
    }

    [Fact]
    public async Task Widows_LastLineAloneOnNextPage_PullsPreviousLine()
    {
        string filler = string.Concat(Enumerable.Repeat(
            "<p style='font-size:12px;line-height:14px;margin:0'>filler line of text here</p>", 61));
        string para = "<p style='font-size:12px;line-height:14px;margin:0;widows:2'>"
            + string.Join(" ", Enumerable.Repeat("widowword", 90)) + "</p>";
        string text = await RenderTextAsync($"<html><body>{filler}{para}</body></html>");
        string[] pages = text.Split("---PAGE---");
        pages.Length.Should().BeGreaterThan(1);
        int lastPageWords = pages[^1].Split("widowword").Length - 1;
        lastPageWords.Should().BeGreaterThan(10);
    }

    [Fact]
    public async Task DirInheritance_RtlContainer_AlignsAndRenders()
    {
        const string html = "<html><body><div dir='rtl'><p>مرحبا بالعالم تقرير</p>"
            + "<p style='unicode-bidi:isolate'>123 مرحبا</p></div></body></html>";
        string text = await RenderTextAsync(html);
        text.Length.Should().BeGreaterThan(0);
    }
}
