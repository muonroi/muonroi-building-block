using Muonroi.Pdf.Internal.Barcode;

namespace Muonroi.Pdf.Tests;

/// <summary>
/// Barcode/QR: encoder known-answer vectors (QR matrices cross-checked against an
/// independent reference encoder at fixed version/mask), HTML &lt;mr-barcode&gt; rendering
/// geometry in the content stream, policy whitelist, and typed errors for invalid values.
/// </summary>
public sealed class BarcodeTests
{
    // ---------- QR ----------

    [Fact]
    public void Qr_HelloWorld_EccM_AutoVersionAndMask_MatchesReferenceMatrix()
    {
        PdfBarcodeSymbol symbol = PdfBarcode.Encode(PdfBarcodeType.QrCode, "HELLO WORLD", PdfBarcodeEcc.M);

        symbol.QrVersion.Should().Be(1);
        symbol.QrMask.Should().Be(4);
        symbol.Width.Should().Be(21 + 8); // includes 4-module quiet zone
        StripQuietZone(symbol).Should().Equal(
            "#######.##..#.#######",
            "#.....#....#..#.....#",
            "#.###.#..#.#..#.###.#",
            "#.###.#.#..#..#.###.#",
            "#.###.#.###.#.#.###.#",
            "#.....#.#..#..#.....#",
            "#######.#.#.#.#######",
            "........#..##........",
            "#...#.######.#####..#",
            "...#....#.###....####",
            "..######..##.##.#..#.",
            "#####...##...#.......",
            "#####.#.#.#.#.##..##.",
            "........#.#.####.#.##",
            "#######.###.#.#.##.#.",
            "#.....#..#.###.##..##",
            "#.###.#.##.#.##...##.",
            "#.###.#..#..#...##.##",
            "#.###.#..###...###...",
            "#.....#....#.#.......",
            "#######.#########.#.#");
    }

    [Fact]
    public void Qr_FixedVersionAndMask_EccQ_MatchesReferenceMatrix()
    {
        BarcodeModules modules = QrCodeEncoder.Encode("HELLO WORLD", PdfBarcodeEcc.Q, version: 2, mask: 5);

        modules.QrVersion.Should().Be(2);
        modules.QrMask.Should().Be(5);
        RowsOf(modules).Should().Equal(
            "#######.####...##.#######",
            "#.....#.#..#.##.#.#.....#",
            "#.###.#...##.#.#..#.###.#",
            "#.###.#..##.....#.#.###.#",
            "#.###.#..##.#..##.#.###.#",
            "#.....#...##...#..#.....#",
            "#######.#.#.#.#.#.#######",
            ".........#..#.###........",
            ".#....#####.#...##.....##",
            ".#.##...##..##..#.####..#",
            ".##..###.#########..##.##",
            "....#....#..##....#..#.##",
            "#..#..#....###.##.#.###.#",
            "##.#...#.#.#.#..#.##.##.#",
            "#..#.##....###...#####.##",
            "#....#.#.#.#..##..##.##.#",
            "#..##.##.####.#.######...",
            "........#...##.##...###.#",
            "#######.###....##.#.#...#",
            "#.....#..#..#.#.#...#..#.",
            "#.###.#....###.########..",
            "#.###.#....#..###.#.#.#.#",
            "#.###.#...###..#..##.#..#",
            "#.....#.#..####..#.###..#",
            "#######....#.#...#..#.#.#");
    }

    [Fact]
    public void Qr_FormatAndVersionBits_MatchSpecTables()
    {
        // ISO/IEC 18004 format information (15 bits) for ECC M/Q, masks 0-7.
        int[] expectedM = [0x5412, 0x5125, 0x5E7C, 0x5B4B, 0x45F9, 0x40CE, 0x4F97, 0x4AA0];
        int[] expectedQ = [0x355F, 0x3068, 0x3F31, 0x3A06, 0x24B4, 0x2183, 0x2EDA, 0x2BED];
        for (int mask = 0; mask < 8; mask++)
        {
            QrCodeEncoder.FormatBits(PdfBarcodeEcc.M, mask).Should().Be(expectedM[mask]);
            QrCodeEncoder.FormatBits(PdfBarcodeEcc.Q, mask).Should().Be(expectedQ[mask]);
        }
        QrCodeEncoder.VersionBits(7).Should().Be(0x07C94);
        QrCodeEncoder.VersionBits(10).Should().Be(0x0A4D3);
        QrCodeEncoder.VersionBits(40).Should().Be(0x28C69);
    }

    [Fact]
    public void Qr_AutoVersion_GrowsWithPayload_AndUtf8()
    {
        PdfBarcode.Encode(PdfBarcodeType.QrCode, new string('A', 14)).QrVersion.Should().Be(1);
        PdfBarcode.Encode(PdfBarcodeType.QrCode, new string('A', 15)).QrVersion.Should().Be(2);
        // 2331 bytes is the version-40 ECC-M byte capacity.
        PdfBarcode.Encode(PdfBarcodeType.QrCode, new string('A', 2331)).QrVersion.Should().Be(40);
        // Multi-byte UTF-8 counts bytes, not characters.
        PdfBarcode.Encode(PdfBarcodeType.QrCode, "Xin chào Việt Nam").QrVersion.Should().BeGreaterThan(1);
    }

    [Fact]
    public void Qr_TooLong_ThrowsTypedError()
    {
        Action act = () => PdfBarcode.Encode(PdfBarcodeType.QrCode, new string('A', 2332));
        act.Should().Throw<PdfFormatException>().Which.RuleId.Should().Be("BARCODE-VALUE");

        Action actQ = () => PdfBarcode.Encode(PdfBarcodeType.QrCode, new string('A', 1700), PdfBarcodeEcc.Q);
        actQ.Should().Throw<PdfFormatException>().Which.RuleId.Should().Be("BARCODE-VALUE");
    }

    // ---------- Code 128 ----------

    [Theory]
    [InlineData("ABC123", new[] { 104, 33, 34, 35, 17, 18, 19, 67, 106 })]
    [InlineData("123456", new[] { 105, 12, 34, 56, 44, 106 })]
    [InlineData("AB123456CD", new[] { 104, 33, 34, 99, 12, 34, 56, 100, 35, 36, 94, 106 })]
    public void Code128_CodewordsAndChecksum(string value, int[] expected)
    {
        Code128Encoder.EncodeCodewords(value).Should().Equal(expected);
    }

    [Fact]
    public void Code128_QuietZonesAndWidth()
    {
        PdfBarcodeSymbol symbol = PdfBarcode.Encode(PdfBarcodeType.Code128, "123456");
        symbol.Height.Should().Be(1);
        // 10 quiet + (5 codewords * 11 + 13 stop) + 10 quiet.
        symbol.Width.Should().Be(88);
        symbol.Rows[0][..10].Should().Be("..........");
        symbol.Rows[0][^10..].Should().Be("..........");
        symbol.Rows[0].Trim('.').Should().Be(
            "##.#..###..#.##..###..#...#.##...###...#.##.#...##.###.##...###.#.##");
    }

    [Fact]
    public void Code128_ControlCharacter_ThrowsTypedError()
    {
        Action act = () => PdfBarcode.Encode(PdfBarcodeType.Code128, "ABCD");
        act.Should().Throw<PdfFormatException>().Which.RuleId.Should().Be("BARCODE-VALUE");
    }

    // ---------- EAN-13 / UPC-A ----------

    [Fact]
    public void Ean13_CheckDigitComputedAndPatternMatches()
    {
        PdfBarcodeSymbol symbol = PdfBarcode.Encode(PdfBarcodeType.Ean13, "590123412345");

        symbol.Value.Should().Be("5901234123457");
        symbol.Width.Should().Be(11 + 95 + 7);
        symbol.Rows[0][11..^7].Replace('#', '1').Replace('.', '0').Should().Be(
            "10100010110100111011001100100110111101001110101010110011011011001000010101110010011101000100101");
        Ean13Encoder.CheckDigit("590123412345").Should().Be(7);
        Ean13Encoder.CheckDigit("400638133393").Should().Be(1);
    }

    [Fact]
    public void UpcA_CheckDigitComputedAndPatternMatches()
    {
        PdfBarcodeSymbol symbol = PdfBarcode.Encode(PdfBarcodeType.UpcA, "03600029145");

        symbol.Value.Should().Be("036000291452");
        symbol.Width.Should().Be(9 + 95 + 9);
        symbol.Rows[0][9..^9].Replace('#', '1').Replace('.', '0').Should().Be(
            "10100011010111101010111100011010001101000110101010110110011101001100110101110010011101101100101");
    }

    [Fact]
    public void Ean13_BadChecksum_ThrowsTypedError()
    {
        Action act = () => PdfBarcode.Encode(PdfBarcodeType.Ean13, "5901234123450");
        act.Should().Throw<PdfFormatException>().Which.RuleId.Should().Be("BARCODE-CHECKSUM");

        Action actShort = () => PdfBarcode.Encode(PdfBarcodeType.Ean13, "12345");
        actShort.Should().Throw<PdfFormatException>().Which.RuleId.Should().Be("BARCODE-VALUE");

        Action actAlpha = () => PdfBarcode.Encode(PdfBarcodeType.UpcA, "0360002914A");
        actAlpha.Should().Throw<PdfFormatException>().Which.RuleId.Should().Be("BARCODE-VALUE");
    }

    // ---------- Code 39 ----------

    [Fact]
    public void Code39_PatternWithStartStopAndQuietZones()
    {
        PdfBarcodeSymbol symbol = PdfBarcode.Encode(PdfBarcodeType.Code39, "A");

        symbol.Value.Should().Be("A");
        // quiet 10 + * (12) + gap + A (12) + gap + * (12) + quiet 10
        symbol.Width.Should().Be(58);
        symbol.Rows[0].Should().Be(
            ".........." + "#..#.##.##.#" + "." + "##.#.#..#.##" + "." + "#..#.##.##.#" + "..........");
    }

    [Fact]
    public void Code39_LowercaseUpperCased_IllegalCharThrows()
    {
        PdfBarcode.Encode(PdfBarcodeType.Code39, "abc-123").Value.Should().Be("ABC-123");

        Action act = () => PdfBarcode.Encode(PdfBarcodeType.Code39, "ABC@123");
        act.Should().Throw<PdfFormatException>().Which.RuleId.Should().Be("BARCODE-VALUE");
    }

    [Fact]
    public void Encode_EmptyValue_ThrowsTypedError()
    {
        Action act = () => PdfBarcode.Encode(PdfBarcodeType.QrCode, "");
        act.Should().Throw<PdfFormatException>().Which.RuleId.Should().Be("BARCODE-VALUE");
    }

    // ---------- Public SVG API ----------

    [Fact]
    public void ToSvgString_EmitsVectorRectsAndEscapedText()
    {
        string svg = PdfBarcode.ToSvgString(PdfBarcodeType.Code128, "A<B", sizePx: 200);
        svg.Should().StartWith("<svg ");
        svg.Should().Contain("viewBox=\"0 0 ");
        svg.Should().Contain("<rect");
        svg.Should().Contain("A&lt;B");
        svg.Should().NotContain("A<B");

        string qr = PdfBarcode.ToSvgString(PdfBarcodeType.QrCode, "HELLO WORLD", sizePx: 120);
        qr.Should().Contain("width=\"120\" height=\"120\"");
        qr.Should().NotContain("<text");
    }

    // ---------- HTML rendering ----------

    [Fact]
    public async Task Render_Qr_EmitsVectorRectsWithQuietZone()
    {
        (byte[] pdf, PdfRenderResult meta) = await MPdf.RenderToBytesAsync(
            "<html><body><mr-barcode type=\"qr\" value=\"https://example.com/pay/123\" size=\"160\"></mr-barcode></body></html>");

        meta.PageCount.Should().Be(1);
        string content = DecompressAllStreams(pdf);
        // Version 3 symbol: 29 modules + 8 quiet = 37; white background then finder pattern.
        content.Should().Contain("0.0000 0.0000 37.0000 37.0000 re");
        content.Should().Contain("4.0000 4.0000 7.0000 1.0000 re");
        // Scale: 160px = 120pt over 37 modules.
        content.Should().Contain("3.2432 0 0 -3.2432");
    }

    [Fact]
    public async Task Render_Ean13_BarsQuietZoneAndHumanReadableText()
    {
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(
            "<html><body><mr-barcode type=\"ean13\" value=\"590123412345\" size=\"200\"></mr-barcode></body></html>");

        string content = DecompressAllStreams(pdf);
        content.Should().Contain("0.0000 0.0000 113.0000 37.6667 re"); // background incl. quiet zones
        content.Should().Contain("11.0000 0.0000 1.0000 37.6667 re"); // left guard bar after 11-module quiet zone
        content.Should().Contain(" Tj"); // human-readable line
    }

    [Fact]
    public async Task Render_Ean13_TextFalse_OmitsHumanReadableText()
    {
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(
            "<html><body><mr-barcode type=\"ean13\" value=\"590123412345\" size=\"200\" text=\"false\"></mr-barcode></body></html>");

        DecompressAllStreams(pdf).Should().NotContain(" Tj");
    }

    [Fact]
    public async Task Render_Code128InTableCell_AndCssWidthOverridesSize()
    {
        (byte[] pdf, PdfRenderResult meta) = await MPdf.RenderToBytesAsync(
            "<html><body><table><tr><td>Label</td>" +
            "<td><mr-barcode type=\"ean13\" value=\"590123412345\" size=\"100\" style=\"width:200px\"></mr-barcode></td>" +
            "</tr></table></body></html>");

        meta.PageCount.Should().Be(1);
        // CSS width 200px = 150pt over 113 modules wins over size=100.
        DecompressAllStreams(pdf).Should().Contain("1.3274 0 0 -1.3274");
    }

    [Fact]
    public async Task Render_SelfClosingTag_DoesNotSwallowFollowingSibling()
    {
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(
            "<html><body><mr-barcode type=\"qr\" value=\"x\" size=\"80\"/><p>after</p></body></html>");

        DecompressAllStreams(pdf).Should().Contain(" Tj");
    }

    [Fact]
    public async Task Render_InvalidBarcodeValue_ThrowsTypedErrorNotBlank()
    {
        Func<Task> act = () => MPdf.RenderToBytesAsync(
            "<html><body><mr-barcode type=\"ean13\" value=\"5901234123450\"></mr-barcode></body></html>");
        (await act.Should().ThrowAsync<PdfFormatException>())
            .Which.RuleId.Should().Be("BARCODE-CHECKSUM");
    }

    [Fact]
    public async Task Render_UnknownTypeAndBadAttributes_ThrowTypedErrors()
    {
        // Permissive policy isolates layout-time validation from the policy whitelist.
        var service = MPdf.Create(policy: new PermissivePolicy());

        Func<Task> badType = () => service.RenderToBytesAsync(
            "<html><body><mr-barcode type=\"pdf417\" value=\"x\"></mr-barcode></body></html>", new PdfRenderOptions());
        (await badType.Should().ThrowAsync<PdfFormatException>())
            .Which.RuleId.Should().Be("BARCODE-TYPE");

        Func<Task> badEcc = () => service.RenderToBytesAsync(
            "<html><body><mr-barcode type=\"qr\" value=\"x\" ecc=\"h\"></mr-barcode></body></html>", new PdfRenderOptions());
        (await badEcc.Should().ThrowAsync<PdfFormatException>())
            .Which.RuleId.Should().Be("BARCODE-ATTRIBUTE");

        Func<Task> missingValue = () => service.RenderToBytesAsync(
            "<html><body><mr-barcode type=\"qr\"></mr-barcode></body></html>", new PdfRenderOptions());
        (await missingValue.Should().ThrowAsync<PdfFormatException>())
            .Which.RuleId.Should().Be("BARCODE-VALUE");
    }

    // ---------- Policy whitelist ----------

    [Theory]
    [InlineData("qr", "https://example.com")]
    [InlineData("code128", "ABC123")]
    [InlineData("ean13", "590123412345")]
    [InlineData("upca", "03600029145")]
    [InlineData("code39", "ABC-123")]
    public async Task Policy_BothPoliciesAllowMrBarcode(string type, string value)
    {
        string html = $"<html><body><mr-barcode type=\"{type}\" value=\"{value}\" size=\"120\" ecc=\"m\" text=\"true\"></mr-barcode></body></html>";
        IPdfDocumentContext context = await ParseAsync(html);

        (await new DefaultStrictPolicy().ValidateAsync(context)).Accepted.Should().BeTrue();
        (await new LegacyPrintPolicy().ValidateAsync(context)).Accepted.Should().BeTrue();
    }

    [Fact]
    public async Task Policy_StillRejectsScript_AndBarcodeAttributeAbuse()
    {
        IPdfDocumentContext script = await ParseAsync(
            "<html><body><script>alert(1)</script><mr-barcode type=\"qr\" value=\"x\"></mr-barcode></body></html>");
        PolicyValidationResult scriptResult = await new DefaultStrictPolicy().ValidateAsync(script);
        scriptResult.Accepted.Should().BeFalse();
        scriptResult.Violations.Should().Contain(v => v.RuleId == "forbidden.script-element");

        IPdfDocumentContext onerror = await ParseAsync(
            "<html><body><mr-barcode type=\"qr\" value=\"x\" onerror=\"alert(1)\"></mr-barcode></body></html>");
        PolicyValidationResult onerrorResult = await new LegacyPrintPolicy().ValidateAsync(onerror);
        onerrorResult.Accepted.Should().BeFalse();
        onerrorResult.Violations.Should().Contain(v => v.RuleId == "forbidden.mr-barcode.attribute");

        IPdfDocumentContext badType = await ParseAsync(
            "<html><body><mr-barcode type=\"pdf417\" value=\"x\"></mr-barcode></body></html>");
        (await new DefaultStrictPolicy().ValidateAsync(badType)).Violations
            .Should().Contain(v => v.RuleId == "invalid.mr-barcode.type");

        IPdfDocumentContext oversize = await ParseAsync(
            $"<html><body><mr-barcode type=\"code128\" value=\"{new string('A', 201)}\"></mr-barcode></body></html>");
        (await new LegacyPrintPolicy().ValidateAsync(oversize)).Violations
            .Should().Contain(v => v.RuleId == "invalid.mr-barcode.value");
    }

    // ---------- Box builder ----------

    [Fact]
    public void BoxBuilder_ProducesSvgSymbolPlusCenteredTextLine()
    {
        var node = new FakeStyledNode("mr-barcode", attributes: new Dictionary<string, string>
        {
            ["type"] = "ean13",
            ["value"] = "590123412345",
            ["size"] = "200",
        });

        BlockBox wrapper = BarcodeBoxBuilder.Build(node);

        wrapper.Width.Should().Be(150f); // 200px in points
        wrapper.TextAlign.Should().Be("center");
        wrapper.Children.Should().HaveCount(2);
        var svg = wrapper.Children[0].Should().BeOfType<SvgBox>().Subject;
        svg.ViewBoxWidth.Should().Be(113f);
        svg.Primitives[0].Should().BeOfType<SvgRectPrimitive>(); // white background / quiet zone
        svg.AltText.Should().Contain("5901234123457");
        var text = wrapper.Children[1].Should().BeOfType<InlineBox>().Subject;
        text.Text.Should().Be("5901234123457"); // check digit included
    }

    // ---------- helpers ----------

    private sealed class PermissivePolicy : IPdfCssPolicy
    {
        public string Id => "test-permissive";
        public PdfPolicyLimits Limits => PdfPolicyLimits.Strict;
        public ValueTask<PolicyValidationResult> ValidateAsync(
            IPdfDocumentContext documentContext, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(PolicyValidationResult.Ok);
    }

    private static async Task<IPdfDocumentContext> ParseAsync(string html)
    {
        var parser = new AngleSharpHtmlParser();
        IParsedDocument parsed = await parser.ParseAsync(html).ConfigureAwait(false);
        var cascade = new AngleSharpCascadeEngine();
        IStyledDocument doc = await cascade.CascadeAsync(parsed, null).ConfigureAwait(false);
        return (IPdfDocumentContext)doc;
    }

    private static string[] StripQuietZone(PdfBarcodeSymbol symbol)
        => symbol.Rows.Skip(4).SkipLast(4).Select(r => r[4..^4]).ToArray();

    private static string[] RowsOf(BarcodeModules modules)
    {
        var rows = new string[modules.Height - 8];
        for (int y = 0; y < rows.Length; y++)
        {
            var sb = new StringBuilder();
            for (int x = 4; x < modules.Width - 4; x++)
                sb.Append(modules.IsDark(x, y + 4) ? '#' : '.');
            rows[y] = sb.ToString();
        }
        return rows;
    }

    private static string DecompressAllStreams(byte[] pdf)
    {
        var sb = new StringBuilder();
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
                // Non-zlib stream (font/image); skip.
            }
            pos = dataStart + endIdx + endStream.Length;
        }
        return sb.ToString();
    }
}
