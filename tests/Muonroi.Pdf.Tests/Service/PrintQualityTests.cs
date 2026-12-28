using System.Globalization;
using static Muonroi.Pdf.Tests.Service.BoxModelLayoutTests;

namespace Muonroi.Pdf.Tests.Service;

[Collection(PdfRenderCollection.Name)]
public sealed class PrintQualityTests
{
    private static async Task<(string Content, PdfRenderResult Result, string Pdf)> Print(
        string body, PdfRenderOptions options, int fragments = 1)
    {
        using var provider = PdfServiceTestHarness.BuildProvider();
        var service = provider.GetRequiredService<IMPdfService>();
        using var stream = new MemoryStream();
        string html = $"<html><body style='margin:0'>{body}</body></html>";
        var meta = fragments == 1
            ? await service.RenderAsync(html, stream, options)
            : await service.RenderMultiPageAsync(Enumerable.Repeat(html, fragments).ToArray(), stream, options);
        byte[] bytes = stream.ToArray();
        return (InflateStreams(bytes), meta, Encoding.Latin1.GetString(bytes));
    }

    private static float[] TextStarts(string content, string color) =>
        Regex.Matches(content, Regex.Escape(color) + @" rg\s+1 0 0 1 ([\d.]+) [\d.]+ Tm")
            .Select(m => float.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RightAlignedCounter_UsesPrintedWidthAcrossDigitBoundary(bool merged)
    {
        var options = new PdfRenderOptions
        {
            Footer = new PdfHeaderFooter(RightHtml:
                "<div style='color:#ff0000;text-align:right'>counter(page)/counter(pages)</div>")
        };
        string body = merged ? "X" : "X" + string.Concat(Enumerable.Repeat("<div style='page-break-before:always'>X</div>", 9));
        var (content, result, _) = await Print(body, options, merged ? 10 : 1);
        result.PageCount.Should().Be(10);
        var starts = TextStarts(content, "1.0000 0.0000 0.0000");
        starts.Should().HaveCount(10);
        var (literal, _, _) = await Print("X", options with
        {
            Footer = new PdfHeaderFooter(RightHtml: "<div style='color:#ff0000;text-align:right'>9/10</div>")
        });
        starts[8].Should().BeApproximately(TextStarts(literal, "1.0000 0.0000 0.0000").Single(), 0.05f);
        starts[9].Should().BeLessThan(starts[8]);
    }

    [Theory]
    [InlineData(PdfOrientation.Portrait)]
    [InlineData(PdfOrientation.Landscape)]
    public async Task Watermark_RepeatsWithoutConsumingRowSpace(PdfOrientation orientation)
    {
        string rows = string.Concat(Enumerable.Range(1, 105)
            .Select(i => $"<tr><td style='height:22px'>ROW{i:D3}</td></tr>"));
        string html = $"<table><thead><tr><th>HEADER</th></tr></thead><tbody>{rows}</tbody></table>" +
            "<div style='page-break-inside:avoid'><div>Signed</div><div>Reviewer</div></div>";
        var options = new PdfRenderOptions { Orientation = orientation, PageSize = PdfPageSize.A5 };
        var (_, baseline, _) = await Print(html, options);
        var (content, result, pdf) = await Print(html, options with
        {
            Watermark = new PdfWatermark("DRAFT", Color: "#ff0000"),
            Footer = new PdfHeaderFooter(RightHtml: "counter(page)/counter(pages)", HeightMm: 8)
        });
        result.PageCount.Should().BeGreaterThan(1).And.Be(baseline.PageCount);
        Regex.Matches(content, "1.0000 0.0000 0.0000 rg").Count.Should().Be(result.PageCount);
        var words = DecodeWords(content, pdf).ToArray();
        words.Count(w => w == "DRAFT").Should().Be(result.PageCount);
        words.Count(w => w == "HEADER").Should().Be(result.PageCount);
        words.Where(w => w.StartsWith("ROW", StringComparison.Ordinal))
            .Should().Equal(Enumerable.Range(1, 105).Select(i => $"ROW{i:D3}"));
        words.Where(w => w.Contains('/')).Should().Equal(Enumerable.Range(1, result.PageCount)
            .Select(i => $"{i}/{result.PageCount}"));
        words.Where(w => w is "Signed" or "Reviewer").Should().Equal("Signed", "Reviewer");
        Array.LastIndexOf(words, "DRAFT").Should().BeLessThan(Array.IndexOf(words, "Signed"));
    }

    // Font resources and CMaps are emitted in the same order by the writer.
    private static IEnumerable<string> DecodeWords(string content, string pdf)
    {
        var maps = Regex.Matches(pdf, @"(?s)begincmap(.*?)endcmap").Select(cmap =>
            Regex.Matches(cmap.Value, @"(?m)^<([0-9A-F]{4})> <([0-9A-F]{4})>\r?$")
                .Where(m => m.Groups[1].Value != "0000")
                .ToDictionary(m => m.Groups[1].Value, m => (char)Convert.ToInt32(m.Groups[2].Value, 16))).ToArray();
        int current = 0;
        foreach (Match text in Regex.Matches(content, @"/F(\d+) [\d.]+ Tf|<([0-9A-F]+)> Tj"))
        {
            if (text.Groups[1].Success)
            {
                current = int.Parse(text.Groups[1].Value, CultureInfo.InvariantCulture);
                continue;
            }
            var map = maps[current];
            string hex = text.Groups[2].Value;
            var word = new StringBuilder();
            for (int i = 0; i < hex.Length; i += 4)
                word.Append(map[hex.Substring(i, 4)]);
            yield return word.ToString();
        }
    }

    [Fact]
    public async Task NativeStyles_EmbedVariantsAndRetainFallback()
    {
        var options = new PdfRenderOptions { PreferNativeFontStyles = true };
        var (content, _, pdf) = await Print("<p style='font-family:Arial'>Plain <b>Đậm</b> <i>Italic</i> <b><i>Both</i></b></p>", options);
        Regex.Matches(pdf, @"/FontFile2 \d+ 0 R").Count.Should().Be(4);
        content.Should().NotContain("2 Tr").And.NotContain("1 0 0.2 1");
        var (fallback, _, _) = await Print("<style>@font-face{font-family:Custom;src:url(test.ttf)}</style>" +
            "<p style='font-family:Custom;font-weight:bold'>Text</p>", options);
        fallback.Should().Contain("2 Tr");
    }

    private sealed class VariantResolver : IFontResolver
    {
        public List<FontWeight> Weights { get; } = [];

        public ValueTask<ReadOnlyMemory<byte>?> ResolveAsync(FontRequest request, CancellationToken cancellationToken = default)
        {
            Weights.Add(request.Weight);
            Muonroi.Pdf.Internal.Font.BundledFonts.TryGetFallback("Arial", request.Weight, request.Style,
                out var bytes, out _).Should().BeTrue();
            return new(bytes);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task NativeStyles_PerCallResolverSelectsDeclaredFaces(int fragments)
    {
        var resolver = new VariantResolver();
        var options = new PdfRenderOptions
        {
            FontResolver = resolver, PreferNativeFontStyles = true, EnablePrintDiagnostics = true
        };
        const string html = "<style>@font-face{font-family:Custom;src:url(regular.ttf)}" +
            "@font-face{font-family:Custom;src:url(bold.ttf);font-weight:bold}</style>" +
            "<div style='font-family:Custom;font-size:8pt'>Normal <b>\u0110\u1eadm</b></div>";
        var (content, result, pdf) = await Print(html, options, fragments);
        resolver.Weights.Should().Contain(FontWeight.Normal).And.Contain(FontWeight.Bold);
        result.Diagnostics.Should().BeEmpty();
        Regex.Matches(pdf, @"/FontFile2 \d+ 0 R").Count.Should().Be(2);
        content.Should().NotContain("2 Tr");
        DecodeWords(content, pdf).Should().Equal(Enumerable.Range(0, fragments).SelectMany(_ => new[] { "Normal", "\u0110\u1eadm" }));
    }

    [Fact]
    public async Task Diagnostics_IdentifyGeometryAndMissingGlyphWithoutText()
    {
        var options = new PdfRenderOptions { EnablePrintDiagnostics = true };
        const string html = "<div style='position:relative;width:100px;height:40px'>" +
            "<div style='position:absolute;top:0;left:0'>PrivateName</div>" +
            "<div style='position:absolute;top:0;left:0'>Secret</div></div>" +
            "<div style='margin-left:900px'>OffPage</div><p>Absent\u0378</p>";
        var (_, result, _) = await Print(html, options, 2);
        foreach (string rule in new[] { "print.text-overlap", "print.page-overflow" })
        {
            result.Diagnostics.Should().Contain(d => d.RuleId == rule && d.Message.Contains("Page 2", StringComparison.Ordinal));
        }
        // Missing glyphs are always-on and deduped across fragments as font.missing-glyph
        // (U+0378 once per fragment, counted twice), not per-element print.missing-glyph.
        result.Diagnostics.Should().ContainSingle(d => d.RuleId == "font.missing-glyph" &&
            d.Message.Contains("U+0378", StringComparison.Ordinal) &&
            d.Message.Contains("2 occurrences", StringComparison.Ordinal));
        result.Diagnostics.Should().NotContain(d => d.RuleId == "print.missing-glyph");
        result.Diagnostics.Should().OnlyContain(d => d.Severity == PolicySeverity.Warning &&
            !d.Message.Contains("PrivateName") && !d.Message.Contains("Secret"));
        var (_, clean, _) = await Print("<p>Valid Vietnamese: Phiếu đăng ký</p>", options with {Watermark = new PdfWatermark("DRAFT")});
        clean.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task LogoAndFullWidthFooter_RepeatOnMergedPages()
    {
        const string logo = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAIAAAAmkwkpAAAAEElEQVR42mM4oaEBRwzEcQDRQxGBoNNuZAAAAABJRU5ErkJggg==";
        var options = new PdfRenderOptions
        {
            ImageWatermark = new PdfImageWatermark(logo, 25.4f, 0.25f),
            Footer = new PdfHeaderFooter
            {
                FullWidthHtml = "<div style='text-align:right;color:#ff0000'>counter(page)/counter(pages)</div>"
            },
            EnablePrintDiagnostics = true
        };
        var (content, result, pdf) = await Print("Body", options, 3);
        result.Diagnostics.Should().BeEmpty();
        Regex.Matches(content, @"/Im\d+ Do").Count.Should().Be(3);
        Regex.Matches(content, @"72\.0000 0 0 72\.0000").Count.Should().Be(3);
        Regex.Matches(content, @"/GS\w+ gs", RegexOptions.IgnoreCase).Count.Should().Be(3);
        TextStarts(content, "1.0000 0.0000 0.0000").Should().OnlyContain(x => x > 500);
        DecodeWords(content, pdf).Where(w => w.Contains('/')).Should().Equal("1/3", "2/3", "3/3");
    }

    [Fact]
    public async Task MissingImage_WarnsOnlyWhenRequested()
    {
        const string html = "<img src='unresolved-private.png' style='height:20px;width:20px'>";
        var (_, silent, _) = await Print(html, new PdfRenderOptions());
        silent.Diagnostics.Should().BeEmpty();
        var (_, result, _) = await Print(html, new PdfRenderOptions { EnablePrintDiagnostics = true });
        result.Diagnostics.Should().ContainSingle(d => d.RuleId == "print.missing-image");
        result.Diagnostics.Should().OnlyContain(d => !d.Message.Contains("unresolved-private"));
    }

    [Fact]
    public async Task GroupHeadersAndRowSpans_RetainOrderedValuesAcrossPages()
    {
        string rows = string.Concat(Enumerable.Range(1, 84).Select(i =>
            "<tr>" + (i % 2 == 1 ? $"<td rowspan='2'>PAIR{i:D3}</td>" : "") +
            $"<td style='height:25px'>ITEM{i:D3}</td></tr>"));
        string html = "<table style='width:100%;table-layout:fixed'><thead><tr><th>Group</th><th>Index</th></tr></thead>" +
            "<tbody><tr data-mr-row='group' data-mr-repeat-group='1' data-mr-level='0'><td colspan='2'>REGION</td></tr>" +
            rows + "</tbody></table>";
        var (content, result, pdf) = await Print(html, new PdfRenderOptions { PageSize = PdfPageSize.A5 });
        var words = DecodeWords(content, pdf).ToArray();
        result.PageCount.Should().BeGreaterThan(1);
        words.Count(w => w == "REGION").Should().Be(result.PageCount);
        words.Where(w => w.StartsWith("ITEM", StringComparison.Ordinal)).Should()
            .Equal(Enumerable.Range(1, 84).Select(i => $"ITEM{i:D3}"));
        words.Where(w => w.StartsWith("PAIR", StringComparison.Ordinal)).Should()
            .Equal(Enumerable.Range(1, 42).Select(i => $"PAIR{2 * i - 1:D3}"));
    }

    [Fact]
    public async Task LongUnbrokenValue_WrapsAcrossPagesWithoutTruncation()
    {
        string value = string.Concat(Enumerable.Repeat("ABCDEFGHIJK0123456789", 140));
        var (content, result, pdf) = await Print($"<div style='width:120px;word-break:break-word'>{value}</div>",
            new PdfRenderOptions { PageSize = PdfPageSize.A5, EnablePrintDiagnostics = true });
        result.PageCount.Should().BeGreaterThan(1);
        string.Concat(DecodeWords(content, pdf)).Should().Be(value);
        result.Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task InvalidBandAndMark_FailBeforeWriting()
    {
        Func<Task> mixed = () => Print("X", new PdfRenderOptions
        {
            Footer = new PdfHeaderFooter(LeftHtml: "left") { FullWidthHtml = "all" }
        });
        (await mixed.Should().ThrowAsync<PdfFormatException>()).Which.RuleId.Should().Be("BAND-COLUMNS");
        Func<Task> invalid = () => Print("X", new PdfRenderOptions {Watermark = new PdfWatermark("X", -1)});
        (await invalid.Should().ThrowAsync<PdfFormatException>()).Which.RuleId.Should().Be("WATERMARK-FORMAT");
    }
}
