using Muonroi.Governance.License;
using Muonroi.Pdf.Enterprise.Extensions;
using Muonroi.Pdf.Enterprise.Imaging;
using Muonroi.Pdf.Enterprise.Metering;
using Muonroi.Quota.Abstractions;

namespace Muonroi.Pdf.Tests.Enterprise;

/// <summary>
/// Regression tests for the 2026-12 market-gap fixes: DI captive dependencies,
/// gate enforcement, registry caching/validation, hot-reload redelivery,
/// PNG hardening, and SSIM small-image coverage.
/// </summary>
public sealed class EnterpriseGapFixTests
{
    private sealed class DenyGate : IFeatureGate
    {
        public bool IsEnabled(string capabilityKey) => false;
        public void EnsureFeatureOrThrow(string capabilityKey)
            => throw new FeatureNotLicensedException(capabilityKey);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(respond(request));
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
            => new(handler, disposeHandler: false) { BaseAddress = new Uri("http://registry.test/") };
    }

    private static HttpResponseMessage Json<T>(T value)
        => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

    [Fact]
    public async Task Registry_DenyGate_ThrowsFeatureNotLicensed()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var registry = new HttpPdfTemplateRegistry(new StubFactory(handler), featureGate: new DenyGate());
        var act = async () => await registry.LookupAsync("invoice");
        await act.Should().ThrowAsync<FeatureNotLicensedException>();
        handler.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Registry_EmptyContent_ThrowsTypedException_NotEmptySuccess()
    {
        var handler = new StubHandler(_ => Json(
            new HttpPdfTemplateRegistry.TemplateVersionDto("t1", "v1", "text/html", null, DateTimeOffset.UnixEpoch)));
        var registry = new HttpPdfTemplateRegistry(new StubFactory(handler));
        var act = async () => await registry.ResolveAsync("t1", "v1");
        await act.Should().ThrowAsync<PdfTemplateRegistryException>();
    }

    [Fact]
    public async Task Registry_InvalidBase64_ThrowsTypedException_NotNull()
    {
        var handler = new StubHandler(_ => Json(
            new HttpPdfTemplateRegistry.TemplateVersionDto("t1", "v1", "text/html", "!!!not-base64!!!", DateTimeOffset.UnixEpoch)));
        var registry = new HttpPdfTemplateRegistry(new StubFactory(handler));
        var act = async () => await registry.ResolveAsync("t1", "v1");
        await act.Should().ThrowAsync<PdfTemplateRegistryException>();
    }

    [Fact]
    public async Task Registry_ServerError_ThrowsTypedExceptionWithStatus()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("boom")
        });
        var registry = new HttpPdfTemplateRegistry(new StubFactory(handler));
        var act = async () => await registry.LookupAsync("t1");
        (await act.Should().ThrowAsync<PdfTemplateRegistryException>())
            .Which.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
    }

    [Fact]
    public async Task Registry_VersionedResolve_IsCached()
    {
        byte[] payload = "<html>hi</html>"u8.ToArray();
        var handler = new StubHandler(_ => Json(
            new HttpPdfTemplateRegistry.TemplateVersionDto("t1", "v1", "text/html",
                Convert.ToBase64String(payload), DateTimeOffset.UnixEpoch)));
        var registry = new HttpPdfTemplateRegistry(new StubFactory(handler));
        await registry.ResolveAsync("t1", "v1");
        await registry.ResolveAsync("t1", "v1");
        handler.Calls.Should().Be(1);
    }

    [Fact]
    public void AddPdfEnterprise_WithoutInnerService_FailsFast()
    {
        var services = new ServiceCollection();
        Action act = () => services.AddPdfEnterprise();
        act.Should().Throw<InvalidOperationException>().WithMessage("*AddPdf()*");
    }

    [Fact]
    public void AddPdfEnterprise_Twice_DoesNotDoubleWrap()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IMPdfService>(Substitute.For<IMPdfService>());
        services.AddSingleton(new LicenseState { IsValid = true, Tier = LicenseTier.Enterprise, Features = ["*"] });
        services.AddSingleton<LicenseRuntimeStatus>();
        services.AddPdfEnterprise();
        services.AddPdfEnterprise();
        using ServiceProvider sp = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        sp.GetRequiredService<IMPdfService>().Should().BeOfType<EnterprisePdfServiceWrapper>();
        sp.GetRequiredService<IMPdfTemplateRegistry>().Should().BeOfType<HttpPdfTemplateRegistry>();
        sp.GetRequiredService<IFeatureGate>().IsEnabled(CapabilityKeys.PdfRegistry).Should().BeTrue();
    }

    [Fact]
    public void HotReload_ZeroPollInterval_Rejected()
    {
        Action act = () => _ = new PdfTemplateHotReload(
            Substitute.For<IMPdfTemplateRegistry>(),
            Substitute.For<IAsyncObserver<TemplateChange>>(),
            new PdfTemplateHotReloadOptions { PollInterval = TimeSpan.Zero });
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task HotReload_ObserverThrows_ChangeIsRedelivered()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int lookups = 0;
        var registry = Substitute.For<IMPdfTemplateRegistry>();
        registry.LookupAsync("t1", Arg.Any<CancellationToken>()).Returns(_ =>
        {
            lookups++;
            string version = lookups == 1 ? "v1" : "v2";
            return Task.FromResult<TemplateDescriptor?>(
                new TemplateDescriptor("t1", "T", version, []));
        });
        int deliveries = 0;
        var observer = Substitute.For<IAsyncObserver<TemplateChange>>();
        observer.OnNextAsync(Arg.Any<TemplateChange>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                deliveries++;
                if (deliveries == 1)
                    throw new InvalidOperationException("observer boom");
                cts.Cancel();
                return ValueTask.CompletedTask;
            });
        var hot = new PdfTemplateHotReload(registry, observer,
            new PdfTemplateHotReloadOptions { PollInterval = TimeSpan.FromMilliseconds(1), TemplateIds = ["t1"] });
        await hot.StartAsync(cts.Token);
        deliveries.Should().BeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public void Ssim_WideShortImage_ComparesFullWidth()
    {
        const int width = 64, height = 4;
        byte[] a = new byte[width * height * 3];
        byte[] b = new byte[width * height * 3];
        Array.Fill(a, (byte)200);
        Array.Fill(b, (byte)200);
        // Differ only in columns 32..63 — previously ignored entirely.
        for (int y = 0; y < height; y++)
            for (int x = 32; x < width; x++)
                b[(y * width + x) * 3] = 0;
        SsimScorer.Compare(a, b, width, height).Should().BeLessThan(1.0);
    }

    [Fact]
    public void Ssim_ZeroDimensions_Throws()
    {
        Action act = () => SsimScorer.Compare([], [], 0, 0);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void PngDecoder_Interlaced_Rejected()
    {
        byte[] png = BuildPng(width: 1, height: 1, interlace: 1, idatPayload: [0, 10, 20, 30]);
        Action act = () => PngDecoder.DecodeRgb(png);
        act.Should().Throw<ArgumentException>().WithMessage("*Interlaced*");
    }

    [Fact]
    public void PngDecoder_OversizedChunkLength_Rejected()
    {
        byte[] png = BuildPng(width: 1, height: 1, interlace: 0, idatPayload: [0, 10, 20, 30]);
        // Corrupt IDAT chunk length to 0xFFFFFFFF.
        int idat = IndexOf(png, "IDAT"u8);
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(idat - 4, 4), 0xFFFFFFFF);
        Action act = () => PngDecoder.DecodeRgb(png);
        act.Should().Throw<InvalidDataException>();
    }

    private static int IndexOf(byte[] haystack, ReadOnlySpan<byte> needle)
    {
        for (int i = 0; i + needle.Length <= haystack.Length; i++)
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle)) return i;
        return -1;
    }

    private static byte[] BuildPng(int width, int height, byte interlace, byte[] idatPayload)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        void Chunk(string type, byte[] data)
        {
            Span<byte> len = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
            ms.Write(len);
            ms.Write(Encoding.ASCII.GetBytes(type));
            ms.Write(data);
            ms.Write(new byte[4]); // CRC ignored by decoder
        }
        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(0, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4, 4), (uint)height);
        ihdr[8] = 8; ihdr[9] = 2; ihdr[12] = interlace;
        Chunk("IHDR", ihdr);
        using var zlib = new MemoryStream();
        zlib.Write([0x78, 0x9C]);
        using (var deflate = new DeflateStream(zlib, CompressionMode.Compress, leaveOpen: true))
            deflate.Write(idatPayload);
        Chunk("IDAT", zlib.ToArray());
        Chunk("IEND", []);
        return ms.ToArray();
    }
}
