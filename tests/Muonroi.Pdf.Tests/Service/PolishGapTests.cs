using Muonroi.Pdf.Abstractions.Policy;

namespace Muonroi.Pdf.Tests.Service;

/// <summary>
/// Polish-gap regressions: grid/flex item content-box inset, dir=rtl
/// alignment, and previously dead render options (RenderTimeout,
/// DefaultEncoding, CorrelationId).
/// </summary>
public sealed class PolishGapTests
{
    private const string DashboardHtml =
        "<html><head><style>"
        + ".grid{display:grid;grid-template-columns:1fr 1fr 1fr;gap:10px}"
        + ".card{border:1px solid #333;padding:10px}"
        + ".row{display:flex;justify-content:space-between}</style></head><body>"
        + "<h1>Dashboard</h1><div class='grid'>"
        + "<div class='card'><div class='row'><span>Doanh thu</span><b>10 ty</b></div></div>"
        + "<div class='card'>Don hang</div><div class='card'>Khach moi</div>"
        + "</div></body></html>";

    [Fact]
    public async Task GridDashboard_StretchesFullWidth_AndCardContentInsetByPadding()
    {
        var svc = MPdf.Create(c => c.Policy.AllowModernLayout = true);
        (byte[] pdf, _) = await svc.RenderToBytesAsync(DashboardHtml, new PdfRenderOptions());
        var xs = TextXPositions(pdf);
        // Third card text starts in the third column of a full-width grid
        // (A4 content width ~527pt starting at ~34pt margin).
        xs.Should().Contain(x => x > 380, "grid must stretch to containing block width");
        // Card content is inset by border+padding (10px = 7.5pt): no text
        // sits exactly on the page margin / card border edge.
        xs.Should().Contain(x => x > 40 && x < 46,
            "card text must be inset by border+padding, not touch the border");
        // Flex row inside first card: right item ends inside the card,
        // before the second column starts (~212pt).
        xs.Should().NotContain(x => x > 185 && x < 205,
            "space-between right item must not overflow the card padding box");
    }

    [Fact]
    public async Task DirRtl_AlignsRightByDefault()
    {
        const string html = "<html><body>"
            + "<p dir='rtl'>مرحبا بالعالم</p>"
            + "<p>left aligned</p></body></html>";
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(html, new PdfRenderOptions());
        var xs = TextXPositions(pdf);
        xs.Should().Contain(x => x > 300, "rtl paragraph must align to the right margin");
        xs.Should().Contain(x => x < 60, "ltr paragraph stays left");
    }

    [Fact]
    public async Task DirRtl_AuthorTextAlignWins()
    {
        const string html = "<html><body>"
            + "<p dir='rtl' style='text-align:left'>مرحبا بالعالم</p></body></html>";
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(html, new PdfRenderOptions());
        TextXPositions(pdf).Max().Should().BeLessThan(300,
            "explicit text-align:left overrides dir=rtl default");
    }

    private sealed class TinyTimeoutPolicy : IPdfCssPolicy
    {
        public string Id => "tiny-timeout";
        public PdfPolicyLimits Limits => new() { RenderTimeout = TimeSpan.FromMilliseconds(1) };
        public ValueTask<PolicyValidationResult> ValidateAsync(
            IPdfDocumentContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new PolicyValidationResult(true, []));
    }

    [Fact]
    public async Task PolicyRenderTimeout_IsEnforced()
    {
        string rows = string.Concat(Enumerable.Range(0, 3000)
            .Select(i => $"<tr><td>row {i}</td><td>value {i}</td></tr>"));
        string html = $"<html><body><table>{rows}</table></body></html>";
        var act = async () => await MPdf.RenderToBytesAsync(html,
            new PdfRenderOptions { Policy = new TinyTimeoutPolicy() });
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task UnknownDefaultEncoding_Throws()
    {
        var act = async () => await MPdf.RenderToBytesAsync(
            "<html><body><p>hi</p></body></html>",
            new PdfRenderOptions { DefaultEncoding = "not-a-real-encoding" });
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task CorrelationId_AndEncoding_Accepted()
    {
        (byte[] pdf, PdfRenderResult meta) = await MPdf.RenderToBytesAsync(
            "<html><body><p>hi</p></body></html>",
            new PdfRenderOptions { CorrelationId = "corr-123", DefaultEncoding = "utf-8" });
        meta.PageCount.Should().Be(1);
        pdf.Length.Should().BeGreaterThan(100);
    }

    private static List<double> TextXPositions(byte[] pdf)
    {
        string content = DecompressedContent(pdf);
        var xs = new List<double>();
        foreach (System.Text.RegularExpressions.Match m in
                 System.Text.RegularExpressions.Regex.Matches(
                     content, @"1 0 0 1 ([\d.]+) [\d.]+ Tm"))
            xs.Add(double.Parse(m.Groups[1].Value,
                System.Globalization.CultureInfo.InvariantCulture));
        return xs;
    }

    private static string DecompressedContent(byte[] pdf)
    {
        var sb = new System.Text.StringBuilder();
        string raw = System.Text.Encoding.Latin1.GetString(pdf);
        int idx = 0;
        while (true)
        {
            int start = raw.IndexOf("stream\n", idx, StringComparison.Ordinal);
            if (start < 0) break;
            start += "stream\n".Length;
            int end = raw.IndexOf("\nendstream", start, StringComparison.Ordinal);
            if (end < 0) break;
            byte[] chunk = System.Text.Encoding.Latin1.GetBytes(raw[start..end]);
            try
            {
                using var input = new MemoryStream(chunk);
                using var zlib = new System.IO.Compression.ZLibStream(
                    input, System.IO.Compression.CompressionMode.Decompress);
                using var reader = new StreamReader(zlib, System.Text.Encoding.Latin1);
                sb.Append(reader.ReadToEnd());
            }
            catch (InvalidDataException) { /* not a flate stream */ }
            idx = end + 1;
        }
        return sb.ToString();
    }
}
