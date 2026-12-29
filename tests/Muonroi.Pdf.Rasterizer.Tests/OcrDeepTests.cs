namespace Muonroi.Pdf.Rasterizer.Tests;

/// <summary>OCR deep (1.1.0): preprocessing, confidence gating, PSM/language
/// pass-through, layout and table extraction.</summary>
public sealed class OcrDeepTests
{
    // ---------- synthetic image helpers ----------

    private static byte[] WhiteRgba(int width, int height)
    {
        var rgba = new byte[width * height * 4];
        Array.Fill(rgba, (byte)255);
        return rgba;
    }

    private static void FillRect(byte[] rgba, int width, int x, int y, int w, int h,
        byte value = 0)
    {
        for (int row = Math.Max(0, y); row < y + h; row++)
            for (int col = Math.Max(0, x); col < x + w; col++)
            {
                int i = (row * width + col) * 4;
                rgba[i] = rgba[i + 1] = rgba[i + 2] = value;
                rgba[i + 3] = 255;
            }
    }

    /// <summary>Text-like horizontal bars, optionally skewed by slope.</summary>
    private static byte[] BarsRgba(int width, int height, double skewDegrees = 0)
    {
        byte[] rgba = WhiteRgba(width, height);
        double slope = Math.Tan(skewDegrees * Math.PI / 180);
        for (int line = 0; 40 + line * 36 + 12 < height; line++)
        {
            int baseY = 40 + line * 36;
            for (int x = 60; x < width - 60; x++)
            {
                if (x % 90 > 70) continue; // word gaps
                int y = baseY + (int)Math.Round((x - width / 2.0) * slope);
                FillRect(rgba, width, x, y, 1, 12);
            }
        }
        return rgba;
    }

    // ---------- preprocessing ----------

    [Fact]
    public void Deskew_EstimatesThreeDegreeSkew()
    {
        byte[] rgba = BarsRgba(900, 520, skewDegrees: 3);
        byte[] gray = PdfOcrPreprocessor.ToGrayscale(rgba, 900, 520);
        double skew = PdfOcrPreprocessor.EstimateSkewAngleDegrees(gray, 900, 520);
        skew.Should().BeApproximately(3, 0.4);

        PdfOcrPreprocessedImage processed = PdfOcrPreprocessor.Process(
            rgba, 900, 520, 300, new PdfOcrPreprocessingOptions
            {
                Denoise = false, ContrastStretch = false, AutoCrop = false,
                Upscale = false, Binarization = PdfOcrBinarizationMode.None,
            });
        processed.DeskewAngleDegrees.Should().BeApproximately(3, 0.4);
        // After correction the residual skew is near zero.
        byte[] corrected = PdfOcrPreprocessor.ToGrayscale(
            processed.Rgba, processed.Width, processed.Height);
        PdfOcrPreprocessor.EstimateSkewAngleDegrees(corrected, 900, 520)
            .Should().BeApproximately(0, 0.4);
    }

    [Fact]
    public void Deskew_StraightPage_LeftAlone()
    {
        PdfOcrPreprocessedImage processed = PdfOcrPreprocessor.Process(
            BarsRgba(900, 520), 900, 520, 300, new PdfOcrPreprocessingOptions());
        Math.Abs(processed.DeskewAngleDegrees).Should().BeLessThan(0.5);
    }

    [Fact]
    public void Denoise_MedianRemovesSaltAndPepper()
    {
        byte[] rgba = WhiteRgba(200, 200);
        var random = new Random(42);
        for (int i = 0; i < 4000; i++)
            FillRect(rgba, 200, random.Next(200), random.Next(200), 1, 1);
        PdfOcrPreprocessedImage processed = PdfOcrPreprocessor.Process(
            rgba, 200, 200, 300, new PdfOcrPreprocessingOptions
            {
                Deskew = false, ContrastStretch = false, AutoCrop = false,
                Upscale = false, Binarization = PdfOcrBinarizationMode.Otsu,
            });
        int dark = 0;
        for (int i = 0; i < processed.Rgba.Length; i += 4)
            if (processed.Rgba[i] < 128) dark++;
        dark.Should().BeLessThan(200); // 4000 specks -> near-clean
    }

    [Fact]
    public void Binarize_SauvolaAndOtsu_ProduceBinaryImage()
    {
        byte[] rgba = BarsRgba(600, 400);
        // Wash out: gray text (150) on light-gray background (210).
        for (int i = 0; i < rgba.Length; i += 4)
        {
            byte value = rgba[i] == 0 ? (byte)150 : (byte)210;
            rgba[i] = rgba[i + 1] = rgba[i + 2] = value;
        }
        foreach (PdfOcrBinarizationMode mode in new[]
                 { PdfOcrBinarizationMode.Otsu, PdfOcrBinarizationMode.Sauvola })
        {
            PdfOcrPreprocessedImage processed = PdfOcrPreprocessor.Process(
                rgba, 600, 400, 300, new PdfOcrPreprocessingOptions
                {
                    Deskew = false, Denoise = false, AutoCrop = false,
                    Upscale = false, Binarization = mode,
                });
            var values = new HashSet<byte>();
            int dark = 0;
            for (int i = 0; i < processed.Rgba.Length; i += 4)
            {
                values.Add(processed.Rgba[i]);
                if (processed.Rgba[i] == 0) dark++;
            }
            values.Should().BeSubsetOf(new byte[] { 0, 255 });
            dark.Should().BeGreaterThan(1000); // text survived
        }
    }

    [Fact]
    public void ContrastStretch_AndAutoCrop_AndUpscale()
    {
        // Content in the middle, wide white border, low contrast.
        byte[] rgba = WhiteRgba(800, 600);
        for (int i = 0; i < rgba.Length; i += 4)
            rgba[i] = rgba[i + 1] = rgba[i + 2] = 215;
        FillRect(rgba, 800, 250, 200, 300, 20, 160);
        FillRect(rgba, 800, 250, 260, 300, 20, 160);
        FillRect(rgba, 800, 250, 320, 300, 20, 160);

        PdfOcrPreprocessedImage processed = PdfOcrPreprocessor.Process(
            rgba, 800, 600, 150, new PdfOcrPreprocessingOptions
            {
                Deskew = false, Denoise = false,
                Binarization = PdfOcrBinarizationMode.None,
            });
        processed.Scale.Should().Be(2); // 150 DPI < 250 -> 2x upscale
        processed.Dpi.Should().Be(300);
        processed.ContentBox.X.Should().BeInRange(200, 250);
        processed.ContentBox.Width.Should().BeLessThan(400);
        processed.Width.Should().Be(processed.ContentBox.Width * 2);
        // Contrast: darkest pixel now near black, background near white.
        byte min = 255, max = 0;
        for (int i = 0; i < processed.Rgba.Length; i += 4)
        {
            min = Math.Min(min, processed.Rgba[i]);
            max = Math.Max(max, processed.Rgba[i]);
        }
        min.Should().BeLessThan(40);
        max.Should().BeGreaterThan(240);
    }

    [Fact]
    public void Upscale_SkippedAt300Dpi_AndWhenDisabled()
    {
        byte[] rgba = BarsRgba(600, 400);
        PdfOcrPreprocessor.Process(rgba, 600, 400, 300,
            new PdfOcrPreprocessingOptions()).Scale.Should().Be(1);
        PdfOcrPreprocessedImage raw = PdfOcrPreprocessor.Process(
            rgba, 600, 400, 150, PdfOcrPreprocessingOptions.None);
        raw.Rgba.Should().BeSameAs(rgba);
        raw.MapBoxToOriginal(new PdfOcrBox(10, 20, 30, 40))
            .Should().Be(new PdfOcrBox(10, 20, 30, 40));
    }

    [Fact]
    public void MapBoxToOriginal_InvertsCropAndUpscale()
    {
        byte[] rgba = WhiteRgba(800, 600);
        FillRect(rgba, 800, 250, 200, 300, 20);
        FillRect(rgba, 800, 250, 300, 300, 20);
        PdfOcrPreprocessedImage processed = PdfOcrPreprocessor.Process(
            rgba, 800, 600, 150, new PdfOcrPreprocessingOptions
            {
                Deskew = false, Denoise = false, ContrastStretch = false,
                Binarization = PdfOcrBinarizationMode.None,
            });
        // A word covering the first bar in processed coords maps back to it.
        int x = (250 - processed.ContentBox.X) * 2;
        int y = (200 - processed.ContentBox.Y) * 2;
        PdfOcrBox mapped = processed.MapBoxToOriginal(new PdfOcrBox(x, y, 600, 40));
        ((double)mapped.X).Should().BeApproximately(250, 2);
        ((double)mapped.Y).Should().BeApproximately(200, 2);
        ((double)mapped.Width).Should().BeApproximately(300, 3);
        ((double)mapped.Height).Should().BeApproximately(20, 3);
    }

    // ---------- options: languages / PSM / confidence ----------

    [Fact]
    public void LanguageCodes_VieEngPlusPassThrough()
    {
        new PdfOcrOptions().ResolveLanguageCodes().Should().Equal("vie", "eng");
        new PdfOcrOptions
        {
            AdditionalLanguageCodes = ["fra", "chi_sim", "vie"],
        }.ResolveLanguageCodes().Should().Equal("vie", "eng", "fra", "chi_sim");
        new PdfOcrOptions
        {
            Languages = PdfOcrLanguages.None,
            AdditionalLanguageCodes = ["jpn"],
        }.ResolveLanguageCodes().Should().Equal("jpn");
        new PdfOcrOptions { Languages = PdfOcrLanguages.None }
            .ResolveLanguageCodes().Should().Equal("eng");
        Func<IReadOnlyList<string>> act = () => new PdfOcrOptions
        {
            AdditionalLanguageCodes = ["vie; rm -rf"],
        }.ResolveLanguageCodes();
        act.Should().Throw<ArgumentException>();
    }

    private sealed class CapturingEngine : IPdfOcrEngine
    {
        public PdfOcrImage? LastImage;
        public PdfOcrOptions? LastOptions;

        public Task<PdfOcrResult> RecognizeAsync(PdfOcrImage image,
            PdfOcrOptions options, CancellationToken cancellationToken = default)
        {
            LastImage = image;
            LastOptions = options;
            return Task.FromResult(new PdfOcrResult([
                new PdfOcrWord("HÓA", new PdfOcrBox(10, 10, 80, 30), 96),
                new PdfOcrWord("mờ", new PdfOcrBox(110, 10, 50, 30), 42),
                new PdfOcrWord("rác", new PdfOcrBox(180, 10, 50, 30), 12),
            ]));
        }
    }

    private static async Task<(PdfOcrResult Result, CapturingEngine Engine)>
        RunServiceAsync(PdfOcrOptions options)
    {
        var engine = new CapturingEngine();
        var service = new PdfOcrService(new PdfRasterizer(), engine);
        byte[] png = PdfPngCodec.Encode(BarsRgba(600, 400), 600, 400);
        byte[] searchable = await service.CreateSearchablePdfFromImagesAsync(
            [(png, 150)], options);
        searchable.Should().NotBeEmpty();
        // Re-run recognition path directly for the result object.
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(RasterizerTests.InvoiceHtml);
        IReadOnlyList<PdfOcrPageResult> pages = await service.OcrPdfAsync(pdf, options);
        return (pages[0].Result, engine);
    }

    [Fact]
    public async Task Confidence_FlagMode_KeepsAndFlags()
    {
        (PdfOcrResult result, _) = await RunServiceAsync(new PdfOcrOptions
        {
            ConfidenceMode = PdfOcrConfidenceMode.Flag,
            LowConfidenceThreshold = 60,
            Preprocessing = PdfOcrPreprocessingOptions.None,
        });
        result.Words.Should().HaveCount(3);
        result.LowConfidenceWords.Select(w => w.Text).Should().Equal("mờ", "rác");
        result.Words[0].IsLowConfidence.Should().BeFalse();
    }

    [Fact]
    public async Task Confidence_DropMode_DropsBelowMin_AndFlagsRest()
    {
        (PdfOcrResult result, _) = await RunServiceAsync(new PdfOcrOptions
        {
            MinConfidence = 30,
            LowConfidenceThreshold = 60,
            Preprocessing = PdfOcrPreprocessingOptions.None,
        });
        result.Words.Select(w => w.Text).Should().Equal("HÓA", "mờ");
        result.Words[1].IsLowConfidence.Should().BeTrue();
    }

    [Fact]
    public async Task Confidence_KeepMode_RawOutput()
    {
        (PdfOcrResult result, _) = await RunServiceAsync(new PdfOcrOptions
        {
            ConfidenceMode = PdfOcrConfidenceMode.Keep,
            MinConfidence = 90,
            Preprocessing = PdfOcrPreprocessingOptions.None,
        });
        result.Words.Should().HaveCount(3);
        result.LowConfidenceWords.Should().BeEmpty();
    }

    [Fact]
    public async Task PsmAndPreprocessing_ReachEngine()
    {
        (_, CapturingEngine engine) = await RunServiceAsync(new PdfOcrOptions
        {
            PageSegmentationMode = PdfOcrPageSegmentationMode.UniformBlock,
            Dpi = 150,
        });
        engine.LastOptions!.PageSegmentationMode
            .Should().Be(PdfOcrPageSegmentationMode.UniformBlock);
        // 150 DPI page was upscaled 2x before recognition.
        engine.LastImage!.Dpi.Should().Be(300);
    }

    // ---------- layout ----------

    private static PdfOcrWord Word(string text, int x, int y, int w = 80,
        double confidence = 95) =>
        new(text, new PdfOcrBox(x, y, w, 28), confidence);

    [Fact]
    public void Layout_LinesAndBlocks()
    {
        var result = new PdfOcrResult([
            Word("HÓA", 100, 50), Word("ĐƠN", 200, 52),
            Word("Ngày", 100, 100), Word("29", 200, 100),
            Word("Tổng", 100, 300), Word("cộng", 200, 300),
        ]);
        result.Lines.Select(l => l.Text)
            .Should().Equal("HÓA ĐƠN", "Ngày 29", "Tổng cộng");
        result.Blocks.Should().HaveCount(2);
        result.Blocks[0].Lines.Should().HaveCount(2);
    }

    // ---------- tables ----------

    private static PdfOcrResult InvoiceWords() => new([
        Word("STT", 60, 100, 50), Word("Tên", 200, 100, 60),
        Word("hàng", 275, 100, 70), Word("Thành", 700, 100, 80),
        Word("tiền", 795, 100, 60),
        Word("1", 60, 160, 20), Word("Phần", 200, 160, 70),
        Word("mềm", 285, 160, 60), Word("Enterprise", 360, 160, 130),
        Word("50.000.000", 700, 160, 155),
        Word("2", 60, 220, 20), Word("Dịch", 200, 220, 60),
        Word("vụ", 275, 220, 40), Word("hỗ", 330, 220, 40),
        Word("trợ", 385, 220, 45), Word("24.000.000", 700, 220, 155),
        Word("Tổng", 60, 320, 80), Word("cộng:", 155, 320, 70),
        Word("89.000.000", 700, 320, 155),
    ]);

    [Fact]
    public void Table_WhitespaceInference_InvoiceLineItems()
    {
        IReadOnlyList<PdfOcrTable> tables =
            PdfOcrTableExtractor.ExtractTables(InvoiceWords());
        tables.Should().HaveCount(1);
        PdfOcrTable table = tables[0];
        table.HasRulingLines.Should().BeFalse();
        table.RowCount.Should().Be(3);
        table.ColumnCount.Should().Be(3);
        table.ToTextGrid().Should().BeEquivalentTo(new string[][]
            {
            ["STT", "Tên hàng", "Thành tiền"],
            ["1", "Phần mềm Enterprise", "50.000.000"],
            ["2", "Dịch vụ hỗ trợ", "24.000.000"] });
        table.ToCsv().Should().Contain("1,Phần mềm Enterprise,50.000.000");
        string json = table.ToJson();
        json.Should().Contain("\"rowCount\": 3")
            .And.Contain("50.000.000").And.Contain("meanConfidence");
    }

    [Fact]
    public void Table_RulingLines_BorderedGrid()
    {
        const int w = 900, h = 420;
        byte[] rgba = WhiteRgba(w, h);
        int[] colX = [50, 150, 600, 850];
        int[] rowY = [50, 130, 210, 290];
        foreach (int y in rowY) FillRect(rgba, w, 50, y, 800, 3);
        foreach (int x in colX) FillRect(rgba, w, x, 50, 3, 243);
        var result = new PdfOcrResult([
            Word("STT", 70, 80, 50), Word("Tên", 200, 80, 60),
            Word("Tiền", 700, 80, 70),
            Word("1", 70, 160, 20), Word("Phần", 200, 160, 70),
            Word("mềm", 285, 160, 60), Word("50.000.000", 670, 160, 155),
            Word("2", 70, 240, 20), Word("Dịch", 200, 240, 60),
            Word("vụ", 275, 240, 40), Word("24.000.000", 670, 240, 155),
        ]);
        PdfOcrTableExtractor.DetectRulingLines(rgba, w, h)
            .Should().HaveCountGreaterThanOrEqualTo(7);
        IReadOnlyList<PdfOcrTable> tables =
            PdfOcrTableExtractor.ExtractTables(result, rgba, w, h);
        tables.Should().HaveCount(1);
        tables[0].HasRulingLines.Should().BeTrue();
        tables[0].ToTextGrid().Should().BeEquivalentTo(new string[][]
            {
            ["STT", "Tên", "Tiền"],
            ["1", "Phần mềm", "50.000.000"],
            ["2", "Dịch vụ", "24.000.000"] });
    }

    [Fact]
    public void Table_NoTableInProse_ReturnsEmpty()
    {
        var result = new PdfOcrResult([
            Word("Xin", 60, 100, 50), Word("chào", 125, 100, 60),
            Word("thế", 200, 100, 50), Word("giới", 265, 100, 60),
            Word("Hôm", 60, 160, 60), Word("nay", 135, 160, 50),
            Word("trời", 200, 160, 50), Word("đẹp", 265, 160, 50),
        ]);
        PdfOcrTableExtractor.ExtractTables(result).Should().BeEmpty();
    }

    [Fact]
    public void Table_CsvEscapesCommasAndQuotes()
    {
        var result = new PdfOcrResult([
            Word("A,B", 60, 100, 60), Word("X", 400, 100, 40),
            Word("say", 60, 160, 50), Word("\"hi\"", 125, 160, 60),
            Word("Y", 400, 160, 40),
        ]);
        PdfOcrTable table = PdfOcrTableExtractor.ExtractTables(result)[0];
        table.ToCsv().Should().Contain("\"A,B\",X")
            .And.Contain("\"say \"\"hi\"\"\",Y");
    }
}
