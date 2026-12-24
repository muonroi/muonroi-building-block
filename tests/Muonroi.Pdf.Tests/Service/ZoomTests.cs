using System.Globalization;
using System.Text.RegularExpressions;

namespace Muonroi.Pdf.Tests.Service;

/// <summary>
/// <see cref="PdfRenderOptions.Zoom"/>: the document is laid out on a virtual page of
/// (page size / zoom) and painted back onto the real page with a uniform scale — the model
/// wkhtmltopdf uses (its output stream carries a <c>0.800223 0 0 0.800223 cm</c> page scale,
/// so 1 CSS px = 0.6pt instead of 0.75pt). Physical page size and margins stay unchanged.
/// </summary>
[Collection(PdfRenderCollection.Name)]
public sealed class ZoomTests
{
    private const string FontFace =
        "<style>@font-face{font-family:serif;src:url(test.ttf);}</style>";
    private const string Blue = "0.0000 0.0000 1.0000";
    private const float A4Width = 595.28f;
    private const float MarginPt = 28.3465f; // 10 mm

    private static async Task<(string Content, string Raw)> RenderAsync(string bodyInner, float zoom)
    {
        using ServiceProvider provider = PdfServiceTestHarness.BuildProvider();
        var svc = provider.GetRequiredService<IMPdfService>();
        using var ms = new MemoryStream();
        await svc.RenderAsync(
            "<html><head>" + FontFace + "</head><body>" + bodyInner + "</body></html>", ms,
            new PdfRenderOptions { TemplateId = PdfServiceTestHarness.TemplateId, Zoom = zoom }, default);
        byte[] pdf = ms.ToArray();
        return (InflateStreams(pdf), Encoding.Latin1.GetString(pdf));
    }

    private static float[] Floats(Match m, int count) =>
        Enumerable.Range(1, count).Select(g => float.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture)).ToArray();

    [Fact]
    public async Task Zoom_ScalesContent_KeepsMediaBox()
    {
        var (content, raw) = await RenderAsync("<p>Hello</p>", 0.8f);

        raw.Should().Contain("/MediaBox [0 0 595.28 841.89]", "the physical page size does not change");
        content.Should().Contain("0.8000 0 0 0.8000 0 0 cm", "the page content is scaled by the zoom");
    }

    [Fact]
    public async Task Zoom_WidensTheVirtualContentArea_ByOneOverZoom()
    {
        var (content, _) = await RenderAsync("<div style=\"background:#0000ff;height:10px\"></div>", 0.8f);

        Match m = Regex.Match(content, Regex.Escape(Blue) + @" rg\s+([\d.]+) ([\d.]+) ([\d.]+) ([\d.]+) re");
        m.Success.Should().BeTrue();
        float[] r = Floats(m, 4);
        // Virtual space: page 595.28/0.8 wide, margins 28.35/0.8, body margin 8px = 6pt each side.
        float expectedVirtualWidth = (A4Width - 2 * MarginPt) / 0.8f - 2 * 6f;
        r[2].Should().BeApproximately(expectedVirtualWidth, 0.05f);
        (r[0] * 0.8f).Should().BeApproximately(MarginPt + 6f * 0.8f, 0.05f,
            "the 10 mm physical margin is preserved, the 8px body margin shrinks with the zoom");
    }

    [Fact]
    public async Task Zoom_ScalesLinkAnnotationRects()
    {
        var (content, raw) = await RenderAsync("<p><a href=\"https://example.com\">link</a></p>", 0.8f);

        Match tm = Regex.Match(content, @"1 0 0 1 ([\d.]+) ([\d.]+) Tm");
        Match rect = Regex.Match(raw, @"/Subtype /Link /Rect \[([\d.]+) ([\d.]+) ([\d.]+) ([\d.]+)\]");
        tm.Success.Should().BeTrue();
        rect.Success.Should().BeTrue();
        float textX = Floats(tm, 1)[0];
        Floats(rect, 1)[0].Should().BeApproximately(textX * 0.8f, 0.05f,
            "the annotation sits on the scaled text, in physical page space");
    }

    [Fact]
    public async Task Zoom_One_EmitsNoPageScale()
    {
        var (content, _) = await RenderAsync("<p>Hello</p>", 1f);

        content.Should().NotContain(" 0 0 cm\n", "zoom 1 keeps the historical, unscaled stream");
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-1f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(10.5f)]
    public async Task Zoom_OutOfRange_IsRejected(float zoom)
    {
        Func<Task> act = () => RenderAsync("<p>x</p>", zoom);

        (await act.Should().ThrowAsync<PdfFormatException>()).Which.RuleId.Should().Be("OPT-ZOOM-RANGE");
    }

    // Inflate every FlateDecode stream and concatenate as Latin1 text. Streams that are not
    // valid zlib (raw image/font data) are not content streams and are skipped.
    private static string InflateStreams(byte[] pdf)
    {
        var outText = new StringBuilder();
        string ascii = Encoding.Latin1.GetString(pdf);
        int idx = 0;
        while (true)
        {
            int s = ascii.IndexOf("stream", idx, StringComparison.Ordinal);
            if (s < 0) break;
            int dataStart = s + "stream".Length;
            if (dataStart < pdf.Length && pdf[dataStart] == '\r') dataStart++;
            if (dataStart < pdf.Length && pdf[dataStart] == '\n') dataStart++;
            int e = ascii.IndexOf("endstream", dataStart, StringComparison.Ordinal);
            if (e < 0) break;
            int len = e - dataStart;
            if (len > 0)
            {
                try
                {
                    using var ms = new MemoryStream(pdf, dataStart, len);
                    using var z = new ZLibStream(ms, CompressionMode.Decompress);
                    using var dst = new MemoryStream();
                    z.CopyTo(dst);
                    outText.Append(Encoding.Latin1.GetString(dst.ToArray()));
                }
                catch (InvalidDataException)
                {
                    // Not a zlib stream (raw image/font bytes) — not a content stream we assert on.
                }
            }
            idx = e + "endstream".Length;
        }
        return outText.ToString();
    }
}
