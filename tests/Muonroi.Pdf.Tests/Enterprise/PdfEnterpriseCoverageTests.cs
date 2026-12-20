using Muonroi.Governance.License;
using Muonroi.Pdf.Enterprise.Extensions;
using Muonroi.Pdf.Enterprise.Imaging;
using Muonroi.Pdf.Enterprise.License;
using Muonroi.Pdf.Enterprise.Metering;
using Muonroi.Quota.Abstractions;
using Muonroi.Tenancy.Core;

namespace Muonroi.Pdf.Tests.Enterprise;

/// <summary>
/// Comprehensive unit tests for <see cref="LicenseFeatureGate"/>, <see cref="EnterprisePdfServiceWrapper"/>,
/// <see cref="PdfEnterpriseServiceExtensions"/>, <see cref="PngDecoder"/>, <see cref="SsimScorer"/>,
/// <see cref="HttpPdfTemplateRegistry"/>, and <see cref="PdfTemplateHotReload"/>.
/// </summary>
public sealed class PdfEnterpriseCoverageTests
{
    // ── LicenseFeatureGate ────────────────────────────────────────────────────

    [Fact]
    public void LicenseFeatureGate_IsEnabled_DelegatesToLicenseGuard()
    {
        ILicenseGuard guard = Substitute.For<ILicenseGuard>();
        guard.HasFeature(CapabilityKeys.PdfDesigner).Returns(true);
        guard.HasFeature(CapabilityKeys.PdfCanary).Returns(false);

        var gate = new LicenseFeatureGate(guard);

        gate.IsEnabled(CapabilityKeys.PdfDesigner).Should().BeTrue();
        gate.IsEnabled(CapabilityKeys.PdfCanary).Should().BeFalse();
    }

    [Fact]
    public void LicenseFeatureGate_EnsureFeatureOrThrow_AllowsLicensedFeature()
    {
        ILicenseGuard guard = Substitute.For<ILicenseGuard>();
        guard.HasFeature(CapabilityKeys.PdfRegistry).Returns(true);

        var gate = new LicenseFeatureGate(guard);

        Action act = () => gate.EnsureFeatureOrThrow(CapabilityKeys.PdfRegistry);
        act.Should().NotThrow();
    }

    [Fact]
    public void LicenseFeatureGate_EnsureFeatureOrThrow_ThrowsFeatureNotLicensedException_WhenDenied()
    {
        ILicenseGuard guard = Substitute.For<ILicenseGuard>();
        guard.HasFeature(CapabilityKeys.PdfDesigner).Returns(false);

        var gate = new LicenseFeatureGate(guard);

        Action act = () => gate.EnsureFeatureOrThrow(CapabilityKeys.PdfDesigner);
        act.Should().Throw<FeatureNotLicensedException>()
            .Which.CapabilityKey.Should().Be(CapabilityKeys.PdfDesigner);
    }

    // ── EnterprisePdfServiceWrapper ───────────────────────────────────────────

    [Fact]
    public async Task EnterprisePdfServiceWrapper_RenderAsync_RecordsMeteringFromExecutionContext()
    {
        IMPdfService inner = Substitute.For<IMPdfService>();
        ITenantQuotaTracker tracker = Substitute.For<ITenantQuotaTracker>();
        ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
        ISystemExecutionContext ctx = Substitute.For<ISystemExecutionContext>();
        ctx.TenantId.Returns("tenant-ctx");
        accessor.Get().Returns(ctx);

        var expected = MakeRenderResult(3, 100);
        inner.RenderAsync(Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<PdfRenderOptions>(), Arg.Any<CancellationToken>())
            .Returns(expected);

        var wrapper = new EnterprisePdfServiceWrapper(inner, tracker, accessor);
        using var ms = new MemoryStream();
        PdfRenderResult result = await wrapper.RenderAsync("<p>hi</p>", ms, new PdfRenderOptions());

        result.Should().BeSameAs(expected);
        await tracker.Received(1).IncrementUsageAsync("tenant-ctx", QuotaType.PdfRendersPerDay, 3, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EnterprisePdfServiceWrapper_RenderMultiPageAsync_FallsBackToAmbientTenantContext()
    {
        IMPdfService inner = Substitute.For<IMPdfService>();
        ITenantQuotaTracker tracker = Substitute.For<ITenantQuotaTracker>();
        var expected = MakeRenderResult(2, 200);
        inner.RenderMultiPageAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<Stream>(), Arg.Any<PdfRenderOptions>(), Arg.Any<CancellationToken>())
            .Returns(expected);

        string? previousTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = "tenant-ambient";
            var wrapper = new EnterprisePdfServiceWrapper(inner, tracker, executionContextAccessor: null);
            using var ms = new MemoryStream();

            PdfRenderResult result = await wrapper.RenderMultiPageAsync(["<p>1</p>", "<p>2</p>"], ms, new PdfRenderOptions());

            result.Should().BeSameAs(expected);
            await tracker.Received(1).IncrementUsageAsync("tenant-ambient", QuotaType.PdfRendersPerDay, 2, Arg.Any<CancellationToken>());
        }
        finally
        {
            TenantContext.CurrentTenantId = previousTenant;
        }
    }

    [Fact]
    public async Task EnterprisePdfServiceWrapper_RenderToBytesAsync_SkipsMeteringWhenNoTenant()
    {
        IMPdfService inner = Substitute.For<IMPdfService>();
        ITenantQuotaTracker tracker = Substitute.For<ITenantQuotaTracker>();
        ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
        accessor.Get().Returns((ISystemExecutionContext)null!);

        var expected = (Bytes: new byte[] { 1, 2, 3 }, Metadata: MakeRenderResult(1, 3));
        inner.RenderToBytesAsync(Arg.Any<string>(), Arg.Any<PdfRenderOptions>(), Arg.Any<CancellationToken>())
            .Returns(expected);

        string? previousTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = null;
            var wrapper = new EnterprisePdfServiceWrapper(inner, tracker, accessor);

            (byte[] bytes, PdfRenderResult metadata) = await wrapper.RenderToBytesAsync("<p>hi</p>", new PdfRenderOptions());

            bytes.Should().Equal(1, 2, 3);
            metadata.Should().BeSameAs(expected.Metadata);
            await tracker.DidNotReceive().IncrementUsageAsync(Arg.Any<string>(), Arg.Any<QuotaType>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
        }
        finally
        {
            TenantContext.CurrentTenantId = previousTenant;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EnterprisePdfServiceWrapper_SwallowsMeteringException_AndReturnsResult(bool withLogger)
    {
        IMPdfService inner = Substitute.For<IMPdfService>();
        ITenantQuotaTracker tracker = Substitute.For<ITenantQuotaTracker>();
        ISystemExecutionContextAccessor accessor = Substitute.For<ISystemExecutionContextAccessor>();
        ISystemExecutionContext ctx = Substitute.For<ISystemExecutionContext>();
        ctx.TenantId.Returns("tenant-err");
        accessor.Get().Returns(ctx);

        IMLog<EnterprisePdfServiceWrapper>? logger = withLogger ? Substitute.For<IMLog<EnterprisePdfServiceWrapper>>() : null;
        var expected = MakeRenderResult(4, 400);
        inner.RenderAsync(Arg.Any<string>(), Arg.Any<Stream>(), Arg.Any<PdfRenderOptions>(), Arg.Any<CancellationToken>())
            .Returns(expected);
        tracker.IncrementUsageAsync(Arg.Any<string>(), Arg.Any<QuotaType>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("redis down"));

        var wrapper = new EnterprisePdfServiceWrapper(inner, tracker, accessor, logger);
        using var ms = new MemoryStream();

        PdfRenderResult result = await wrapper.RenderAsync("<p>hi</p>", ms, new PdfRenderOptions());

        result.Should().BeSameAs(expected);
        if (withLogger)
        {
            logger!.Received(1).Error(Arg.Any<Exception>(), Arg.Any<string>(), Arg.Any<object?[]>());
        }
    }

    // ── PdfEnterpriseServiceExtensions ────────────────────────────────────────

    [Fact]
    public void AddPdfEnterprise_WithoutPriorPdfService_RegistersGateAndSkipsWrapper()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<ILicenseGuard>());

        services.AddPdfEnterprise();

        using ServiceProvider sp = services.BuildServiceProvider();
        sp.GetRequiredService<IFeatureGate>().Should().BeOfType<LicenseFeatureGate>();
        sp.GetService<IMPdfService>().Should().BeNull();
    }

    [Fact]
    public void AddPdfEnterprise_WrapsImplementationInstance()
    {
        var services = new ServiceCollection();
        IMPdfService inner = Substitute.For<IMPdfService>();
        services.AddSingleton(Substitute.For<ILicenseGuard>());
        services.AddSingleton(Substitute.For<ITenantQuotaTracker>());
        services.AddSingleton(inner);

        services.AddPdfEnterprise();

        using ServiceProvider sp = services.BuildServiceProvider();
        sp.GetRequiredService<IMPdfService>().Should().BeOfType<EnterprisePdfServiceWrapper>();
    }

    [Fact]
    public void AddPdfEnterprise_WrapsImplementationFactory()
    {
        var services = new ServiceCollection();
        IMPdfService inner = Substitute.For<IMPdfService>();
        services.AddSingleton(Substitute.For<ILicenseGuard>());
        services.AddSingleton(Substitute.For<ITenantQuotaTracker>());
        services.AddSingleton<IMPdfService>(_ => inner);

        services.AddPdfEnterprise();

        using ServiceProvider sp = services.BuildServiceProvider();
        sp.GetRequiredService<IMPdfService>().Should().BeOfType<EnterprisePdfServiceWrapper>();
    }

    [Fact]
    public void AddPdfEnterprise_WrapsImplementationType()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<ILicenseGuard>());
        services.AddSingleton(Substitute.For<ITenantQuotaTracker>());
        services.AddSingleton<IMPdfService, StubPdfService>();

        services.AddPdfEnterprise();

        using ServiceProvider sp = services.BuildServiceProvider();
        sp.GetRequiredService<IMPdfService>().Should().BeOfType<EnterprisePdfServiceWrapper>();
    }

    // ── PngDecoder (Enterprise) ───────────────────────────────────────────────

    [Fact]
    public void PngDecoder_NullOrInvalidSignature_Throws()
    {
        Action nullAct = () => PngDecoder.DecodeRgb(null!);
        nullAct.Should().Throw<ArgumentNullException>();

        Action shortAct = () => PngDecoder.DecodeRgb([0x89, 0x50]);
        shortAct.Should().Throw<ArgumentException>();

        Action badSigAct = () => PngDecoder.DecodeRgb([0, 1, 2, 3, 4, 5, 6, 7, 8]);
        badSigAct.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(6, 8)]  // RGBA unsupported
    [InlineData(2, 16)] // 16-bit unsupported
    public void PngDecoder_UnsupportedColorTypeOrBitDepth_ThrowsArgumentException(byte colorType, byte bitDepth)
    {
        byte[] ihdrData = BuildIhdrData(2, 2, bitDepth, colorType);
        byte[] png = BuildPngFromChunks(("IHDR", ihdrData), ("IEND", []));

        Action act = () => PngDecoder.DecodeRgb(png);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void PngDecoder_MalformedChunks_ThrowInvalidDataException()
    {
        // Truncated chunk data
        byte[] truncatedChunk =
        [
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            0x00, 0x00, 0x00, 0x20, // claims 32 bytes
            0x49, 0x48, 0x44, 0x52, // IHDR
            0x01, 0x02, 0x03, 0x04  // too short
        ];
        Action truncAct = () => PngDecoder.DecodeRgb(truncatedChunk);
        truncAct.Should().Throw<InvalidDataException>();

        // Short IHDR (< 13 bytes)
        byte[] shortIhdr = BuildPngFromChunks(("IHDR", [1, 2, 3]), ("IEND", []));
        Action shortIhdrAct = () => PngDecoder.DecodeRgb(shortIhdr);
        shortIhdrAct.Should().Throw<InvalidDataException>();

        // Missing IHDR
        byte[] noIhdr = BuildPngFromChunks(("IEND", []));
        Action noIhdrAct = () => PngDecoder.DecodeRgb(noIhdr);
        noIhdrAct.Should().Throw<InvalidDataException>();

        // Missing IDAT
        byte[] noIdat = BuildPngFromChunks(("IHDR", BuildIhdrData(1, 1, 8, 2)), ("IEND", []));
        Action noIdatAct = () => PngDecoder.DecodeRgb(noIdat);
        noIdatAct.Should().Throw<InvalidDataException>();

        // Decompressed data too short
        byte[] shortZlib = CompressZlib([0, 1, 2]); // 2x2 needs 14 bytes
        byte[] tooShort = BuildPngFromChunks(("IHDR", BuildIhdrData(2, 2, 8, 2)), ("IDAT", shortZlib), ("IEND", []));
        Action tooShortAct = () => PngDecoder.DecodeRgb(tooShort);
        tooShortAct.Should().Throw<InvalidDataException>();

        // Unknown filter type (5)
        byte[] badFilterZlib = CompressZlib([5, 10, 20, 30]);
        byte[] badFilter = BuildPngFromChunks(("IHDR", BuildIhdrData(1, 1, 8, 2)), ("IDAT", badFilterZlib), ("IEND", []));
        Action badFilterAct = () => PngDecoder.DecodeRgb(badFilter);
        badFilterAct.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void PngDecoder_DecodesAllFiveFilterTypesAndAncillaryChunks()
    {
        // Build a 3x5 8-bit RGB image where each row uses a different PNG filter (0..4):
        // Row 0: Filter 0 (None)
        // Row 1: Filter 1 (Sub)
        // Row 2: Filter 2 (Up)
        // Row 3: Filter 3 (Average)
        // Row 4: Filter 4 (Paeth) — values chosen so PaethPredictor returns a, b, and c across pixels!
        const int width = 3;
        const int height = 5;
        int stride = width * 3;
        byte[][] expectedRows =
        [
            [10, 20, 30, 40, 50, 60, 70, 80, 90],          // Row 0
            [15, 25, 35, 55, 65, 75, 100, 110, 120],       // Row 1
            [20, 30, 40, 60, 70, 80, 110, 120, 130],       // Row 2
            [30, 40, 50, 80, 90, 100, 140, 150, 160],      // Row 3 (prev row for Paeth)
            [30, 10, 200, 220, 10, 5, 50, 200, 10],        // Row 4
        ];

        // Construct Paeth-friendly Row 3 and Row 4 so all 3 branches of PaethPredictor trigger:
        // pixel 0 (i < 3): a=0, b=prev[i], c=0 => p=b => pb=0 <= pc => returns b
        // pixel 1:
        //   ch0: a=30, b=80, c=30 => p=80 => pa=50, pb=0, pc=50 => returns b
        //   ch1: a=10, b=90, c=40 => p=60 => pa=50, pb=30, pc=20 => pc < pb and pc < pa => returns c!
        //   ch2: a=200, b=100, c=50 => p=250 => pa=50, pb=150, pc=200 => pa <= pb && pa <= pc => returns a!
        using var filteredMs = new MemoryStream();
        byte[] prev = new byte[stride];
        for (int y = 0; y < height; y++)
        {
            byte filter = (byte)y;
            filteredMs.WriteByte(filter);
            byte[] row = expectedRows[y];
            for (int i = 0; i < stride; i++)
            {
                int a = i >= 3 ? row[i - 3] : 0;
                int b = prev[i];
                int c = i >= 3 ? prev[i - 3] : 0;
                byte pred = filter switch
                {
                    0 => 0,
                    1 => (byte)a,
                    2 => (byte)b,
                    3 => (byte)((a + b) / 2),
                    4 => (byte)ExpectedPaeth(a, b, c),
                    _ => 0
                };
                filteredMs.WriteByte((byte)(row[i] - pred));
            }

            prev = row;
        }

        byte[] compressed = CompressZlib(filteredMs.ToArray());
        // Split IDAT across two chunks + add an ancillary tEXt chunk to cover switch default + loop continuation
        int half = compressed.Length / 2;
        byte[] png = BuildPngFromChunks(
            ("IHDR", BuildIhdrData(width, height, 8, 2)),
            ("tEXt", "comment\0ok"u8.ToArray()),
            ("IDAT", compressed[..half]),
            ("IDAT", compressed[half..]),
            ("IEND", []));

        (byte[] rgb, int w, int h) = PngDecoder.DecodeRgb(png);

        w.Should().Be(width);
        h.Should().Be(height);
        rgb.Length.Should().Be(width * height * 3);
        for (int y = 0; y < height; y++)
        {
            rgb.AsSpan(y * stride, stride).ToArray().Should().Equal(expectedRows[y]);
        }
    }

    [Fact]
    public void PngDecoder_DecodesPngWithoutIendChunk()
    {
        byte[] compressed = CompressZlib([0, 12, 34, 56]);
        byte[] png = BuildPngFromChunks(
            ("IHDR", BuildIhdrData(1, 1, 8, 2)),
            ("IDAT", compressed));

        (byte[] rgb, int w, int h) = PngDecoder.DecodeRgb(png);
        w.Should().Be(1);
        h.Should().Be(1);
        rgb.Should().Equal(12, 34, 56);
    }

    // ── SsimScorer additional branches ────────────────────────────────────────

    [Fact]
    public void SsimScorer_BufferAMismatch_ThrowsArgumentException()
    {
        byte[] tooShort = new byte[8 * 8 * 3 - 3];
        byte[] valid = new byte[8 * 8 * 3];

        Action act = () => SsimScorer.Compare(tooShort, valid, 8, 8);
        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(4, 4)]
    [InlineData(4, 10)]
    [InlineData(10, 4)]
    public void SsimScorer_SmallerThanWindow_UsesClippedSingleWindow(int width, int height)
    {
        byte[] buf = new byte[width * height * 3];
        for (int i = 0; i < buf.Length; i++) buf[i] = (byte)(i % 251);

        double score = SsimScorer.Compare(buf, buf, width, height);
        score.Should().Be(1.0);
    }

    // ── HttpPdfTemplateRegistry additional branches ───────────────────────────

    [Fact]
    public async Task HttpPdfTemplateRegistry_AppliesBearerToken_WhenFactoryReturnsNonEmptyToken()
    {
        string? capturedAuth = null;
        var client = new HttpClient(new DelegateHandler((req, _) =>
        {
            capturedAuth = req.Headers.Authorization?.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new HttpPdfTemplateRegistry.TemplateDescriptorDto("t1", "Name", "v1", null))
            };
        }))
        { BaseAddress = new Uri("https://cp.local/") };

        var options = new PdfTemplateRegistryOptions
        {
            AccessTokenFactory = _ => Task.FromResult<string?>("secret-token")
        };
        var registry = new HttpPdfTemplateRegistry(new FactoryStub(client), options);

        TemplateDescriptor? desc = await registry.LookupAsync("t1");

        capturedAuth.Should().Be("Bearer secret-token");
        desc.Should().NotBeNull();
        desc!.Tags.Should().BeEmpty();
    }

    [Fact]
    public async Task HttpPdfTemplateRegistry_SkipsAuthHeader_WhenFactoryReturnsBlank()
    {
        string? capturedAuth = "unset";
        var client = new HttpClient(new DelegateHandler((req, _) =>
        {
            capturedAuth = req.Headers.Authorization?.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("null", Encoding.UTF8, "application/json")
            };
        }))
        { BaseAddress = new Uri("https://cp.local/") };

        var options = new PdfTemplateRegistryOptions
        {
            AccessTokenFactory = _ => Task.FromResult<string?>("   ")
        };
        var registry = new HttpPdfTemplateRegistry(new FactoryStub(client), options);

        TemplateDescriptor? desc = await registry.LookupAsync("t1");

        capturedAuth.Should().BeNull();
        desc.Should().BeNull();
    }

    [Fact]
    public async Task HttpPdfTemplateRegistry_ResolveAsync_HandlesNotFound_NullDto_NullContent_AndInvalidBase64()
    {
        // 404
        var notFoundRegistry = CreateRegistry((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound));
        (await notFoundRegistry.ResolveAsync("t1", "v1")).Should().BeNull();

        // null JSON body
        var nullDtoRegistry = CreateRegistry((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("null", Encoding.UTF8, "application/json")
        });
        (await nullDtoRegistry.ResolveAsync("t1", "v1")).Should().BeNull();

        // null ContentBase64 -> empty bytes + verify TemplateVersion record properties
        DateTimeOffset published = DateTimeOffset.UtcNow;
        var emptyContentRegistry = CreateRegistry((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new HttpPdfTemplateRegistry.TemplateVersionDto("t1", "v1", "text/html", null, published))
        });
        TemplateVersion? tv = await emptyContentRegistry.ResolveAsync("t1", "v1");
        tv.Should().NotBeNull();
        tv!.TemplateId.Should().Be("t1");
        tv.PublishedAt.Should().Be(published);
        tv.Content.IsEmpty.Should().BeTrue();

        // invalid base64 with and without logger
        IMLog<HttpPdfTemplateRegistry> logger = Substitute.For<IMLog<HttpPdfTemplateRegistry>>();
        var badBase64WithLogger = CreateRegistry((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new HttpPdfTemplateRegistry.TemplateVersionDto("t1", "v1", "text/html", "!!!not-base64!!!", published))
        }, logger);
        (await badBase64WithLogger.ResolveAsync("t1", "v1")).Should().BeNull();
        logger.Received(1).Error(Arg.Any<Exception>(), Arg.Any<string>(), Arg.Any<object?[]>());

        var badBase64NoLogger = CreateRegistry((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new HttpPdfTemplateRegistry.TemplateVersionDto("t1", "v1", "text/html", "!!!not-base64!!!", published))
        });
        (await badBase64NoLogger.ResolveAsync("t1", "v1")).Should().BeNull();
    }

    // ── PdfTemplateHotReload additional branches ──────────────────────────────

    [Fact]
    public async Task HotReload_EmitsDeleted_WhenTemplateDisappears()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int call = 0;
        IMPdfTemplateRegistry registry = Substitute.For<IMPdfTemplateRegistry>();
        registry.LookupAsync("t1", Arg.Any<CancellationToken>()).Returns(_ =>
        {
            call++;
            if (call == 1)
                return Task.FromResult<TemplateDescriptor?>(new TemplateDescriptor("t1", "Doc", "v1", []));
            cts.Cancel();
            return Task.FromResult<TemplateDescriptor?>(null);
        });

        var observer = new CaptureObserver();
        var hot = new PdfTemplateHotReload(registry, observer,
            new PdfTemplateHotReloadOptions { PollInterval = TimeSpan.Zero, TemplateIds = ["t1"] });

        await hot.StartAsync(cts.Token);

        observer.Changes.Should().ContainSingle();
        observer.Changes[0].TemplateId.Should().Be("t1");
        observer.Changes[0].ChangeKind.Should().Be(TemplateChangeKind.Deleted);
        observer.Changes[0].NewVersion.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HotReload_HandlesTransientLookupErrors_AndObserverExceptions(bool withLogger)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int call = 0;
        IMPdfTemplateRegistry registry = Substitute.For<IMPdfTemplateRegistry>();
        registry.LookupAsync("t1", Arg.Any<CancellationToken>()).Returns(_ =>
        {
            call++;
            if (call == 1)
                return Task.FromResult<TemplateDescriptor?>(new TemplateDescriptor("t1", "Doc", "v1", []));
            if (call == 2)
                throw new InvalidOperationException("transient network error");
            if (call == 3)
                return Task.FromResult<TemplateDescriptor?>(new TemplateDescriptor("t1", "Doc", "v2", []));
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });

        IAsyncObserver<TemplateChange> observer = Substitute.For<IAsyncObserver<TemplateChange>>();
        observer.OnNextAsync(Arg.Any<TemplateChange>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask>(_ => throw new InvalidOperationException("observer next boom"));
        observer.OnCompletedAsync(Arg.Any<CancellationToken>())
            .Returns<ValueTask>(_ => throw new InvalidOperationException("observer complete boom"));

        IMLog<PdfTemplateHotReload>? logger = withLogger ? Substitute.For<IMLog<PdfTemplateHotReload>>() : null;
        var hot = new PdfTemplateHotReload(registry, observer,
            new PdfTemplateHotReloadOptions { PollInterval = TimeSpan.Zero, TemplateIds = ["t1"] },
            logger);

        await hot.StartAsync(cts.Token);

        await observer.Received(1).OnNextAsync(Arg.Any<TemplateChange>(), Arg.Any<CancellationToken>());
        await observer.Received(1).OnCompletedAsync(CancellationToken.None);
        if (withLogger)
        {
            logger!.Received(1).Warn(Arg.Any<string>(), Arg.Any<object?[]>());
            logger!.Received(2).Error(Arg.Any<Exception>(), Arg.Any<string>(), Arg.Any<object?[]>());
        }
    }

    [Fact]
    public async Task HotReload_CancelsMidTemplateLoop_AndDuringPollDelay()
    {
        // Case 1: cancel mid-loop between t1 and t2
        using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        IMPdfTemplateRegistry registry1 = Substitute.For<IMPdfTemplateRegistry>();
        registry1.LookupAsync("t1", Arg.Any<CancellationToken>()).Returns(_ =>
        {
            cts1.Cancel();
            return Task.FromResult<TemplateDescriptor?>(new TemplateDescriptor("t1", "Doc", "v1", []));
        });
        var observer1 = new CaptureObserver();
        var hot1 = new PdfTemplateHotReload(registry1, observer1,
            new PdfTemplateHotReloadOptions { PollInterval = TimeSpan.FromMinutes(1), TemplateIds = ["t1", "t2"] });

        await hot1.StartAsync(cts1.Token);

        await registry1.DidNotReceive().LookupAsync("t2", Arg.Any<CancellationToken>());
        observer1.Completed.Should().BeTrue();

        // Case 2: cancel during Task.Delay
        using var cts2 = new CancellationTokenSource();
        IMPdfTemplateRegistry registry2 = Substitute.For<IMPdfTemplateRegistry>();
        var observer2 = new CaptureObserver();
        var hot2 = new PdfTemplateHotReload(registry2, observer2,
            new PdfTemplateHotReloadOptions { PollInterval = TimeSpan.FromSeconds(30), TemplateIds = [] });

        Task runTask = hot2.StartAsync(cts2.Token);
        cts2.CancelAfter(TimeSpan.FromMilliseconds(20));
        await runTask;

        observer2.Completed.Should().BeTrue();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static HttpPdfTemplateRegistry CreateRegistry(
        Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler,
        IMLog<HttpPdfTemplateRegistry>? logger = null)
    {
        var client = new HttpClient(new DelegateHandler(handler)) { BaseAddress = new Uri("https://cp.local/") };
        return new HttpPdfTemplateRegistry(new FactoryStub(client), options: null, logger: logger);
    }

    private static byte[] BuildIhdrData(int width, int height, byte bitDepth, byte colorType)
    {
        byte[] data = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(0, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4, 4), (uint)height);
        data[8] = bitDepth;
        data[9] = colorType;
        return data;
    }

    private static byte[] BuildPngFromChunks(params (string Type, byte[] Data)[] chunks)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        foreach ((string type, byte[] data) in chunks)
        {
            byte[] lenBuf = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(lenBuf, (uint)data.Length);
            ms.Write(lenBuf);
            ms.Write(Encoding.ASCII.GetBytes(type));
            ms.Write(data);
            ms.Write([0, 0, 0, 0]); // dummy CRC
        }
        return ms.ToArray();
    }

    private static byte[] CompressZlib(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionMode.Compress, leaveOpen: true))
        {
            zlib.Write(raw);
        }
        return ms.ToArray();
    }

    private static int ExpectedPaeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        if (pb <= pc) return b;
        return c;
    }

    private static PdfRenderResult MakeRenderResult(int pageCount, long byteCount)
        => new(pageCount, byteCount, TimeSpan.Zero, "owned", "legacy", []);

    private sealed class StubPdfService : IMPdfService
    {
        public Task<PdfRenderResult> RenderAsync(string html, Stream destination, PdfRenderOptions options, CancellationToken cancellationToken = default)
            => Task.FromResult(MakeRenderResult(1, 0));

        public Task<PdfRenderResult> RenderMultiPageAsync(IReadOnlyList<string> htmlPages, Stream destination, PdfRenderOptions options, CancellationToken cancellationToken = default)
            => Task.FromResult(MakeRenderResult(htmlPages.Count, 0));

        public Task<(byte[] Bytes, PdfRenderResult Metadata)> RenderToBytesAsync(string html, PdfRenderOptions options, CancellationToken cancellationToken = default)
            => Task.FromResult((Array.Empty<byte>(), MakeRenderResult(1, 0)));
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(fn(request, cancellationToken));
    }

    private sealed class FactoryStub(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class CaptureObserver : IAsyncObserver<TemplateChange>
    {
        public List<TemplateChange> Changes { get; } = [];
        public bool Completed { get; private set; }

        public ValueTask OnNextAsync(TemplateChange value, CancellationToken cancellationToken = default)
        {
            Changes.Add(value);
            return ValueTask.CompletedTask;
        }

        public ValueTask OnErrorAsync(Exception error, CancellationToken cancellationToken = default)
            => ValueTask.CompletedTask;

        public ValueTask OnCompletedAsync(CancellationToken cancellationToken = default)
        {
            Completed = true;
            return ValueTask.CompletedTask;
        }
    }
}
