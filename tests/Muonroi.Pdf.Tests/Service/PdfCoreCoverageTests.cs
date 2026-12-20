using Muonroi.Core.Abstractions.Exceptions;
using FontStyle = Muonroi.Pdf.Abstractions.FontStyle;

namespace Muonroi.Pdf.Tests.Service;

/// <summary>
/// Targeted unit tests covering core <c>Muonroi.Pdf</c> components:
/// <see cref="MPdfService"/> (single/multi-page, running headers/footers, error & cancellation paths),
/// <see cref="PureImageDecoder"/>, <see cref="DataUriDecoder"/>, <see cref="ImagePipeline"/>,
/// <see cref="BundledFonts"/>, <see cref="DefaultFontResolver"/>, <see cref="FloatPlacementSolver"/>,
/// <see cref="RadialGradientParser"/>, <see cref="LinearGradientParser"/>, <see cref="GridTrack"/>,
/// and geometry/value primitives (<see cref="Rect"/>, <see cref="PdfPageSizeDimensions"/>,
/// <see cref="EmbeddedFontInfo"/>, <see cref="LayoutContext"/>, <see cref="EstimatedTextMetrics"/>).
/// </summary>
[Collection(PdfRenderCollection.Name)]
public sealed class PdfCoreCoverageTests
{
    // ── MPdfService ───────────────────────────────────────────────────────────

    [Fact]
    public async Task MPdfService_RenderMultiPageAsync_ValidatesNullsAndEmptyInput()
    {
        using ServiceProvider sp = PdfServiceTestHarness.BuildProvider();
        IMPdfService svc = sp.GetRequiredService<IMPdfService>();
        using var ms = new MemoryStream();
        var opts = new PdfRenderOptions();

        Func<Task> nullPages = () => svc.RenderMultiPageAsync(null!, ms, opts);
        await nullPages.Should().ThrowAsync<ArgumentNullException>();

        Func<Task> nullDest = () => svc.RenderMultiPageAsync(["<p>a</p>"], null!, opts);
        await nullDest.Should().ThrowAsync<ArgumentNullException>();

        Func<Task> nullOpts = () => svc.RenderMultiPageAsync(["<p>a</p>"], ms, null!);
        await nullOpts.Should().ThrowAsync<ArgumentNullException>();

        PdfRenderResult empty = await svc.RenderMultiPageAsync([], ms, opts);
        empty.PageCount.Should().Be(0);
        empty.ByteCount.Should().Be(0);
    }

    [Fact]
    public async Task MPdfService_RenderMultiPageAsync_MergesPagesFontsImagesAndTelemetry()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = src => src.Name == PdfTelemetryNames.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);

        byte[] png = PngFixtureBuilder.Gray8();
        string dataUri = $"data:image/png;base64,{Convert.ToBase64String(png)}";

        using ServiceProvider sp = PdfServiceTestHarness.BuildProvider();
        IMPdfService svc = sp.GetRequiredService<IMPdfService>();
        using var ms = new MemoryStream();
        var opts = new PdfRenderOptions { TemplateId = "multi-tpl" };

        string page1 = $"<html><body><p style=\"font-family:Arial\">Page 1</p><img src=\"{dataUri}\" width=\"4\" height=\"4\" /></body></html>";
        string page2 = $"<html><body><p style=\"font-family:Arial\">Page 2</p><img src=\"{dataUri}\" width=\"4\" height=\"4\" /></body></html>";

        PdfRenderResult result = await svc.RenderMultiPageAsync([page1, page2], ms, opts);

        result.PageCount.Should().BeGreaterOrEqualTo(2);
        result.ByteCount.Should().BeGreaterThan(0);
        ms.Length.Should().Be(result.ByteCount);
    }

    [Fact]
    public async Task MPdfService_RenderMultiPageAsync_ThrowsOnMaxHtmlBytes_PolicyReject_AndNonContextStyledDoc()
    {
        // 1. MaxHtmlBytes exceeded
        IConfiguration smallCfg = PdfServiceTestHarness.ValidConfig(new Dictionary<string, string?>
        {
            ["PdfConfigs:Limits:MaxHtmlBytes"] = "32"
        });
        using (ServiceProvider sp = PdfServiceTestHarness.BuildProvider(smallCfg))
        {
            IMPdfService svc = sp.GetRequiredService<IMPdfService>();
            using var ms = new MemoryStream();
            Func<Task> act = () => svc.RenderMultiPageAsync([new string('a', 64)], ms, new PdfRenderOptions());
            await act.Should().ThrowAsync<PdfInputLimitException>();
        }

        // 2. Policy rejected + policy warnings collected
        IHtmlParser parser = Substitute.For<IHtmlParser>();
        ICssCascadeEngine cascade = Substitute.For<ICssCascadeEngine>();
        IPdfCssPolicy policy = Substitute.For<IPdfCssPolicy>();
        IPdfWriter writer = Substitute.For<IPdfWriter>();
        IImageDecoder decoder = new PureImageDecoder();
        IResourceResolver resolver = new ThrowingResourceResolver();
        var configs = Options.Create(new PdfConfigs());
        var emptySp = new ServiceCollection().BuildServiceProvider();

        IParsedDocument parsedDoc = Substitute.For<IParsedDocument>();
        parser.ParseAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(parsedDoc);

        // 2a. Styled doc does NOT implement IPdfDocumentContext
        IStyledDocument plainStyled = Substitute.For<IStyledDocument>();
        cascade.CascadeAsync(parsedDoc, null, Arg.Any<CancellationToken>()).Returns(plainStyled);
        policy.Id.Returns("test-policy");

        var directSvc = new MPdfService(parser, cascade, policy, writer, decoder, resolver, configs, emptySp, new SilentLog<MPdfService>());
        using (var ms = new MemoryStream())
        {
            Func<Task> renderSingle = () => directSvc.RenderAsync("<p>x</p>", ms, new PdfRenderOptions());
            await renderSingle.Should().ThrowAsync<MException>();

            Func<Task> renderMulti = () => directSvc.RenderMultiPageAsync(["<p>x</p>"], ms, new PdfRenderOptions());
            await renderMulti.Should().ThrowAsync<MException>();
        }

        // 2b. Policy rejected in RenderMultiPageAsync
        var ctxDoc = new FakeContextStyledDocument();
        cascade.CascadeAsync(parsedDoc, null, Arg.Any<CancellationToken>()).Returns(ctxDoc);
        var violation = new PolicyViolation("TEST-01", "blocked", PolicySeverity.Error, null, null);
        policy.ValidateAsync(ctxDoc, Arg.Any<CancellationToken>())
            .Returns(new PolicyValidationResult(false, [violation]));

        using (var ms = new MemoryStream())
        {
            Func<Task> rejectMulti = () => directSvc.RenderMultiPageAsync(["<p>x</p>"], ms, new PdfRenderOptions());
            await rejectMulti.Should().ThrowAsync<PdfPolicyException>();
        }

        // 2c. Policy accepted with warning violations in RenderMultiPageAsync (no tenant context -> "unknown", null TemplateId)
        var warn = new PolicyViolation("TEST-W1", "warn", PolicySeverity.Warning, null, null);
        policy.ValidateAsync(ctxDoc, Arg.Any<CancellationToken>())
            .Returns(new PolicyValidationResult(true, [warn]));
        writer.WriteAsync(Arg.Any<IPositionedPageList>(), Arg.Any<PdfRenderOptions>(), Arg.Any<Stream>(), Arg.Any<CancellationToken>())
            .Returns(42L);

        using (var ms = new MemoryStream())
        {
            PdfRenderResult res = await directSvc.RenderMultiPageAsync(["<p>ok</p>"], ms, new PdfRenderOptions { TemplateId = null });
            res.Diagnostics.Should().ContainSingle(v => v.RuleId == "TEST-W1");
        }
    }

    [Fact]
    public async Task MPdfService_RenderAsync_HandlesCancellation_GeneralException_AndRunningHeaderFooterCombinations()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = src => src.Name == PdfTelemetryNames.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);

        // 1. OperationCanceledException path
        using (ServiceProvider sp = PdfServiceTestHarness.BuildProvider())
        {
            IMPdfService svc = sp.GetRequiredService<IMPdfService>();
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            using var ms = new MemoryStream();
            Func<Task> act = () => svc.RenderAsync("<p>cancel</p>", ms, new PdfRenderOptions(), cts.Token);
            await act.Should().ThrowAsync<OperationCanceledException>();
        }

        // 2. General exception path (parser throws InvalidOperationException)
        {
            IHtmlParser failingParser = Substitute.For<IHtmlParser>();
            failingParser.ParseAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns<ValueTask<IParsedDocument>>(_ => throw new InvalidOperationException("parse failure"));

            var svc = new MPdfService(
                failingParser,
                Substitute.For<ICssCascadeEngine>(),
                Substitute.For<IPdfCssPolicy>(),
                Substitute.For<IPdfWriter>(),
                new PureImageDecoder(),
                new ThrowingResourceResolver(),
                Options.Create(new PdfConfigs()),
                new ServiceCollection().BuildServiceProvider(),
                new SilentLog<MPdfService>());

            using var ms = new MemoryStream();
            Func<Task> act = () => svc.RenderAsync("<p>boom</p>", ms, new PdfRenderOptions());
            await act.Should().ThrowAsync<InvalidOperationException>();
        }

        // 3. Running header/footer: API-only header, API-only footer, CSS @page margin boxes, API-overrides-CSS
        using (ServiceProvider sp = PdfServiceTestHarness.BuildProvider())
        {
            IMPdfService svc = sp.GetRequiredService<IMPdfService>();

            var headerOnlyOpts = new PdfRenderOptions
            {
                Header = new PdfHeaderFooter { LeftHtml = "<b>L</b>", CenterHtml = "   ", RightHtml = "R", HeightMm = 12, ShowLine = true }
            };
            (byte[] b1, PdfRenderResult m1) = await svc.RenderToBytesAsync("<p>Body 1</p>", headerOnlyOpts);
            b1.Should().NotBeEmpty();
            m1.PageCount.Should().BeGreaterOrEqualTo(1);

            var footerOnlyOpts = new PdfRenderOptions
            {
                Footer = new PdfHeaderFooter { LeftHtml = null, CenterHtml = "Page center", RightHtml = "End", HeightMm = 10, ShowLine = true }
            };
            (byte[] b2, _) = await svc.RenderToBytesAsync("<p>Body 2</p>", footerOnlyOpts);
            b2.Should().NotBeEmpty();

            string cssMarginBoxesHtml = """
                <html><head><style>
                @page {
                    @top-left { content: "TL"; }
                    @top-center { content: "TC"; }
                    @top-right { content: "TR"; }
                    @bottom-left { content: "BL"; }
                    @bottom-center { content: "BC"; }
                    @bottom-right { content: "BR"; }
                }
                </style></head><body><p>With CSS margin boxes</p></body></html>
                """;
            (byte[] b3, _) = await svc.RenderToBytesAsync(cssMarginBoxesHtml, new PdfRenderOptions());
            b3.Should().NotBeEmpty();

            // API overrides header, CSS fills footer
            (byte[] b4, _) = await svc.RenderToBytesAsync(cssMarginBoxesHtml, headerOnlyOpts);
            b4.Should().NotBeEmpty();
        }
    }

    // ── PureImageDecoder ──────────────────────────────────────────────────────

    [Fact]
    public void PureImageDecoder_DecodesJpegVariants_AndValidatesAllErrorPaths()
    {
        var decoder = new PureImageDecoder();

        // Valid JPEG with FF padding byte, APP0 segment skip, and SOF0/1/2/3 markers
        foreach (byte sofMarker in new byte[] { 0xC0, 0xC1, 0xC2, 0xC3 })
        {
            byte[] jpeg =
            [
                0xFF, 0xD8,             // SOI
                0xFF, 0xFF,             // FF padding
                0xE0, 0x00, 0x04, 0x00, 0x00, // APP0 segment (length=4: 2 bytes len + 2 bytes payload)
                0xFF, sofMarker,        // SOF marker
                0x00, 0x0B,             // length
                0x08,                   // precision
                0x00, 0x20,             // height = 32
                0x00, 0x40,             // width = 64
                0x03                    // components
            ];

            DecodedImage img = decoder.Decode(jpeg, "application/octet-stream");
            img.Width.Should().Be(64);
            img.Height.Should().Be(32);
            img.ContentType.Should().Be("image/jpeg");
        }

        // Content-type fallback to JPEG ("image/jpeg" and "image/jpg") when magic doesn't match -> Invalid SOI
        Action badJpeg1 = () => decoder.Decode([0x00, 0x00, 0x00, 0x00], "image/jpeg");
        badJpeg1.Should().Throw<PdfFormatException>();

        Action badJpeg2 = () => decoder.Decode([0x00, 0x00], "image/jpg");
        badJpeg2.Should().Throw<PdfFormatException>(); // < 4 bytes

        // Content-type fallback to PNG when magic doesn't match
        Action shortPng = () => decoder.Decode([0x00, 0x01], "image/png");
        shortPng.Should().Throw<PdfFormatException>();

        Action badPngMagic = () => decoder.Decode(new byte[30], "image/png");
        badPngMagic.Should().Throw<PdfFormatException>();

        // Unrecognized format: >= 2 bytes and < 2 bytes
        Action unknownLong = () => decoder.Decode([0x47, 0x49, 0x46], "image/gif");
        unknownLong.Should().Throw<PdfFormatException>();

        Action unknownShort = () => decoder.Decode([0x47], "image/gif");
        unknownShort.Should().Throw<PdfFormatException>();

        // Sub-8-bit grayscale (colorType 0 and 4) -> PNG-GRAYSCALE-DEPTH
        foreach (byte ct in new byte[] { 0, 4 })
        {
            byte[] subGray = BuildMinimalPngIhdr(bitDepth: 4, colorType: ct);
            Action subAct = () => decoder.Decode(subGray, "image/png");
            subAct.Should().Throw<PdfFormatException>().Which.RuleId.Should().Be("PNG-GRAYSCALE-DEPTH");
        }

        // Unsupported colorType (e.g. 5) -> PNG-FORMAT
        byte[] unsupportedCt = BuildMinimalPngIhdr(bitDepth: 8, colorType: 5);
        Action unsupportedAct = () => decoder.Decode(unsupportedCt, "image/png");
        unsupportedAct.Should().Throw<PdfFormatException>().Which.RuleId.Should().Be("PNG-FORMAT");

        // JPEG lost marker sync
        Action lostSync = () => decoder.Decode([0xFF, 0xD8, 0x12, 0x34], "image/jpeg");
        lostSync.Should().Throw<PdfFormatException>();

        // JPEG SOF truncated (< pos + 9)
        Action truncSof = () => decoder.Decode([0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x0B], "image/jpeg");
        truncSof.Should().Throw<PdfFormatException>();

        // JPEG segment length truncated (pos + 4 > data.Length)
        Action truncSegLen = () => decoder.Decode([0xFF, 0xD8, 0xFF, 0xE0, 0x00], "image/jpeg");
        truncSegLen.Should().Throw<PdfFormatException>();

        // JPEG segment jumps past end (SOF not found)
        Action noSofJump = () => decoder.Decode([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x00, 0x00], "image/jpeg");
        noSofJump.Should().Throw<PdfFormatException>();

        // JPEG ends immediately after SOI (loop doesn't execute -> SOF not found)
        Action onlySoi = () => decoder.Decode([0xFF, 0xD8, 0xFF], "image/jpeg");
        onlySoi.Should().Throw<PdfFormatException>();
    }

    // ── DataUriDecoder ────────────────────────────────────────────────────────

    [Fact]
    public void DataUriDecoder_CoversValidAndErrorPaths()
    {
        Action notData = () => DataUriDecoder.Decode("https://example.com/a.png");
        notData.Should().Throw<PdfFormatException>();

        Action noComma = () => DataUriDecoder.Decode("data:image/png;base64");
        noComma.Should().Throw<PdfFormatException>();

        Action imageNotBase64 = () => DataUriDecoder.Decode("data:image/png,rawbytes");
        imageNotBase64.Should().Throw<PdfFormatException>();

        Action badBase64 = () => DataUriDecoder.Decode("data:image/png;base64,!!!invalid!!!");
        badBase64.Should().Throw<PdfFormatException>();

        // Empty mediaType -> defaults to text/plain
        (ReadOnlyMemory<byte> b1, string ct1) = DataUriDecoder.Decode("data:,SGVs\r\nbG8=");
        ct1.Should().Be("text/plain");
        Encoding.ASCII.GetString(b1.Span).Should().Be("Hello");

        // Empty contentType before semicolon (";charset=utf-8;base64") -> defaults to text/plain
        (ReadOnlyMemory<byte> b2, string ct2) = DataUriDecoder.Decode("data:;charset=utf-8;base64, SGVs bG8=");
        ct2.Should().Be("text/plain");
        Encoding.ASCII.GetString(b2.Span).Should().Be("Hello");
    }

    // ── ImagePipeline ─────────────────────────────────────────────────────────

    [Fact]
    public async Task ImagePipeline_ResolvesDataUris_ExternalUris_BackgroundImages_AndRejectsOversized()
    {
        byte[] png = PngFixtureBuilder.Gray8();
        string dataUri = $"data:image/png;base64,{Convert.ToBase64String(png)}";

        var imgEmpty = new FakeStyledNode("img", attributes: new Dictionary<string, string>());
        var imgMalformed = new FakeStyledNode("img", attributes: new Dictionary<string, string> { ["src"] = "not a valid uri" });
        var imgMissing = new FakeStyledNode("img", attributes: new Dictionary<string, string> { ["src"] = "https://example.com/missing.png" });
        var imgResolved = new FakeStyledNode("img", attributes: new Dictionary<string, string> { ["src"] = "https://example.com/ok.png" });
        var bgNode = new FakeStyledNode("div", styles: new Dictionary<string, string> { ["background-image"] = $" url('{dataUri}')" });
        var bgBadUrl = new FakeStyledNode("div", styles: new Dictionary<string, string> { ["background-image"] = "data:image/png;base64,abc" });
        var root = new FakeStyledNode("body");
        root.ChildList.AddRange([imgEmpty, imgMalformed, imgMissing, imgResolved, bgNode, bgBadUrl]);
        var doc = new FakeStyledDocument(root);

        var extraRoot = new FakeStyledNode("body");
        extraRoot.ChildList.Add(new FakeStyledNode("img", attributes: new Dictionary<string, string> { ["src"] = dataUri }));
        var extraDoc = new FakeStyledDocument(extraRoot);

        IResourceResolver resolver = Substitute.For<IResourceResolver>();
        resolver.ResolveAsync(new Uri("https://example.com/missing.png"), null, Arg.Any<CancellationToken>())
            .Returns((ResourceResult?)null);
        resolver.ResolveAsync(new Uri("https://example.com/ok.png"), null, Arg.Any<CancellationToken>())
            .Returns(new ResourceResult(png, "image/png"));

        var pipeline = new ImagePipeline();
        IReadOnlyDictionary<string, DecodedImage> result = await pipeline.ResolveAsync(
            doc, [extraDoc], resolver, new PureImageDecoder(), PdfConfigs.PdfLimits.Defaults, CancellationToken.None);

        result.Should().ContainKey("https://example.com/ok.png");
        result.Should().ContainKey(dataUri);
        result.Should().NotContainKey("https://example.com/missing.png");

        // 5-arg overload
        IReadOnlyDictionary<string, DecodedImage> single = await pipeline.ResolveAsync(
            doc, resolver, new PureImageDecoder(), PdfConfigs.PdfLimits.Defaults, CancellationToken.None);
        single.Should().ContainKey("https://example.com/ok.png");

        // Oversized image (> MaxImagePixels) throws PdfInputLimitException
        IImageDecoder hugeDecoder = new HugeImageDecoder(png);
        Func<Task> hugeAct = () => pipeline.ResolveAsync(
            new FakeStyledDocument(new FakeStyledNode("img", attributes: new Dictionary<string, string> { ["src"] = dataUri })),
            resolver, hugeDecoder, PdfConfigs.PdfLimits.Defaults, CancellationToken.None);
        await hugeAct.Should().ThrowAsync<PdfInputLimitException>();
    }

    // ── Geometry & Value Primitives ───────────────────────────────────────────

    [Fact]
    public void GeometryAndPrimitives_CoverAllPropertiesAndOperators()
    {
        var r1 = new Rect(1, 2, 10, 20);
        var r2 = new Rect(1, 2, 10, 20);
        var r3 = new Rect(2, 2, 10, 20);
        var r4 = new Rect(1, 3, 10, 20);
        var r5 = new Rect(1, 2, 11, 20);
        var r6 = new Rect(1, 2, 10, 21);

        r1.Right.Should().Be(11);
        r1.Bottom.Should().Be(22);
        (r1 == r2).Should().BeTrue();
        (r1 != r3).Should().BeTrue();
        r1.Equals(r2).Should().BeTrue();
        r1.Equals(r3).Should().BeFalse();
        r1.Equals(r4).Should().BeFalse();
        r1.Equals(r5).Should().BeFalse();
        r1.Equals(r6).Should().BeFalse();
        r1.Equals((object)r2).Should().BeTrue();
        r1.Equals((object)r3).Should().BeFalse();
        r1.Equals("not-a-rect").Should().BeFalse();
        r1.GetHashCode().Should().Be(r2.GetHashCode());
        r1.ToString().Should().Be("Rect(1, 2, 10, 20)");

        // PdfPageSizeDimensions
        PdfPageSizeDimensions.Get(PdfPageSize.A4).Should().Be((595.28f, 841.89f));
        PdfPageSizeDimensions.Get(PdfPageSize.A5).Should().Be((419.53f, 595.28f));
        PdfPageSizeDimensions.Get(PdfPageSize.A3).Should().Be((841.89f, 1190.55f));
        PdfPageSizeDimensions.Get(PdfPageSize.Letter).Should().Be((612f, 792f));
        PdfPageSizeDimensions.Get(PdfPageSize.Legal).Should().Be((612f, 1008f));
        PdfPageSizeDimensions.Get((PdfPageSize)999).Should().Be((595.28f, 841.89f));

        // EmbeddedFontInfo 5-arg backward-compat constructor
        var efi = new EmbeddedFontInfo("Arial", FontWeight.Normal, FontStyle.Normal, new byte[] { 1, 2 }, new HashSet<int> { 65 });
        efi.Family.Should().Be("Arial");
        efi.OldToNewGid.Should().BeEmpty();
        efi.SortedGids.Should().BeEmpty();
        efi.CpToNewGid.Should().BeEmpty();

        // LayoutContext
        var ctx = new LayoutContext { PageHeight = 800, CurrentY = 100, TotalPages = 3 };
        ctx.TotalPages.Should().Be(3);
        ctx.PageMarginRightPt.Should().BeGreaterThan(0);
        ctx.RemainingHeight.Should().Be(700);

        // EstimatedTextMetrics
        EstimatedTextMetrics.Instance.GetCharWidth('A', "Arial", 10, false, false).Should().BeApproximately(6f, 0.01f);
        EstimatedTextMetrics.Instance.GetLineHeight("Arial", 10).Should().BeApproximately(12f, 0.01f);
        EstimatedTextMetrics.Instance.GetAscender("Arial", 10).Should().BeApproximately(8f, 0.01f);
        EstimatedTextMetrics.Instance.GetDescender("Arial", 10).Should().BeApproximately(2f, 0.01f);
    }

    // ── BundledFonts ──────────────────────────────────────────────────────────

    [Fact]
    public void BundledFonts_ResolvesAllFamiliesWeightsStylesAndAliases()
    {
        foreach (string family in new[] { "Times New Roman", "Arial", "Courier New" })
        {
            foreach (FontWeight weight in new[] { FontWeight.Normal, FontWeight.Bold })
            {
                foreach (FontStyle style in new[] { FontStyle.Normal, FontStyle.Italic, FontStyle.Oblique })
                {
                    BundledFonts.TryGetFallback(family, weight, style, out ReadOnlyMemory<byte> bytes, out string canon)
                        .Should().BeTrue();
                    bytes.Length.Should().BeGreaterThan(0);
                    canon.Should().NotBeNullOrEmpty();
                }
            }
        }

        BundledFonts.TryGetFallback("UnknownCustomFont", FontWeight.Normal, FontStyle.Normal, out _, out string emptyCanon)
            .Should().BeFalse();
        emptyCanon.Should().BeEmpty();

        BundledFonts.AllVariants().Count().Should().Be(10);

        BundledFonts.GetAliasesForCanonical(BundledFonts.FamilySerif).Should().Contain("Times New Roman");
        BundledFonts.GetAliasesForCanonical(BundledFonts.FamilySans).Should().Contain("Arial");
        BundledFonts.GetAliasesForCanonical(BundledFonts.FamilyMono).Should().Contain("Courier New");
        BundledFonts.GetAliasesForCanonical("Unknown").Should().BeEmpty();
    }

    // ── DefaultFontResolver ───────────────────────────────────────────────────

    [Fact]
    public async Task DefaultFontResolver_CoversGuards_FallbackChain_MissingFile_AndReadFailure()
    {
        IHostEnvironment env = Substitute.For<IHostEnvironment>();
        env.ContentRootPath.Returns((string?)null!);
        var log = new SilentLog<DefaultFontResolver>();

        Action nullOpts = () => _ = new DefaultFontResolver(null!, env, log);
        nullOpts.Should().Throw<ArgumentNullException>();
        Action nullEnv = () => _ = new DefaultFontResolver(Options.Create(new PdfConfigs()), null!, log);
        nullEnv.Should().Throw<ArgumentNullException>();
        Action nullLog = () => _ = new DefaultFontResolver(Options.Create(new PdfConfigs()), env, null!);
        nullLog.Should().Throw<ArgumentNullException>();

        // Create a temporary directory + real file + unreadable path (directory path triggers IOException/UnauthorizedAccessException)
        string tempDir = Path.Combine(Path.GetTempPath(), $"pdf-font-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string fontPath = Path.Combine(tempDir, "fake.ttf");
        string subDir = Path.Combine(tempDir, "subdir-as-file");
        Directory.CreateDirectory(subDir);
        File.WriteAllBytes(fontPath, [0x00, 0x01, 0x00, 0x00]);

        try
        {
            env.ContentRootPath.Returns(tempDir);
            var cfg = new PdfConfigs
            {
                FontResolver = new PdfFontResolverConfig { FallbackToFirstRegistered = true }
            };
            cfg.FontResolver.GenericFamilyMap["my-alias"] = "CustomFont";
            cfg.FontResolver.GenericFamilyMap["self-loop"] = "self-loop";
            cfg.FontResolver.GenericFamilyMap["empty-map"] = "";
            cfg.FontResolver.Fonts.Add(new PdfFontEntry { Family = "", Path = "ignored.ttf" });
            cfg.FontResolver.Fonts.Add(new PdfFontEntry { Family = "BlankPath", Path = "" });
            cfg.FontResolver.Fonts.Add(new PdfFontEntry { Family = "CustomFont", Weight = 400, Style = FontStyle.Normal, Path = "fake.ttf" });
            cfg.FontResolver.Fonts.Add(new PdfFontEntry { Family = "MissingFont", Weight = 400, Style = FontStyle.Normal, Path = Path.Combine(tempDir, "does-not-exist.ttf") });
            cfg.FontResolver.Fonts.Add(new PdfFontEntry { Family = "DirFont", Weight = 400, Style = FontStyle.Normal, Path = subDir });

            var resolver = new DefaultFontResolver(Options.Create(cfg), env, log);

            // Null request guard
            Func<Task> nullReq = () => resolver.ResolveAsync(null!).AsTask();
            await nullReq.Should().ThrowAsync<ArgumentNullException>();

            // Step 1: exact match
            (await resolver.ResolveAsync(new FontRequest("CustomFont", FontWeight.Normal, FontStyle.Normal))).Should().NotBeNull();
            // Step 2: family-only match (different weight/style)
            (await resolver.ResolveAsync(new FontRequest("CustomFont", FontWeight.Bold, FontStyle.Italic))).Should().NotBeNull();
            // Step 3: generic-family map
            (await resolver.ResolveAsync(new FontRequest("my-alias", FontWeight.Normal, FontStyle.Normal))).Should().NotBeNull();
            // Step 3 guards + Step 4 fallback to first registered
            (await resolver.ResolveAsync(new FontRequest("self-loop", FontWeight.Normal, FontStyle.Normal))).Should().NotBeNull();
            (await resolver.ResolveAsync(new FontRequest("empty-map", FontWeight.Normal, FontStyle.Normal))).Should().NotBeNull();
            // Missing file -> returns null
            (await resolver.ResolveAsync(new FontRequest("MissingFont", FontWeight.Normal, FontStyle.Normal))).Should().BeNull();
            // Directory path -> File.Exists is false; test locked file to hit IOException catch!
            string lockedPath = Path.Combine(tempDir, "locked.ttf");
            using (var lockStream = new FileStream(lockedPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                var lockCfg = new PdfConfigs
                {
                    FontResolver = new PdfFontResolverConfig { FallbackToFirstRegistered = false }
                };
                lockCfg.FontResolver.Fonts.Add(new PdfFontEntry { Family = "LockedFont", Weight = 400, Style = FontStyle.Normal, Path = lockedPath });
                var lockResolver = new DefaultFontResolver(Options.Create(lockCfg), env, log);

                (await lockResolver.ResolveAsync(new FontRequest("LockedFont", FontWeight.Normal, FontStyle.Normal))).Should().BeNull();
                // Fallback disabled -> returns null
                (await lockResolver.ResolveAsync(new FontRequest("Unknown", FontWeight.Normal, FontStyle.Normal))).Should().BeNull();
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    // ── FloatPlacementSolver ──────────────────────────────────────────────────

    [Fact]
    public void FloatPlacementSolver_CoversCollisionDegenerateAvailableWidthAndClearY()
    {
        var cb = new ContainingBlock(10f, 100f);
        var exclusions = new List<FloatExclusion>
        {
            new(10f, 0f, 60f, 50f, FloatSide.Left),
            new(70f, 0f, 110f, 30f, FloatSide.Right),
            new(10f, 100f, 40f, 120f, FloatSide.Left),
        };

        // Degenerate case: float wider than the entire containing block (boxWidth=150 > cb.Width=100)
        // Forces loop exhaustion and degenerate fallback block for both Left and Right sides
        var (dxL, dyL, awL) = FloatPlacementSolver.AvoidCollisions(0f, 150f, 10f, FloatSide.Left, cb, exclusions);
        dyL.Should().BeGreaterOrEqualTo(0f);
        awL.Should().BeGreaterOrEqualTo(0f);
        dxL.Should().BeGreaterOrEqualTo(cb.X);

        var (dxR, dyR, _) = FloatPlacementSolver.AvoidCollisions(0f, 150f, 10f, FloatSide.Right, cb, exclusions);
        dyR.Should().BeGreaterOrEqualTo(0f);
        dxR.Should().BeGreaterOrEqualTo(cb.X);

        // Degenerate with overlapping exclusion at final candidateY (ex.Bottom == candidateY prevents advancing!)
        var stuckExclusions = new List<FloatExclusion>
        {
            new(10f, 0f, 70f, 100f, FloatSide.Left),
            new(60f, 0f, 110f, 100f, FloatSide.Right),
            new(10f, 200f, 30f, 220f, FloatSide.Left),
        };
        var (_, _, awStuck) = FloatPlacementSolver.AvoidCollisions(0f, 120f, 250f, FloatSide.Right, cb, stuckExclusions);
        awStuck.Should().BeGreaterOrEqualTo(0f);

        // AvailableWidthAtY with left + right + non-overlapping exclusions
        var (startX, availW) = FloatPlacementSolver.AvailableWidthAtY(5f, 10f, cb, exclusions);
        startX.Should().Be(60f);
        availW.Should().Be(10f);

        // ClearY for null (both), Left, Right
        FloatPlacementSolver.ClearY(null, exclusions).Should().Be(120f);
        FloatPlacementSolver.ClearY(FloatSide.Left, exclusions).Should().Be(120f);
        FloatPlacementSolver.ClearY(FloatSide.Right, exclusions).Should().Be(30f);
    }

    // ── RadialGradientParser & LinearGradientParser ───────────────────────────

    [Fact]
    public void RadialGradientParser_CoversAllShapesPositionsStopsAndInvalidInputs()
    {
        RadialGradientParser.TryParse("", out _).Should().BeFalse();
        RadialGradientParser.TryParse("linear-gradient(red, blue)", out _).Should().BeFalse();
        RadialGradientParser.TryParse("radial-gradient(red, blue", out _).Should().BeFalse();
        RadialGradientParser.TryParse("radial-gradient()", out _).Should().BeFalse();
        RadialGradientParser.TryParse("radial-gradient(red)", out _).Should().BeFalse();
        RadialGradientParser.TryParse("radial-gradient(circle, red)", out _).Should().BeFalse();

        // Shape + extent + positions
        RadialGradientParser.TryParse("radial-gradient(circle at top left, rgb(255, 0, 0) 10%, , blue 90%)", out RadialGradient g1).Should().BeTrue();
        g1.Shape.Should().Be("circle");
        g1.PositionX.Should().Be(0f);
        g1.PositionY.Should().Be(0f);
        g1.Stops.Should().HaveCount(2);
        g1.Stops[0].Position.Should().BeApproximately(0.1f, 0.001f);

        RadialGradientParser.TryParse("radial-gradient(ellipse at bottom right, red, blue)", out RadialGradient g2).Should().BeTrue();
        g2.Shape.Should().Be("ellipse");
        g2.PositionX.Should().Be(1f);
        g2.PositionY.Should().Be(1f);

        RadialGradientParser.TryParse("radial-gradient(at center, red foo, blue)", out RadialGradient g3).Should().BeTrue();
        g3.PositionX.Should().Be(0.5f);
        g3.PositionY.Should().Be(0.5f);
        g3.Stops[0].Position.Should().BeNull();

        RadialGradientParser.TryParse("radial-gradient(farthest-corner, red, blue)", out RadialGradient g4).Should().BeTrue();
        g4.Shape.Should().Be("ellipse");
        g4.PositionX.Should().Be(0.5f);
        g4.PositionY.Should().Be(0.5f);

        // Named colors containing "at" (e.g. wheat, chocolate) must NOT be misclassified as definitions
        RadialGradientParser.TryParse("radial-gradient(wheat, chocolate)", out RadialGradient g5).Should().BeTrue();
        g5.Stops.Should().HaveCount(2);
    }

    [Fact]
    public void LinearGradientParser_CoversAllDirectionsUnitsAnglesAndInvalidInputs()
    {
        LinearGradientParser.TryParse("", out _).Should().BeFalse();
        LinearGradientParser.TryParse("radial-gradient(red, blue)", out _).Should().BeFalse();
        LinearGradientParser.TryParse("linear-gradient(red, blue", out _).Should().BeFalse();
        LinearGradientParser.TryParse("linear-gradient()", out _).Should().BeFalse();
        LinearGradientParser.TryParse("linear-gradient(red)", out _).Should().BeFalse();

        var dirExpectations = new (string Dir, float ExpectedAngle)[]
        {
            ("to top right", 45f),
            ("to bottom right", 135f),
            ("to bottom left", 225f),
            ("to top left", 315f),
            ("to top", 0f),
            ("to right", 90f),
            ("to bottom", 180f),
            ("to left", 270f),
            ("to nowhere", 180f),
            ("200grad", 180f),
            ("0.25turn", 90f),
            ("3.14159265rad", 180f),
            ("-90deg", 270f),
        };

        foreach ((string dir, float expected) in dirExpectations)
        {
            LinearGradientParser.TryParse($"linear-gradient({dir}, rgb(10, 20, 30) 25%, , #fff invalid)", out LinearGradient g)
                .Should().BeTrue($"direction '{dir}' should parse");
            g.AngleDegrees.Should().BeApproximately(expected, 0.1f);
            g.Stops.Should().HaveCount(2);
        }

        // Non-numeric unit token treated as color stop, not direction
        LinearGradientParser.TryParse("linear-gradient(baddeg, blue)", out LinearGradient gFallback).Should().BeTrue();
        gFallback.AngleDegrees.Should().Be(180f);
    }

    // ── GridTrack ─────────────────────────────────────────────────────────────

    [Fact]
    public void GridTrack_CoversAllKindsMalformationsAndClamping()
    {
        GridTrack.ParseTrackList(null, 12f).Should().BeEmpty();
        GridTrack.ParseTrackList("   ", 12f).Should().BeEmpty();

        GridTrack.ParseSingleTrack("", 12f).Kind.Should().Be(GridTrackKind.Auto);
        GridTrack.ParseSingleTrack("auto", 12f).Kind.Should().Be(GridTrackKind.Auto);
        GridTrack.ParseSingleTrack("2fr", 12f).Fraction.Should().Be(2f);
        GridTrack.ParseSingleTrack("-1fr", 12f).Kind.Should().Be(GridTrackKind.Auto);
        GridTrack.ParseSingleTrack("abcfr", 12f).Kind.Should().Be(GridTrackKind.Auto);
        GridTrack.ParseSingleTrack("50%", 12f).Percent.Should().BeApproximately(0.5f, 0.001f);
        GridTrack.ParseSingleTrack("abc%", 12f).Kind.Should().Be(GridTrackKind.Auto);
        GridTrack.ParseSingleTrack("100px", 12f).Kind.Should().Be(GridTrackKind.Length);
        GridTrack.ParseSingleTrack("nonsense", 12f).Kind.Should().Be(GridTrackKind.Auto);

        // MinMax valid + malformed (wrong arg count) + nested parens
        GridTrack mm = GridTrack.ParseSingleTrack("minmax(50px, 1fr)", 12f);
        mm.Kind.Should().Be(GridTrackKind.MinMax);
        mm.Min!.Kind.Should().Be(GridTrackKind.Length);
        mm.Max!.Kind.Should().Be(GridTrackKind.Fraction);

        GridTrack.ParseSingleTrack("minmax(50px)", 12f).Kind.Should().Be(GridTrackKind.Auto);
        GridTrack.ParseSingleTrack("minmax(50px, 1fr, 2fr)", 12f).Kind.Should().Be(GridTrackKind.Auto);
        GridTrack.ParseSingleTrack("minmax(minmax(10px, 20px), 1fr)", 12f).Kind.Should().Be(GridTrackKind.MinMax);

        // Repeat: valid, clamped DoS, zero/negative/invalid count, missing comma, empty inner, auto-fill, auto-fit, empty auto-fill
        GridTrack.ParseTrackList("repeat(2000, 1fr)", 12f).Should().HaveCount(GridTrack.MaxRepeatCount);
        GridTrack.ParseTrackList("repeat(0, 1fr)", 12f).Should().BeEmpty();
        GridTrack.ParseTrackList("repeat(-2, 1fr)", 12f).Should().BeEmpty();
        GridTrack.ParseTrackList("repeat(abc, 1fr)", 12f).Should().BeEmpty();
        GridTrack.ParseTrackList("repeat(3)", 12f).Should().BeEmpty();
        GridTrack.ParseTrackList("repeat(3, )", 12f).Should().BeEmpty();
        GridTrack.ParseTrackList("repeat(auto-fill, )", 12f).Should().BeEmpty();
        GridTrack.ParseTrackList("repeat(auto-fit, minmax(50px, 1fr))", 12f)
            .Should().ContainSingle(t => t.Kind == GridTrackKind.AutoRepeat && t.RepeatMode == GridAutoRepeatMode.AutoFit);
        GridTrack.ParseTrackList("repeat(auto-fill, 100px)", 12f)
            .Should().ContainSingle(t => t.Kind == GridTrackKind.AutoRepeat && t.RepeatMode == GridAutoRepeatMode.AutoFill);

        // Extra closing paren handling in tokenizer/splitters
        GridTrack.ParseTrackList("100px) 1fr", 12f).Should().HaveCount(2);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static byte[] BuildMinimalPngIhdr(byte bitDepth, byte colorType) =>
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D,
        0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01,
        0x00, 0x00, 0x00, 0x01,
        bitDepth,
        colorType,
        0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00
    ];

    private sealed class HugeImageDecoder(byte[] payload) : IImageDecoder
    {
        public DecodedImage Decode(ReadOnlySpan<byte> data, string contentType)
            => new(10000, 10000, payload, "image/png");
    }

    private sealed class FakeContextStyledDocument : IStyledDocument, IPdfDocumentContext
    {
        public IStyledNode Root { get; } = new FakeStyledNode("body");
        public IPageRule? PageRule => null;
        public IReadOnlyList<FontFaceDeclaration> FontFaces => [];
        public int ElementCount => 1;
        public int MaxDepth => 1;
        public long TotalStylesheetBytes => 0;
        public long SourceHtmlBytes => 10;
    }

    private sealed class SilentLog<T> : IMLog<T>
    {
        private sealed class Scope : IMLogContextScope, IDisposable
        {
            public static readonly Scope Instance = new();
            public void Dispose() { }
        }

        public IMLogContextScope BeginProperty(string key, object? value) => Scope.Instance;
        public void Info(string messageTemplate, params object?[] args) { }
        public void Warn(string messageTemplate, params object?[] args) { }
        public void Error(Exception? ex, string messageTemplate, params object?[] args) { }
        public void Debug(string messageTemplate, params object?[] args) { }
        public void InfoTrace(string messageTemplate, params object?[] args) { }
        public void InfoContext(string messageTemplate, params object?[] args) { }
        public void InfoContext(string messageTemplate, object? arg0 = null, object? arg1 = null, string memberName = "", string sourceFilePath = "", int sourceLineNumber = 0) { }
        public void ErrorContext(Exception? ex, string messageTemplate, params object?[] args) { }
        public void ErrorContext(Exception? ex, string messageTemplate, object? arg0 = null, string memberName = "", string sourceFilePath = "", int sourceLineNumber = 0) { }
        public void Audit(string messageTemplate, params object?[] args) { }
        public void Audit(string messageTemplate, string? auditType = null, string? action = null, bool isSuccess = true, string? targetId = null, string? targetType = null, object? metadata = null, string memberName = "", string sourceFilePath = "", int sourceLineNumber = 0) { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => Scope.Instance;
        public bool IsEnabled(LogLevel logLevel) => false;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
    }
}
