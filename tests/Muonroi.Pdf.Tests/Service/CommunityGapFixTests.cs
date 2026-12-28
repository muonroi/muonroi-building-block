using Muonroi.Pdf.Abstractions.Exceptions;
using Muonroi.Pdf.Abstractions.Policy;

namespace Muonroi.Pdf.Tests.Service;

/// <summary>
/// Regression tests for the 2026-12 market-gap fixes (community):
/// per-call policy, encryption safety, image formats, DoS clamps.
/// </summary>
public sealed class CommunityGapFixTests
{
    private sealed class RejectAllPolicy : IPdfCssPolicy
    {
        public string Id => "reject-all";
        public PdfPolicyLimits Limits => new();
        public ValueTask<PolicyValidationResult> ValidateAsync(
            IPdfDocumentContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new PolicyValidationResult(
                false, [new PolicyViolation("test.reject", "rejected", PolicySeverity.Error)]));
    }

    [Fact]
    public async Task PerCallPolicy_IsHonored_InRenderAsync()
    {
        var act = async () => await MPdf.RenderToBytesAsync(
            "<html><body><p>hi</p></body></html>",
            new PdfRenderOptions { Policy = new RejectAllPolicy() });
        await act.Should().ThrowAsync<PdfPolicyException>();
    }

    [Fact]
    public async Task PerCallPolicy_IsHonored_InRenderMultiPageAsync()
    {
        using var ms = new MemoryStream();
        var act = async () => await MPdf.Create().RenderMultiPageAsync(
            ["<html><body><p>hi</p></body></html>"], ms,
            new PdfRenderOptions { Policy = new RejectAllPolicy() });
        await act.Should().ThrowAsync<PdfPolicyException>();
    }

    [Fact]
    public async Task Encryption_SamePassword_ProducesDifferentCiphertextAndFileId()
    {
        var options = new PdfRenderOptions
        {
            Encryption = new PdfEncryptionOptions
            {
                Algorithm = PdfEncryptionAlgorithm.Aes256,
                UserPassword = "secret"
            }
        };
        (byte[] a, _) = await MPdf.RenderToBytesAsync("<html><body><p>hi</p></body></html>", options);
        (byte[] b, _) = await MPdf.RenderToBytesAsync("<html><body><p>hi</p></body></html>", options);
        a.Should().NotEqual(b);
    }

    [Fact]
    public async Task Encryption_WithCompressedObjectStreams_StillReadableStructure()
    {
        (byte[] pdf, PdfRenderResult meta) = await MPdf.RenderToBytesAsync(
            "<html><body><p>hi</p></body></html>",
            new PdfRenderOptions
            {
                WriterMode = PdfWriterMode.CompressedObjectStreams,
                Encryption = new PdfEncryptionOptions { UserPassword = "secret" }
            });
        meta.PageCount.Should().Be(1);
        string ascii = Encoding.Latin1.GetString(pdf);
        ascii.Should().Contain("/Encrypt");
        // Catalog must not be packed into an object stream in encrypted files:
        // forced Buffered mode emits no /ObjStm at all.
        ascii.Should().NotContain("/ObjStm");
    }

    [Fact]
    public async Task GifImage_Renders()
    {
        const string gif = "R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7";
        (byte[] pdf, PdfRenderResult meta) = await MPdf.RenderToBytesAsync(
            $"<html><body><img src=\"data:image/gif;base64,{gif}\"></body></html>",
            new PdfRenderOptions());
        meta.PageCount.Should().Be(1);
        pdf.Length.Should().BeGreaterThan(100);
    }

    [Fact]
    public async Task HugeColspan_DoesNotAllocateGiantTable()
    {
        (byte[] pdf, PdfRenderResult meta) = await MPdf.RenderToBytesAsync(
            "<html><body><table><tr><td colspan=\"100000000\">x</td></tr></table></body></html>",
            new PdfRenderOptions());
        meta.PageCount.Should().Be(1);
        pdf.Length.Should().BeGreaterThan(100);
    }

    [Fact]
    public async Task GridHugeSpanAndNestedRepeat_CompletesBounded()
    {
        const string html = """
            <html><head><style>
            .g{display:grid;grid-template-columns:repeat(1000,repeat(1000,1fr))}
            .i{grid-column:1/span 100000000}
            </style></head><body><div class="g"><div class="i">x</div></div></body></html>
            """;
        var svc = MPdf.Create(c => c.Policy.AllowModernLayout = true);
        (byte[] pdf, PdfRenderResult meta) = await svc.RenderToBytesAsync(html, new PdfRenderOptions());
        meta.PageCount.Should().BeGreaterThanOrEqualTo(1);
        pdf.Length.Should().BeGreaterThan(100);
    }

    [Fact]
    public async Task PageBreakAfterAlways_OnContainer_ForcesNewPages()
    {
        const string html = "<html><head><style>.pb{page-break-after:always}</style></head><body>"
            + "<div class='pb'><h1>Một</h1></div><div class='pb'><h1>Hai</h1></div><h1>Ba</h1></body></html>";
        (_, PdfRenderResult meta) = await MPdf.RenderToBytesAsync(html, new PdfRenderOptions());
        meta.PageCount.Should().Be(3);
    }

    [Fact]
    public void PdfPolicyException_EmptyViolations_DoesNotMaskRejection()
    {
        var ex = new PdfPolicyException([]);
        ex.Violations.Should().BeEmpty();
        ex.Message.Should().Contain("policy validation failed");
    }

    // Grid/flex must stay block-level next to block siblings (h1/p/div).
    // Regression: NormalizeChildren omitted Flex/GridContainerBox, so a
    // heading + grid dashboard flattened into inline text.
    [Fact]
    public async Task GridAfterHeading_RendersThreeColumns()
    {
        const string html = "<html><head><style>"
            + ".grid{display:grid;grid-template-columns:1fr 1fr 1fr;gap:10px}"
            + ".card{border:1px solid #333;padding:10px}</style></head><body>"
            + "<h1>Dashboard</h1><div class='grid'>"
            + "<div class='card'>Alpha</div><div class='card'>Beta</div>"
            + "<div class='card'>Gamma</div></div></body></html>";
        var svc = MPdf.Create(c => c.Policy.AllowModernLayout = true);
        (byte[] pdf, _) = await svc.RenderToBytesAsync(html, new PdfRenderOptions());
        var xs = TextXPositions(pdf);
        xs.Should().Contain(x => x > 150, "second/third cards must start in later columns");
        xs.Should().Contain(x => x > 300, "third card must start in third column");
    }

    [Fact]
    public async Task FlexAfterHeading_SpaceBetweenReachesRightEdge()
    {
        const string html = "<html><head><style>"
            + ".row{display:flex;justify-content:space-between}</style></head><body>"
            + "<h1>Title</h1><div class='row'><span>LEFT</span><span>RIGHT</span></div>"
            + "</body></html>";
        var svc = MPdf.Create(c => c.Policy.AllowModernLayout = true);
        (byte[] pdf, _) = await svc.RenderToBytesAsync(html, new PdfRenderOptions());
        TextXPositions(pdf).Should().Contain(x => x > 400,
            "RIGHT must be pushed to the right edge by space-between");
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
