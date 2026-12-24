namespace Muonroi.Pdf.Tests.Service;

[Collection(PdfRenderCollection.Name)]
public sealed class PageLimitTests
{
    private static string Pages(int count) =>
        "<html><body>X" + string.Concat(Enumerable.Repeat("<div style='page-break-before:always'>X</div>", count - 1)) + "</body></html>";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LimitAppliesToPhysicalPagesBeforeWriting(bool merged)
    {
        using var provider = PdfServiceTestHarness.BuildProvider(PdfServiceTestHarness.ValidConfig(
            new Dictionary<string, string?> { ["PdfConfigs:Limits:MaxPages"] = "2" }));
        var service = provider.GetRequiredService<IMPdfService>();
        using var destination = new MemoryStream();
        var options = new PdfRenderOptions { Footer = new PdfHeaderFooter(RightHtml: "counter(page)/counter(pages)") };
        var error = await Assert.ThrowsAsync<PdfInputLimitException>(() => merged
            ? service.RenderMultiPageAsync(new[] { Pages(2), Pages(1) }, destination, options)
            : service.RenderAsync(Pages(3), destination, options));
        error.LimitName.Should().Be("MaxPages");
        error.LimitValue.Should().Be(2);
        error.ActualValue.Should().Be(3);
        destination.Length.Should().Be(0);
        var result = await service.RenderAsync(Pages(2), destination, options);
        result.PageCount.Should().Be(2);
    }

    [Fact]
    public async Task ConfiguredLimitCanExceedDefaultWithoutChangingOtherProviders()
    {
        using var extended = PdfServiceTestHarness.BuildProvider(PdfServiceTestHarness.ValidConfig(
            new Dictionary<string, string?> { ["PdfConfigs:Limits:MaxPages"] = "1001" }));
        using var normal = PdfServiceTestHarness.BuildProvider();
        var html = Pages(1001);
        var result = await extended.GetRequiredService<IMPdfService>().RenderAsync(html, Stream.Null, new PdfRenderOptions());
        result.PageCount.Should().Be(1001);
        var error = await Assert.ThrowsAsync<PdfInputLimitException>(() =>
            normal.GetRequiredService<IMPdfService>().RenderAsync(html, Stream.Null, new PdfRenderOptions()));
        error.LimitValue.Should().Be(1000);
    }

    [Fact]
    public async Task DirectFactoryRespectsExplicitParserBudget()
    {
        var service = MPdf.Create(c =>
        {
            c.Policy.UseConfiguredDocumentLimits = true;
            c.Limits.MaxElementCount = 5;
        });
        var error = await Assert.ThrowsAsync<PdfInputLimitException>(() =>
            service.RenderAsync(Pages(10), Stream.Null, new PdfRenderOptions()));
        error.LimitName.Should().Be("MaxElementCount");
        error.LimitValue.Should().Be(5);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RaisingPagesDoesNotImplicitlyRelaxDocumentPolicy(bool optIn)
    {
        using var provider = PdfServiceTestHarness.BuildProvider(PdfServiceTestHarness.ValidConfig(
            new Dictionary<string, string?>
            {
                ["PdfConfigs:Limits:MaxPages"] = "10000",
                ["PdfConfigs:Limits:MaxElementCount"] = "200000",
                ["PdfConfigs:Policy:UseConfiguredDocumentLimits"] = optIn.ToString()
            }));
        var limits = provider.GetRequiredService<IPdfCssPolicy>().Limits;
        limits.Should().Be(PdfPolicyLimits.Strict with
        {
            MaxPages = 10000,
            MaxHtmlBytes = optIn ? 8388608 : PdfPolicyLimits.Strict.MaxHtmlBytes,
            MaxElementCount = optIn ? 200000 : PdfPolicyLimits.Strict.MaxElementCount
        });
    }
}
