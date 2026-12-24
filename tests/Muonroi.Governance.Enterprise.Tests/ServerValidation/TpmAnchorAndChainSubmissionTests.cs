using Microsoft.Extensions.Logging;
using Muonroi.Governance.ServerValidation;

namespace Muonroi.Governance.Enterprise.Tests.ServerValidation;

public sealed class TpmAnchorAndChainSubmissionTests : IDisposable
{
    private readonly string _tempDir;

    public TpmAnchorAndChainSubmissionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "muonroi-tpm-chain-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    #region TpmAnchor

    [Fact]
    public void TpmAnchor_ProtectAndUnprotect_HandlesWhitespaceRoundTripAndInvalidCiphertext()
    {
        TpmAnchor anchor = new();
        anchor.Should().NotBeNull();

        TpmAnchor.Protect("").Should().Be("");
        TpmAnchor.Protect("   ").Should().Be("   ");
        TpmAnchor.Unprotect("").Should().Be("");
        TpmAnchor.Unprotect("   ").Should().Be("   ");

        const string secret = "enterprise-license-secret-payload";
        string protectedText = TpmAnchor.Protect(secret);
        if (OperatingSystem.IsWindows())
        {
            protectedText.Should().NotBe(secret);
        }

        string unprotected = TpmAnchor.Unprotect(protectedText);
        unprotected.Should().Be(secret);

        // Invalid base64 / tampered ciphertext falls back to returning input string
        TpmAnchor.Unprotect("not-valid-base64!!!").Should().Be("not-valid-base64!!!");
        string fakeBase64 = Convert.ToBase64String([1, 2, 3, 4, 5]);
        TpmAnchor.Unprotect(fakeBase64).Should().Be(fakeBase64);
    }

    #endregion

    #region ChainSubmissionHostedService

    [Fact]
    public async Task ChainSubmissionHostedService_WhenServerValidationDisabled_ReturnsImmediately()
    {
        ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
        LicenseConfigs configs = new() { EnableServerValidation = false };
        IMLog<ChainSubmissionHostedService> logger = Substitute.For<IMLog<ChainSubmissionHostedService>>();

        ChainSubmissionHostedService svc = new(sp, configs, logger);
        await svc.StartAsync(CancellationToken.None);
        await Task.Delay(50);
        await svc.StopAsync(CancellationToken.None);

        logger.Received().Log(
            LogLevel.Information,
            Arg.Any<EventId>(),
            Arg.Any<object>(),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task ChainSubmissionHostedService_WhenFeatureNotLicensedViaState_SkipsTickAndStops()
    {
        using CancellationTokenSource cts = new();
        int ticks = 0;
        TaskCompletionSource firstTick = new(TaskCreationOptions.RunContinuationsAsynchronously);

        ServiceCollection services = new();
        IServiceProvider sp = services.BuildServiceProvider();
        LicenseConfigs configs = new()
        {
            EnableServerValidation = true,
            ChainSubmissionIntervalMinutes = 0
        };
        IMLog<ChainSubmissionHostedService> logger = Substitute.For<IMLog<ChainSubmissionHostedService>>();
        logger.When(l => l.Log(
            LogLevel.Debug,
            Arg.Any<EventId>(),
            Arg.Any<object>(),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>())).Do(_ =>
        {
            if (Interlocked.Increment(ref ticks) >= 1)
            {
                firstTick.TrySetResult();
                cts.Cancel();
            }
        });

        ChainSubmissionHostedService svc = new(sp, configs, logger, LicenseState.CreateFree());
        await svc.StartAsync(cts.Token);
        await firstTick.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await svc.StopAsync(CancellationToken.None);

        ticks.Should().BeGreaterOrEqualTo(1);
    }

    [Fact]
    public async Task ChainSubmissionHostedService_WhenLicenseGuardThrows_SkipsTick()
    {
        using CancellationTokenSource cts = new();
        int guardCalls = 0;

        ILicenseGuard guard = Substitute.For<ILicenseGuard>();
        guard.When(g => g.EnsureFeature(FreeTierFeatures.Premium.AuditTrail)).Do(_ =>
        {
            if (Interlocked.Increment(ref guardCalls) >= 1)
            {
                cts.Cancel();
            }

            throw new MForbiddenException("no audit trail");
        });

        ServiceCollection services = new();
        services.AddSingleton(guard);
        using ServiceProvider sp = services.BuildServiceProvider();

        LicenseConfigs configs = new()
        {
            EnableServerValidation = true,
            ChainSubmissionIntervalMinutes = 0
        };

        ChainSubmissionHostedService svc = new(sp, configs, Substitute.For<IMLog<ChainSubmissionHostedService>>());
        await svc.StartAsync(cts.Token);
        await Task.Delay(100);
        await svc.StopAsync(CancellationToken.None);

        guardCalls.Should().BeGreaterOrEqualTo(1);
    }

    [Fact]
    public async Task ChainSubmissionHostedService_SubmitsEntriesAcrossTenantsAndHandlesEmptyAndErrors()
    {
        using CancellationTokenSource cts = new();
        int callCount = 0;

        LicenseConfigs configs = new()
        {
            EnableServerValidation = true,
            ChainSubmissionIntervalMinutes = 0,
            ChainSubmissionBatchSize = 50,
            LicenseFilePath = Path.Combine(_tempDir, "license.json")
        };

        IHostEnvironment env = Substitute.For<IHostEnvironment>();
        env.ContentRootPath.Returns(_tempDir);
        LicenseStore licenseStore = new(env, configs, new MJsonSerializeService());
        licenseStore.Save(new LicensePayload { LicenseId = "LIC-1", ServerNonce = "n0" });

        IHttpClientFactory httpFactory = Substitute.For<IHttpClientFactory>();
        httpFactory.CreateClient("LicenseServer").Returns(_ => new HttpClient(new OkHandler())
        {
            BaseAddress = new Uri("https://license.muonroi.com")
        });

        LicenseState entState = new()
        {
            IsValid = true,
            Tier = LicenseTier.Enterprise,
            Payload = new LicensePayload
            {
                LicenseId = "LIC-1",
                AllowedFeatures = [FreeTierFeatures.Premium.AuditTrail]
            }
        };

        ChainSubmitter submitter = new(configs, httpFactory, null, entState, null);
        NonceRotator rotator = new(configs, submitter, licenseStore);

        IFingerprintChainStore chainStore = Substitute.For<IFingerprintChainStore>();
        // Call 1: empty partitions -> defaults to HostPartition, empty entries -> continues
        // Call 2: one tenant with entries -> calls RotateAsync and stores sequence
        // Call 3: throws exception -> caught and logged, then cancels
        chainStore.GetTenantPartitions().Returns(
            _ =>
            {
                int n = Interlocked.Increment(ref callCount);
                if (n == 1)
                {
                    return Array.Empty<string>();
                }

                if (n == 2)
                {
                    return new[] { "tenant-1", "tenant-empty" };
                }

                cts.Cancel();
                throw new InvalidOperationException("boom");
            });

        chainStore.GetRecentEntries(Arg.Any<int>(), Arg.Any<long>(), "tenant-1")
            .Returns([new FingerprintChainEntry { Sequence = 5, TenantId = "tenant-1" }]);
        chainStore.GetRecentEntries(Arg.Any<int>(), Arg.Any<long>(), "tenant-empty")
            .Returns(Array.Empty<FingerprintChainEntry>());
        chainStore.GetRecentEntries(Arg.Any<int>(), Arg.Any<long>(), AuditTrailTenantPartition.HostPartition)
            .Returns(Array.Empty<FingerprintChainEntry>());

        ILicenseGuard guard = Substitute.For<ILicenseGuard>();
        ServiceCollection services = new();
        services.AddSingleton(guard);
        services.AddSingleton(chainStore);
        services.AddSingleton(rotator);
        using ServiceProvider sp = services.BuildServiceProvider();

        IMLog<ChainSubmissionHostedService> logger = Substitute.For<IMLog<ChainSubmissionHostedService>>();
        ChainSubmissionHostedService svc = new(sp, configs, logger, entState);

        await svc.StartAsync(cts.Token);
        await Task.Delay(200);
        await svc.StopAsync(CancellationToken.None);

        callCount.Should().BeGreaterOrEqualTo(3);
        logger.Received().Log(
            LogLevel.Error,
            Arg.Any<EventId>(),
            Arg.Any<object>(),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    private sealed class OkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new ChainSubmissionResponse { Accepted = true, NewNonce = "n1" })
            });
        }
    }

    #endregion
}
