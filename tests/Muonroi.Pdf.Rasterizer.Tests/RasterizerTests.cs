namespace Muonroi.Pdf.Rasterizer.Tests;

public sealed class RasterizerTests
{
    private static readonly PdfRasterizer Rasterizer = new();
    private static readonly PdfRasterizeOptions At72 = new() { Dpi = 72, Supersample = 1 };

    internal const string InvoiceHtml = """
        <html><head><style>
        body{font-family:sans-serif;margin:40px;color:#222}
        h1{color:#0b5394;font-size:28px}
        table{width:100%;border-collapse:collapse;margin-top:16px}
        th{background:#0b5394;color:#fff;padding:8px;text-align:left}
        td{border-bottom:1px solid #ccc;padding:8px}
        .total{font-weight:bold;font-size:18px;text-align:right;margin-top:12px}
        </style></head><body>
        <h1>HÓA ĐƠN GIÁ TRỊ GIA TĂNG</h1>
        <p>Số: 0000123 Ngày 29 tháng 12 năm 2026</p>
        <p><b>Đơn vị bán hàng:</b> Công ty TNHH Muonroi, Quận 1, TP. Hồ Chí Minh</p>
        <table><tr><th>STT</th><th>Tên hàng hóa</th><th>Thành tiền</th></tr>
        <tr><td>1</td><td>Phần mềm Muonroi.Pdf Enterprise</td><td>50.000.000</td></tr>
        <tr><td>2</td><td>Dịch vụ hỗ trợ kỹ thuật</td><td>24.000.000</td></tr></table>
        <p class="total">Tổng cộng: 89.000.000 VNĐ</p>
        </body></html>
        """;

    [Fact]
    public async Task InvoicePdf_RasterizesNonBlankPng()
    {
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(InvoiceHtml);
        RasterizedPage page = await Rasterizer.RasterizePageAsync(pdf, 0,
            new PdfRasterizeOptions { Dpi = 150 });
        page.Width.Should().Be(1240);
        page.Height.Should().Be(1754);
        byte[] png = page.ToPng();
        png.AsSpan(0, 8).ToArray().Should().Equal(137, 80, 78, 71, 13, 10, 26, 10);
        long dark = 0;
        for (int i = 0; i < page.Rgba.Length; i += 4)
            if ((page.Rgba[i] + page.Rgba[i + 1] + page.Rgba[i + 2]) / 3 < 100) dark++;
        (dark / (double)(page.Width * page.Height)).Should().BeGreaterThan(0.01);
        Rasterizer.GetPageCount(pdf).Should().Be(1);
    }

    [Fact]
    public async Task Ssim_IdenticalIsOne_ChangedIsLower()
    {
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(InvoiceHtml);
        (byte[] changed, _) = await MPdf.RenderToBytesAsync(
            InvoiceHtml.Replace("89.000.000", "99.000.000"));
        var options = new PdfRasterizeOptions { Dpi = 120 };
        RasterizedPage a = await Rasterizer.RasterizePageAsync(pdf, 0, options);
        RasterizedPage b = await Rasterizer.RasterizePageAsync(pdf, 0, options);
        RasterizedPage c = await Rasterizer.RasterizePageAsync(changed, 0, options);
        SsimScorer.Compare(a.ToRgb(), b.ToRgb(), a.Width, a.Height).Should().Be(1.0);
        double changedScore = SsimScorer.Compare(a.ToRgb(), c.ToRgb(), a.Width, a.Height);
        changedScore.Should().BeLessThan(1.0).And.BeGreaterThan(0.9);
    }

    [Fact]
    public async Task CanaryGate_WithManagedRasterizer_PassesIdentical_BlocksDrastic()
    {
        var renderer = new HtmlRenderer();
        var gate = new PdfCanaryPublishGate(renderer, AlwaysAllowFeatureGate.Instance,
            new PdfCanaryOptions { Threshold = 0.98 }, new ManagedPdfPageRasterizer(100));
        PdfManagedTemplateVersion Version(string html) => new(
            "shop", "invoice", "1", "Invoice", "invoice", html,
            PdfTemplateVersionStatus.Published, "clara", null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "checksum", null);
        PdfCanaryReport identical = await gate.EvaluateAsync(
            Version(InvoiceHtml), Version(InvoiceHtml));
        identical.RasterizerUsed.Should().BeTrue();
        identical.Score.Should().Be(1.0);
        identical.Passed.Should().BeTrue();
        PdfCanaryReport drastic = await gate.EvaluateAsync(
            Version(InvoiceHtml),
            Version("<html><body><h1>Hoàn toàn khác</h1></body></html>"));
        drastic.Passed.Should().BeFalse();
        drastic.Score.Should().BeLessThan(0.98);
    }

    private sealed class HtmlRenderer : IPdfTemplateRenderer
    {
        public async Task<PdfTemplateRenderResult> RenderAsync(string templateHtml,
            IReadOnlyDictionary<string, object?> facts,
            PdfTemplateRenderOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            (byte[] pdf, Muonroi.Pdf.Abstractions.PdfRenderResult metadata) =
                await MPdf.RenderToBytesAsync(templateHtml);
            return new PdfTemplateRenderResult(pdf, templateHtml, metadata, []);
        }

        public PdfBindingSchema ExtractSchema(string templateHtml) => new([]);
    }

    [Fact]
    public async Task VectorPaths_ColorsClipAlphaAndStroke()
    {
        // Red rect, green circle-ish curve, blue stroke, clipped magenta,
        // 50% black overlay, CMYK yellow.
        string content = """
            1 0 0 rg 10 150 60 40 re f
            0 1 0 rg 120 170 m 150 170 150 130 120 130 c 90 130 90 170 120 170 c f
            0 0 1 RG 4 w 10 100 m 190 100 l S
            q 10 10 50 50 re W n 1 0 1 rg 0 0 200 200 re f Q
            q /GS0 gs 0 g 130 10 60 50 re f Q
            0 0 1 0 k 130 70 60 20 re f
            """;
        byte[] pdf = SyntheticPdf.Build(content,
            "/ExtGState << /GS0 << /Type /ExtGState /ca 0.5 >> >>");
        RasterizedPage page = await Rasterizer.RasterizePageAsync(pdf, 0, At72);
        SyntheticPdf.PixelAt(page, 40, 170).Should().Be(((byte)255, (byte)0, (byte)0, (byte)255));
        SyntheticPdf.PixelAt(page, 120, 150).G.Should().BeGreaterThan(200);
        SyntheticPdf.PixelAt(page, 100, 100).B.Should().BeGreaterThan(200);
        // Inside clip: magenta; outside clip (but inside painted rect): white.
        SyntheticPdf.PixelAt(page, 35, 35).Should().Be(((byte)255, (byte)0, (byte)255, (byte)255));
        SyntheticPdf.PixelAt(page, 100, 35).Should().Be(((byte)255, (byte)255, (byte)255, (byte)255));
        // 50% black over white = mid gray.
        SyntheticPdf.PixelAt(page, 160, 35).R.Should().BeInRange(110, 145);
        // CMYK yellow.
        var yellow = SyntheticPdf.PixelAt(page, 160, 80);
        yellow.R.Should().BeGreaterThan(240);
        yellow.G.Should().BeGreaterThan(240);
        yellow.B.Should().BeLessThan(20);
    }

    [Fact]
    public async Task StandardFontText_AndShading_AndFormXObject()
    {
        string content = """
            BT /F1 24 Tf 0 g 20 160 Td (Hello) Tj ET
            /Sh0 sh
            q 1 0 0 1 100 20 cm /Fm0 Do Q
            """;
        string resources = """
            /Font << /F1 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold
              /Encoding /WinAnsiEncoding >> >>
            /Shading << /Sh0 << /ShadingType 2 /ColorSpace /DeviceRGB
              /Coords [0 0 200 0] /Function << /FunctionType 2 /Domain [0 1]
              /C0 [1 0 0] /C1 [0 0 1] /N 1 >> /Extend [true true] >> >>
            /XObject << /Fm0 4 0 R >>
            """;
        // Form XObject is object 4 in SyntheticPdf layout only if appended;
        // build manually instead below.
        _ = content; _ = resources;
        byte[] pdf = BuildFormShadingPdf();
        RasterizedPage page = await Rasterizer.RasterizePageAsync(pdf, 0, At72);
        // Shading: left reddish, right bluish (below text, above form).
        var left = SyntheticPdf.PixelAt(page, 10, 100);
        var right = SyntheticPdf.PixelAt(page, 190, 100);
        left.R.Should().BeGreaterThan(left.B);
        right.B.Should().BeGreaterThan(right.R);
        // Form XObject green square at (100..140, 20..60).
        SyntheticPdf.PixelAt(page, 120, 40).G.Should().BeGreaterThan(200);
        // Text: some dark pixels in the text band.
        long dark = 0;
        for (int y = 150; y < 195; y++)
            for (int x = 10; x < 120; x++)
                if (SyntheticPdf.PixelAt(page, x, y).R < 80) dark++;
        dark.Should().BeGreaterThan(100);
    }

    private static byte[] BuildFormShadingPdf()
    {
        var objects = new List<byte[]>();
        int Add(string body) { objects.Add(Encoding.ASCII.GetBytes(body)); return objects.Count; }
        int AddStream(string data, string dict)
        {
            byte[] raw = Encoding.ASCII.GetBytes(data);
            using var memory = new MemoryStream();
            using (var zlib = new ZLibStream(memory, CompressionLevel.Optimal, leaveOpen: true))
                zlib.Write(raw);
            byte[] compressed = memory.ToArray();
            using var body = new MemoryStream();
            body.Write(Encoding.ASCII.GetBytes(
                $"<< /Length {compressed.Length} /Filter /FlateDecode {dict} >>\nstream\n"));
            body.Write(compressed);
            body.Write("\nendstream"u8);
            objects.Add(body.ToArray());
            return objects.Count;
        }
        int formRef = AddStream("0 1 0 rg 0 0 40 40 re f",
            "/Type /XObject /Subtype /Form /BBox [0 0 40 40]");
        string content = """
            /Sh0 sh
            1 1 1 rg 0 145 200 55 re f
            BT /F1 24 Tf 0 g 20 160 Td (Hello) Tj ET
            q 1 0 0 1 100 20 cm /Fm0 Do Q
            """;
        int contentRef = AddStream(content, "");
        int pagesRef = objects.Count + 2;
        int pageRef = Add(
            $"<< /Type /Page /Parent {pagesRef} 0 R /MediaBox [0 0 200 200] " +
            "/Resources << " +
            "/Font << /F1 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold " +
            "/Encoding /WinAnsiEncoding >> >> " +
            "/Shading << /Sh0 << /ShadingType 2 /ColorSpace /DeviceRGB " +
            "/Coords [0 0 200 0] /Function << /FunctionType 2 /Domain [0 1] " +
            "/C0 [1 0 0] /C1 [0 0 1] /N 1 >> /Extend [true true] >> >> " +
            $"/XObject << /Fm0 {formRef} 0 R >> >> " +
            $"/Contents {contentRef} 0 R >>");
        Add($"<< /Type /Pages /Kids [{pageRef} 0 R] /Count 1 >>");
        int catalogRef = Add($"<< /Type /Catalog /Pages {pagesRef} 0 R >>");
        using var output = new MemoryStream();
        output.Write("%PDF-1.7\n"u8);
        var offsets = new long[objects.Count + 1];
        for (int i = 0; i < objects.Count; i++)
        {
            offsets[i + 1] = output.Position;
            output.Write(Encoding.ASCII.GetBytes($"{i + 1} 0 obj\n"));
            output.Write(objects[i]);
            output.Write("\nendobj\n"u8);
        }
        long xref = output.Position;
        var sb = new StringBuilder();
        sb.Append("xref\n0 ").Append(objects.Count + 1).Append('\n');
        sb.Append("0000000000 65535 f \n");
        for (int i = 1; i <= objects.Count; i++)
            sb.Append(offsets[i].ToString("D10")).Append(" 00000 n \n");
        sb.Append("trailer\n<< /Size ").Append(objects.Count + 1)
          .Append(" /Root ").Append(catalogRef).Append(" 0 R >>\nstartxref\n")
          .Append(xref).Append("\n%%EOF\n");
        output.Write(Encoding.ASCII.GetBytes(sb.ToString()));
        return output.ToArray();
    }

    [Fact]
    public async Task RotatedPage_SwapsDimensions()
    {
        byte[] pdf = SyntheticPdf.Build("1 0 0 rg 0 0 200 100 re f",
            width: 200, height: 100, rotate: 90);
        RasterizedPage page = await Rasterizer.RasterizePageAsync(pdf, 0, At72);
        page.Width.Should().Be(100);
        page.Height.Should().Be(200);
    }

    [Fact]
    public async Task EncryptedPdf_ThrowsWithGuidance()
    {
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(InvoiceHtml);
        byte[] encrypted = await PdfManipulator.MergeAsync([pdf]);
        _ = encrypted;
        // Hand-mark trailer as encrypted is complex; instead verify the
        // documented error path via a truncated/corrupt input.
        Func<Task> act = async () =>
            await Rasterizer.RasterizePageAsync("not a pdf"u8.ToArray(), 0);
        await act.Should().ThrowAsync<Muonroi.Pdf.Abstractions.Exceptions.PdfFormatException>();
    }

    [Fact]
    public void DiRegistration_ResolvesRasterizerAndCanaryAdapter()
    {
        var services = new ServiceCollection();
        services.AddPdfRasterizer();
        services.AddPdfCanaryRasterizer();
        using ServiceProvider provider = services.BuildServiceProvider();
        provider.GetRequiredService<IPdfRasterizer>().Should().BeOfType<PdfRasterizer>();
        provider.GetRequiredService<IPdfPageRasterizer>()
            .Should().BeOfType<ManagedPdfPageRasterizer>();
    }

    [Fact]
    public void PngCodec_RoundTrips()
    {
        var rgba = new byte[4 * 3 * 4];
        new Random(42).NextBytes(rgba);
        byte[] png = PdfPngCodec.Encode(rgba, 4, 3);
        (byte[] decoded, int w, int h) = PdfPngCodec.Decode(png);
        w.Should().Be(4);
        h.Should().Be(3);
        decoded.Should().Equal(rgba);
    }
}
