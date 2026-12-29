namespace Muonroi.Pdf.Rasterizer.Tests;

public sealed class OcrTests
{
    /// <summary>Deterministic fake engine: two Vietnamese words, known boxes.</summary>
    private sealed class FakeEngine : IPdfOcrEngine
    {
        public Task<PdfOcrResult> RecognizeAsync(PdfOcrImage image, PdfOcrOptions options,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new PdfOcrResult([
                new PdfOcrWord("HÓA", new PdfOcrBox(100, 100, 200, 60), 96, 1, 1, 1),
                new PdfOcrWord("ĐƠN", new PdfOcrBox(320, 100, 200, 60), 94, 1, 1, 1),
                new PdfOcrWord("Tổng", new PdfOcrBox(100, 220, 180, 60), 92, 1, 1, 2),
                new PdfOcrWord("cộng", new PdfOcrBox(300, 220, 180, 60), 91, 1, 1, 2),
                new PdfOcrWord("89.000.000", new PdfOcrBox(500, 220, 320, 60), 98, 1, 1, 2),
            ]));
    }

    private static async Task<byte[]> ScannedPdfAsync()
    {
        // Simulate a scan: render invoice, rasterize, embed image-only PDF.
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(RasterizerTests.InvoiceHtml);
        var rasterizer = new PdfRasterizer();
        RasterizedPage page = await rasterizer.RasterizePageAsync(pdf, 0,
            new PdfRasterizeOptions { Dpi = 200 });
        var service = new PdfOcrService(rasterizer, new EmptyEngine());
        return await service.CreateSearchablePdfFromImagesAsync(
            [(page.ToPng(), 200)], new PdfOcrOptions { Dpi = 200 });
    }

    private sealed class EmptyEngine : IPdfOcrEngine
    {
        public Task<PdfOcrResult> RecognizeAsync(PdfOcrImage image, PdfOcrOptions options,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new PdfOcrResult([]));
    }

    [Fact]
    public async Task SearchablePdf_FromScannedPdf_ExtractsOcrKeywords()
    {
        byte[] scanned = await ScannedPdfAsync();
        // Image-only scan has no extractable text.
        IReadOnlyList<string> before = await PdfManipulator.ExtractTextAsync(scanned);
        before[0].Should().BeNullOrWhiteSpace();

        var service = new PdfOcrService(new PdfRasterizer(), new FakeEngine());
        byte[] searchable = await service.CreateSearchablePdfAsync(scanned,
            new PdfOcrOptions { Dpi = 200 });
        IReadOnlyList<string> after = await PdfManipulator.ExtractTextAsync(searchable);
        after[0].Should().Contain("HÓA").And.Contain("ĐƠN")
            .And.Contain("Tổng").And.Contain("89.000.000");
        PdfManipulator.Inspect(searchable).PageCount.Should().Be(1);
    }

    [Fact]
    public async Task SearchablePdf_FromImages_ExtractsOcrKeywords()
    {
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(RasterizerTests.InvoiceHtml);
        RasterizedPage page = await new PdfRasterizer().RasterizePageAsync(pdf, 0,
            new PdfRasterizeOptions { Dpi = 200 });
        var service = new PdfOcrService(new PdfRasterizer(), new FakeEngine());
        byte[] searchable = await service.CreateSearchablePdfFromImagesAsync(
            [(page.ToPng(), 200)], new PdfOcrOptions { Dpi = 200 });
        IReadOnlyList<string> text = await PdfManipulator.ExtractTextAsync(searchable);
        text[0].Should().Contain("HÓA").And.Contain("cộng");
    }

    [Fact]
    public async Task OcrPdf_ReturnsWordsAndConfidence()
    {
        byte[] scanned = await ScannedPdfAsync();
        var service = new PdfOcrService(new PdfRasterizer(), new FakeEngine());
        IReadOnlyList<PdfOcrPageResult> pages = await service.OcrPdfAsync(scanned,
            new PdfOcrOptions { Dpi = 200, MinConfidence = 93 });
        pages.Should().HaveCount(1);
        pages[0].Result.Words.Should().HaveCount(3); // 96, 94, 98 kept
        pages[0].Result.Text.Should().Contain("HÓA ĐƠN");
        pages[0].Result.MeanConfidence.Should().BeGreaterThan(90);
    }

    [Fact]
    public async Task Tesseract_MissingExecutable_ThrowsTypedError()
    {
        var engine = new TesseractOcrEngine(new TesseractOcrOptions
        {
            ExecutablePath = "/nonexistent/tesseract-xyz",
        });
        (bool available, _) = await engine.IsAvailableAsync();
        available.Should().BeFalse();
        Func<Task> act = async () => await engine.RecognizeAsync(
            new PdfOcrImage([137, 80, 78, 71], 10, 10, 300), new PdfOcrOptions());
        await act.Should().ThrowAsync<TesseractNotAvailableException>();
    }

    [Fact]
    public async Task Tesseract_VietnameseSample_AccuracyAndSearchable()
    {
        var engine = new TesseractOcrEngine();
        (bool available, IReadOnlyList<string> languages) = await engine.IsAvailableAsync();
        if (!available || !languages.Contains("vie"))
        {
            // Host without tesseract/vie: verified in Docker instead; do not
            // fail CI on machines without the optional native dependency.
            return;
        }
        byte[] scanned = await ScannedPdfAsync();
        var service = new PdfOcrService(new PdfRasterizer(), engine);
        var options = new PdfOcrOptions { Dpi = 300 };
        IReadOnlyList<PdfOcrPageResult> pages = await service.OcrPdfAsync(scanned, options);
        string text = pages[0].Result.Text;
        string[] expected =
        [
            "HÓA", "ĐƠN", "GIÁ", "TRỊ", "GIA", "TĂNG", "Tổng", "cộng",
            "89.000.000", "Muonroi", "tháng", "năm",
        ];
        int found = expected.Count(keyword =>
            text.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        double recall = found / (double)expected.Length;
        recall.Should().BeGreaterThanOrEqualTo(0.75,
            $"OCR text was: {text}");
        pages[0].Result.MeanConfidence.Should().BeGreaterThan(50);

        byte[] searchable = await service.CreateSearchablePdfAsync(scanned, options);
        IReadOnlyList<string> extracted = await PdfManipulator.ExtractTextAsync(searchable);
        extracted[0].Should().Contain("89.000.000");
    }

    [Fact]
    public void DiRegistration_AddTesseractOcr_ResolvesPipeline()
    {
        var services = new ServiceCollection();
        services.AddTesseractOcr();
        using ServiceProvider provider = services.BuildServiceProvider();
        provider.GetRequiredService<IPdfOcrEngine>().Should().BeOfType<TesseractOcrEngine>();
        provider.GetRequiredService<IPdfOcrService>().Should().BeOfType<PdfOcrService>();
        provider.GetRequiredService<IPdfRasterizer>().Should().BeOfType<PdfRasterizer>();
    }
}
