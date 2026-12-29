using Muonroi.Pdf.Abstractions.Exceptions;
using Muonroi.Pdf.Abstractions.Manipulation;
using Muonroi.Pdf.Manipulation;

namespace Muonroi.Pdf.Tests.Manipulation;

public sealed class ExistingPdfTests
{
    private static async Task<byte[]> MakePdf(string title, int pages = 1)
    {
        string body = string.Concat(Enumerable.Range(1, pages).Select(i =>
            $"<div style='page-break-after:always'><h1>{title} trang {i}</h1><p>Nội dung {title} {i}</p></div>"));
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(
            $"<html><body>{body}</body></html>", new PdfRenderOptions());
        return pdf;
    }

    [Fact]
    public async Task Inspect_MuonroiPdf_ReportsPagesAndSize()
    {
        byte[] pdf = await MakePdf("Alpha", 3);
        var info = PdfManipulator.Inspect(pdf);
        info.IsEncrypted.Should().BeFalse();
        info.PageCount.Should().Be(3);
        info.Pages[0].WidthPoints.Should().BeGreaterThan(500);
    }

    [Fact]
    public async Task Merge_TwoPdfs_PreservesOrderAndText()
    {
        byte[] a = await MakePdf("Alpha", 2);
        byte[] b = await MakePdf("Beta", 1);
        byte[] merged = await PdfManipulator.MergeAsync([a, b]);
        PdfManipulator.Inspect(merged).PageCount.Should().Be(3);
        var texts = await PdfManipulator.ExtractTextAsync(merged);
        texts[0].Should().Contain("Alpha");
        texts[2].Should().Contain("Beta");
    }

    [Fact]
    public async Task Split_Ranges_ProducesSubsets()
    {
        byte[] pdf = await MakePdf("Gamma", 4);
        var parts = await PdfManipulator.SplitAsync(pdf,
            [new PdfPageRange(1, 2), new PdfPageRange(3, 4)]);
        parts.Should().HaveCount(2);
        PdfManipulator.Inspect(parts[0]).PageCount.Should().Be(2);
        var texts = await PdfManipulator.ExtractTextAsync(parts[1]);
        texts[0].Should().Contain("trang 3");
    }

    [Fact]
    public async Task ExtractText_Vietnamese_RoundTrips()
    {
        byte[] pdf = await MakePdf("Đồng Nai");
        var texts = await PdfManipulator.ExtractTextAsync(pdf);
        texts[0].Should().Contain("Đồng Nai");
    }

    [Fact]
    public async Task Redact_RemovesTextFromExtraction()
    {
        byte[] pdf = await MakePdf("SecretData");
        var before = await PdfManipulator.ExtractTextAsync(pdf);
        before[0].Should().Contain("SecretData");
        // Cover the whole page: operator-level removal must blank the strings.
        byte[] redacted = await PdfManipulator.RedactAsync(pdf,
            [new PdfRedactionRegion(0, new PdfRect(0, 0, 2000, 2000))]);
        var after = await PdfManipulator.ExtractTextAsync(redacted);
        after[0].Should().NotContain("SecretData");
        PdfManipulator.Inspect(redacted).PageCount.Should().Be(1);
    }

    [Fact]
    public async Task Overlay_StampsPage()
    {
        byte[] pdf = await MakePdf("Base");
        byte[] stamp = await MakePdf("Stamp");
        byte[] result = await PdfManipulator.OverlayAsync(pdf, stamp,
            new PdfOverlayOptions { Scale = 0.5 });
        PdfManipulator.Inspect(result).PageCount.Should().Be(1);
        Encoding.Latin1.GetString(result).Should().Contain("/Subtype /Form");
    }

    [Fact]
    public async Task Encrypted_ThrowsTyped_InspectReports()
    {
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(
            "<html><body><p>hi</p></body></html>",
            new PdfRenderOptions
            {
                Encryption = new PdfEncryptionOptions
                {
                    Algorithm = PdfEncryptionAlgorithm.Aes256,
                    UserPassword = "secret",
                },
            });
        PdfManipulator.Inspect(pdf).IsEncrypted.Should().BeTrue();
        var act = async () => await PdfManipulator.MergeAsync([pdf]);
        await act.Should().ThrowAsync<PdfSecurityException>();
    }

    [Fact]
    public void Malformed_ThrowsTyped()
    {
        var act = () => PdfManipulator.Inspect("not a pdf"u8.ToArray());
        act.Should().Throw<PdfFormatException>();
    }

    [Fact]
    public async Task Limits_FileSize_Enforced()
    {
        byte[] pdf = await MakePdf("Alpha");
        var act = () => PdfManipulator.Inspect(pdf,
            new PdfManipulationLimits { MaxFileBytes = 10 });
        act.Should().Throw<PdfInputLimitException>();
    }

    [Theory]
    [InlineData("itext-invoice.pdf")]
    [InlineData("chromium-invoice.pdf")]
    [InlineData("questpdf-invoice.pdf")]
    public async Task ForeignPdf_InspectExtractMerge(string fixture)
    {
        var asm = typeof(ExistingPdfTests).Assembly;
        string name = asm.GetManifestResourceNames()
            .Single(n => n.EndsWith(fixture, StringComparison.Ordinal));
        using var stream = asm.GetManifestResourceStream(name)!;
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        byte[] pdf = ms.ToArray();
        PdfManipulator.Inspect(pdf).PageCount.Should().Be(1);
        var texts = await PdfManipulator.ExtractTextAsync(pdf);
        string compact = string.Concat(texts[0].Where(c => !char.IsWhiteSpace(c)));
        compact.Should().Contain("HÓAĐƠN");
        byte[] merged = await PdfManipulator.MergeAsync([pdf, pdf]);
        PdfManipulator.Inspect(merged).PageCount.Should().Be(2);
    }

    [Fact]
    public async Task Merge_OutputReopens_AndMergesAgain()
    {
        byte[] a = await MakePdf("Alpha");
        byte[] merged = await PdfManipulator.MergeAsync([a, a, a]);
        byte[] again = await PdfManipulator.MergeAsync([merged, a]);
        PdfManipulator.Inspect(again).PageCount.Should().Be(4);
    }
}
