using System.Globalization;
using System.Text.RegularExpressions;

namespace Muonroi.Pdf.Tests.Service;

/// <summary>
/// Regression guards for CSS box-model gaps found on real TCIS print templates
/// (eEir / EIR forms rendered side-by-side with wkhtmltopdf):
/// <list type="number">
///   <item>A table nested in a table cell must start at that cell's content edge, not at the
///   page margin (it overlapped the neighbouring cell).</item>
///   <item>A block's margin-left + border-left + padding-left must offset its children
///   (CSS 2.1 §8.1 box model).</item>
///   <item>An explicit <c>width</c> is the content width (CSS 2.1 §10.2, content-box): children
///   get the full width, padding is not subtracted a second time.</item>
///   <item>Padding-bottom / border-bottom are counted once in a block's height.</item>
///   <item>Plain (non-rounded) block borders are painted, each side in its own colour.</item>
///   <item><c>margin-left/right:auto</c> centres a block with an explicit width (CSS 2.1 §10.3.3).</item>
/// </list>
/// Positions are read from the inflated content stream: each probe element gets a unique
/// fill colour, so the <c>rg</c> operator identifies its rectangle (<c>re</c>) or text (<c>Tm</c>).
/// </summary>
[Collection(PdfRenderCollection.Name)]
public sealed class BoxModelLayoutTests
{
    private const string FontFace =
        "<style>@font-face{font-family:serif;src:url(test.ttf);}</style>";

    private const string Red = "1.0000 0.0000 0.0000";
    private const string Blue = "0.0000 0.0000 1.0000";
    private const string Green = "0.0000 1.0000 0.0000";
    private const float Px = 0.75f;

    private static string Doc(string bodyInner) =>
        "<html><head>" + FontFace + "</head><body>" + bodyInner + "</body></html>";

    private static async Task<string> RenderAsync(string bodyInner)
    {
        using ServiceProvider provider = PdfServiceTestHarness.BuildProvider();
        var svc = provider.GetRequiredService<IMPdfService>();
        using var ms = new MemoryStream();
        await svc.RenderAsync(Doc(bodyInner), ms,
            new PdfRenderOptions { TemplateId = PdfServiceTestHarness.TemplateId }, default);
        return InflateStreams(ms.ToArray());
    }

    /// <summary>X of the first text run painted with fill colour <paramref name="rgb"/>.</summary>
    internal static float TextX(string content, string rgb)
    {
        Match m = Regex.Match(content, Regex.Escape(rgb) + @" rg\s+1 0 0 1 ([\d.]+) ([\d.]+) Tm");
        m.Success.Should().BeTrue($"a text run filled with {rgb} must be painted");
        return float.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    /// <summary>(x, y, w, h) of the first rectangle filled with colour <paramref name="rgb"/>.</summary>
    internal static (float X, float Y, float W, float H) FillRect(string content, string rgb)
    {
        Match m = Regex.Match(content, Regex.Escape(rgb) + @" rg\s+([\d.]+) ([\d.]+) ([\d.]+) ([\d.]+) re\s+f");
        m.Success.Should().BeTrue($"a rectangle filled with {rgb} must be painted");
        float P(int g) => float.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture);
        return (P(1), P(2), P(3), P(4));
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(0.8f)] // A5 landscape at 0.8 leaves a rounding sliver beside 20% + 50% + 30% floats
    public async Task LineWithNoRoomBesideFloats_MovesBelowThem(float zoom)
    {
        // CSS 2.1 §9.5: a line box that does not fit beside the floats is shifted down until it
        // does. The negative margin pulls the text back into rows that the floats fill completely.
        using ServiceProvider provider = PdfServiceTestHarness.BuildProvider();
        var svc = provider.GetRequiredService<IMPdfService>();
        using var ms = new MemoryStream();
        await svc.RenderAsync(
            "<html><head>" + FontFace + "<style>body{margin:0}</style></head><body>" +
            "<div style=\"float:left;width:20%;height:100px\"></div>" +
            "<div style=\"float:left;width:50%;height:100px\"></div>" +
            "<div style=\"float:left;width:30%;height:100px\"></div>" +
            "<div style=\"clear:both\"></div>" +
            "<div style=\"margin-top:-19px;color:#0000ff\">MARKER</div></body></html>", ms,
            new PdfRenderOptions
            {
                TemplateId = PdfServiceTestHarness.TemplateId,
                PageSize = PdfPageSize.A5,
                Orientation = PdfOrientation.Landscape,
                Zoom = zoom,
            }, default);
        string content = InflateStreams(ms.ToArray());

        Match m = Regex.Match(content, Regex.Escape(Blue) + @" rg\s+1 0 0 1 ([\d.]+) ([\d.]+) Tm");
        m.Success.Should().BeTrue();
        float x = float.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        float baseline = float.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        // Layout coordinates are virtual: the physical page and margins divided by the zoom.
        const float a5LandscapeHeight = 419.53f, margin = 28.3465f;
        x.Should().BeApproximately(margin / zoom, 0.1f, "the line starts at the content edge, not beside the floats");
        baseline.Should().BeLessThan((a5LandscapeHeight - margin) / zoom - 100 * Px, "the line sits below the floats");
    }

    [Fact]
    public async Task NestedTable_StartsAtItsCellContentEdge()
    {
        string content = await RenderAsync(
            "<table style=\"width:400px;border-collapse:collapse\"><tr>" +
            "<td style=\"width:50%;padding:0;color:#ff0000\">L</td>" +
            "<td style=\"width:50%;padding:0\"><table style=\"width:100%;border-collapse:collapse\">" +
            "<tr><td style=\"padding:0;color:#0000ff\">N</td></tr></table></td>" +
            "</tr></table>");

        float left = TextX(content, Red);
        float nested = TextX(content, Blue);

        nested.Should().BeApproximately(left + 200 * Px, 1.5f,
            "the nested table lives in the second 200px column");
    }

    [Fact]
    public async Task BlockMarginBorderPadding_OffsetChildren()
    {
        string content = await RenderAsync(
            "<div style=\"color:#ff0000\">A</div>" +
            "<div style=\"margin-left:20px;border:2px solid #000;padding:10px\">" +
            "<div style=\"color:#0000ff\">B</div></div>");

        float outer = TextX(content, Red);
        float inner = TextX(content, Blue);

        inner.Should().BeApproximately(outer + (20 + 2 + 10) * Px, 0.1f,
            "children start at the parent's content edge: margin + border + padding");
    }

    [Fact]
    public async Task ExplicitWidth_IsContentWidth_ForChildren()
    {
        string content = await RenderAsync(
            "<div style=\"width:200px;padding:20px\">" +
            "<div style=\"background:#0000ff;height:10px\"></div></div>");

        var (_, _, w, _) = FillRect(content, Blue);

        w.Should().BeApproximately(200 * Px, 0.1f,
            "width:200px is the content width (content-box); the auto-width child fills it");
    }

    [Fact]
    public async Task PaddingBottom_IsCountedOnce()
    {
        string content = await RenderAsync(
            "<div style=\"background:#ff0000;padding-bottom:20px\">" +
            "<div style=\"height:10px\"></div></div>");

        var (_, _, _, h) = FillRect(content, Red);

        h.Should().BeApproximately((10 + 20) * Px, 0.1f,
            "border-box height = content 10px + padding-bottom 20px");
    }

    [Fact]
    public async Task BackgroundPaintsBorderBox()
    {
        string content = await RenderAsync(
            "<div style=\"background:#ff0000;width:100px;height:10px;padding:10px;border:2px solid #000\"></div>");

        var (_, _, w, h) = FillRect(content, Red);

        w.Should().BeApproximately((100 + 20 + 4) * Px, 0.1f, "background-clip defaults to border-box");
        h.Should().BeApproximately((10 + 20 + 4) * Px, 0.1f, "background-clip defaults to border-box");
    }

    [Fact]
    public async Task PlainBlockBorder_IsPainted()
    {
        string content = await RenderAsync(
            "<div style=\"border:2px solid #ff0000;height:20px\"></div>");

        content.Should().Contain(Red + " RG", "the red border must be stroked");
        content.Should().Contain("1.5000 w", "a 2px border strokes 1.5pt wide");
    }

    [Fact]
    public async Task PlainBlockBorder_PaintsOnlyDeclaredSides_InTheirColour()
    {
        string content = await RenderAsync(
            "<div style=\"border-bottom:1px solid #00ff00;height:20px\"></div>");

        content.Should().Contain(Green + " RG", "the bottom border must be stroked in green");
        int strokes = Regex.Matches(content, Regex.Escape(Green) + @" RG[\s\S]*?Q").Single().Value
            .Split(" l S").Length - 1;
        strokes.Should().Be(1, "only the bottom side is declared");
    }

    [Fact]
    public async Task MarginAuto_CentresBlockWithExplicitWidth()
    {
        string content = await RenderAsync(
            "<div style=\"background:#0000ff;width:400px;height:10px\"></div>" +
            "<div style=\"width:400px\"><div style=\"background:#ff0000;width:200px;height:10px;margin:0 auto\"></div></div>");

        var (refX, _, _, _) = FillRect(content, Blue);
        var (x, _, _, _) = FillRect(content, Red);

        x.Should().BeApproximately(refX + 100 * Px, 0.1f, "(400px - 200px) / 2 on each side");
    }

    private const string Png4x4 =
        "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAIAAAAmkwkpAAAAEElEQVR42mM4oaEBRwzEcQDRQxGBoNNuZAAAAABJRU5ErkJggg==";

    [Fact]
    public async Task AutoTable_PercentColumnsKeepTheirWidth_AutoColumnTakesTheRest()
    {
        string content = await RenderAsync(
            "<table style=\"width:400px;border-collapse:collapse\"><tr>" +
            "<td style=\"width:20%;padding:0;background:#ff0000\">A</td>" +
            "<td style=\"padding:0;background:#0000ff\">Title</td>" +
            "<td style=\"width:30%;padding:0;background:#00ff00\">B</td>" +
            "</tr></table>");

        FillRect(content, Red).W.Should().BeApproximately(80 * Px, 0.1f, "20% of 400px");
        FillRect(content, Green).W.Should().BeApproximately(120 * Px, 0.1f, "30% of 400px");
        FillRect(content, Blue).W.Should().BeApproximately(200 * Px, 0.1f, "the auto column takes the rest");
    }

    [Fact]
    public async Task AutoTable_ImageSetsColumnMinimumWidth()
    {
        string content = await RenderAsync(
            "<table style=\"width:400px;border-collapse:collapse\"><tr>" +
            "<td style=\"width:10%;padding:0;background:#ff0000\">" +
            "<img src=\"" + Png4x4 + "\" style=\"width:200px;height:10px\"/></td>" +
            "<td style=\"padding:0\">Some longer text in the other column</td>" +
            "</tr></table>");

        FillRect(content, Red).W.Should().BeGreaterThanOrEqualTo(200 * Px - 0.1f,
            "a 200px image cannot be squeezed into a 40px column");
    }

    [Fact]
    public async Task AutoTable_CellPaddingCountsTowardsColumnWidth()
    {
        // Both cells hold one unbreakable word; the padded one needs its padding on top.
        string content = await RenderAsync(
            "<table style=\"width:100px;border-collapse:collapse\"><tr>" +
            "<td style=\"padding:0 30px;background:#ff0000\">X</td>" +
            "<td style=\"padding:0;background:#0000ff\">Y</td>" +
            "</tr></table>");

        float red = FillRect(content, Red).W;
        float blue = FillRect(content, Blue).W;
        (red - blue).Should().BeGreaterThan(30 * Px,
            "60px of horizontal padding widens the first column's max-content");
    }

    [Theory]
    [InlineData("background-image:url(" + Png4x4 + ")")]
    [InlineData("background:url('" + Png4x4 + "') no-repeat")]
    public async Task BackgroundImage_DataUri_IsPainted(string declaration)
    {
        string content = await RenderAsync(
            "<div style=\"" + declaration + ";width:100px;height:50px\">X</div>");

        content.Should().MatchRegex(@"/Im\d+ Do", "the data-URI background image must be drawn");
    }

    // Inflate every FlateDecode stream and concatenate as Latin1 text. Streams that are not
    // valid zlib (raw image/font data) are not content streams and are skipped.
    internal static string InflateStreams(byte[] pdf)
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
