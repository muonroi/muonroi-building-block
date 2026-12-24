namespace Muonroi.Pdf.Tests.Writer;

/// <summary>
/// Wave 4 tests: BorderRadius rounded paths, Opacity/rgba ExtGState (/ca /CA),
/// PNG /SMask real alpha transparency, repeating &lt;thead&gt; across pages, and inline &lt;svg&gt; vector rendering.
/// </summary>
public sealed class VisualTableSvgTests
{
    private static string DecompressAllStreams(byte[] pdf)
    {
        var sb = new StringBuilder();
        sb.Append(Encoding.Latin1.GetString(pdf));
        ReadOnlySpan<byte> startLf = "stream\n"u8;
        ReadOnlySpan<byte> endStream = "\nendstream"u8;
        int pos = 0;
        while (pos < pdf.Length)
        {
            int idx = pdf.AsSpan(pos).IndexOf(startLf);
            if (idx < 0) break;
            int dataStart = pos + idx + startLf.Length;
            int endIdx = pdf.AsSpan(dataStart).IndexOf(endStream);
            if (endIdx < 0) break;
            try
            {
                using var ms = new MemoryStream(pdf, dataStart, endIdx);
                using var z = new ZLibStream(ms, CompressionMode.Decompress);
                using var outMs = new MemoryStream();
                z.CopyTo(outMs);
                sb.AppendLine(Encoding.Latin1.GetString(outMs.ToArray()));
            }
            catch
            {
                // Non-zlib stream (e.g. raw image or binary font); skip.
            }
            pos = dataStart + endIdx + endStream.Length;
        }
        return sb.ToString();
    }

    [Fact]
    public async Task BorderRadius_EmitsCubicBezierRoundedPath()
    {
        const string html =
            "<html><body><div style='width:120px;height:60px;background-color:#336699;border:2px solid #000;border-radius:12px;'>Card</div></body></html>";

        (byte[] pdf, PdfRenderResult meta) = await MPdf.RenderToBytesAsync(html);

        meta.PageCount.Should().Be(1);
        string content = DecompressAllStreams(pdf);
        // Rounded rect emits cubic Bezier 'c' operators instead of plain 're'.
        content.Should().Contain(" c\n");
    }

    [Fact]
    public async Task OpacityAndRgbaAlpha_EmitsExtGStateWithCaAndCA()
    {
        const string html =
            "<html><body>" +
            "<div style='width:100px;height:40px;background-color:#ff0000;opacity:0.5;'>Half</div>" +
            "<div style='width:100px;height:40px;background-color:rgba(0, 128, 255, 0.25);'>Quarter</div>" +
            "</body></html>";

        (byte[] pdf, PdfRenderResult meta) = await MPdf.RenderToBytesAsync(html);

        meta.PageCount.Should().Be(1);
        string content = DecompressAllStreams(pdf);
        content.Should().Contain("/ExtGState <<");
        content.Should().Contain("/ca 0.500 /CA 0.500");
        content.Should().Contain("/ca 0.250 /CA 0.250");
        content.Should().Contain("/GS0 gs");
    }

    [Fact]
    public async Task PngWithTransparency_EmitsRealSMaskXObject()
    {
        // Build a 1x1 RGBA PNG with alpha=128 (semi-transparent red).
        byte[] png = Build1x1RgbaPng(r: 255, g: 0, b: 0, a: 128);
        string b64 = Convert.ToBase64String(png);
        string html = $"<html><body><img src='data:image/png;base64,{b64}' width='40' height='40' /></body></html>";

        (byte[] pdf, PdfRenderResult meta) = await MPdf.RenderToBytesAsync(html);

        meta.PageCount.Should().Be(1);
        string raw = Encoding.Latin1.GetString(pdf);
        raw.Should().Contain("/SMask ");
        raw.Should().Contain("/ColorSpace /DeviceGray");
    }

    [Fact]
    public async Task MultiPageTableWithThead_RepeatsHeaderOnContinuationPages()
    {
        var sb = new StringBuilder();
        sb.Append("<html><head><style>table{width:100%;} th,td{padding:8px;border:1px solid #333;}</style></head><body><table>");
        sb.Append("<thead><tr><th>COL_HEADER_ALPHA</th><th>COL_HEADER_BETA</th></tr></thead><tbody>");
        for (int i = 1; i <= 50; i++)
            sb.Append($"<tr><td>Row {i}</td><td>Value {i}</td></tr>");
        sb.Append("</tbody></table></body></html>");

        (byte[] pdf, PdfRenderResult meta) = await MPdf.RenderToBytesAsync(sb.ToString());

        meta.PageCount.Should().BeGreaterThanOrEqualTo(2, because: "50 padded table rows must span multiple pages");

        // Verify the header row appears on page 2 as well (check count of header cell strokes/elements across pages).
        string raw = Encoding.Latin1.GetString(pdf);
        int pageCountMarker = System.Text.RegularExpressions.Regex.Matches(raw, @"/Type /Page\b").Count;
        pageCountMarker.Should().Be(meta.PageCount);

        // Extract content stream per page: page 1 and page 2 should both contain at least as many BT text draws for the repeated header.
        var pageStreams = ExtractFlateTextStreams(pdf);
        pageStreams.Count.Should().BeGreaterThanOrEqualTo(2);
        // Header glyphs emitted on page 0 must also be emitted on page 1 (same hex glyph run for COL_HEADER_ALPHA).
        string p0 = pageStreams[0];
        string p1 = pageStreams[1];
        // Both page 0 and page 1 should have the top-row border line drawn near the top margin.
        p0.Should().Contain(" RG\n");
        p1.Should().Contain(" RG\n");
        // Verify the first <...> Tj glyph sequence on page 0 (COL_HEADER_ALPHA) reappears on page 1!
        var firstHexMatch = System.Text.RegularExpressions.Regex.Match(p0, @"<([0-9A-F]{8,})> Tj");
        firstHexMatch.Success.Should().BeTrue();
        p1.Should().Contain(firstHexMatch.Value, because: "<thead> text glyph run must repeat at top of page 2");
    }

    [Fact]
    public async Task InlineSvg_EmitsNativeVectorPathOperators()
    {
        const string html = """
            <html><body>
              <svg width="200" height="100" viewBox="0 0 200 100">
                <rect x="5" y="5" width="80" height="40" rx="6" fill="#008080" stroke="#000" stroke-width="2" />
                <circle cx="140" cy="50" r="30" fill="#ff6600" />
                <line x1="10" y1="80" x2="190" y2="80" stroke="#333" stroke-width="1.5" />
                <path d="M 10 90 L 50 90 Q 75 60 100 90 Z" fill="#336699" />
              </svg>
            </body></html>
            """;

        (byte[] pdf, PdfRenderResult meta) = await MPdf.RenderToBytesAsync(html);

        meta.PageCount.Should().Be(1);
        string content = DecompressAllStreams(pdf);
        // Verify vector SVG transform (Y-flip negative sy), cubic curves (rounded rect + circle + Q elevation), fill+stroke B, and stroke S.
        content.Should().Contain(" cm\n");
        content.Should().Contain(" c\n");
        content.Should().Contain("\nB\n");
        content.Should().Contain("\nS\n");
    }

    private static List<string> ExtractFlateTextStreams(byte[] pdf)
    {
        var list = new List<string>();
        ReadOnlySpan<byte> startLf = "stream\n"u8;
        ReadOnlySpan<byte> endStream = "\nendstream"u8;
        int pos = 0;
        while (pos < pdf.Length)
        {
            int idx = pdf.AsSpan(pos).IndexOf(startLf);
            if (idx < 0) break;
            int dataStart = pos + idx + startLf.Length;
            int endIdx = pdf.AsSpan(dataStart).IndexOf(endStream);
            if (endIdx < 0) break;
            try
            {
                using var ms = new MemoryStream(pdf, dataStart, endIdx);
                using var z = new ZLibStream(ms, CompressionMode.Decompress);
                using var outMs = new MemoryStream();
                z.CopyTo(outMs);
                string text = Encoding.Latin1.GetString(outMs.ToArray());
                if (text.Contains("BT\n") && text.Contains("Tj"))
                    list.Add(text);
            }
            catch
            {
                // Skip binary streams.
            }
            pos = dataStart + endIdx + endStream.Length;
        }
        return list;
    }

    private static byte[] Build1x1RgbaPng(byte r, byte g, byte b, byte a)
    {
        byte[] sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        byte[] ihdr = [0, 0, 0, 1, 0, 0, 0, 1, 8, 6, 0, 0, 0];
        byte[] rawRow = [0, r, g, b, a];
        byte[] idat;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                z.Write(rawRow, 0, rawRow.Length);
            idat = ms.ToArray();
        }
        var buf = new List<byte>();
        buf.AddRange(sig);
        AppendChunk(buf, "IHDR", ihdr);
        AppendChunk(buf, "IDAT", idat);
        AppendChunk(buf, "IEND", []);
        return buf.ToArray();
    }

    private static void AppendChunk(List<byte> dest, string type, byte[] data)
    {
        byte[] len = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        dest.AddRange(len);
        dest.AddRange(typeBytes);
        dest.AddRange(data);

        uint crc = 0xFFFFFFFF;
        foreach (byte bt in typeBytes.Concat(data))
        {
            crc ^= bt;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
        }
        byte[] crcBytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc ^ 0xFFFFFFFF);
        dest.AddRange(crcBytes);
    }
}
