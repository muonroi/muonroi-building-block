using System.Diagnostics;
using System.Net.Sockets;
using System.Text;

namespace Muonroi.Governance.Enterprise.Tests.ServerValidation;

[Collection("EnvVarSequential")]
public sealed class ChainSubmitterExpandedTests : IDisposable
{
    private readonly string _tempDir;

    public ChainSubmitterExpandedTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "muonroi-chain-sub-exp", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static LicenseState CreateEnterpriseState(bool withAuditTrail = true) => new()
    {
        IsValid = true,
        Tier = LicenseTier.Enterprise,
        Payload = new LicensePayload
        {
            LicenseId = "LIC-CS",
            AllowedFeatures = withAuditTrail ? [FreeTierFeatures.Premium.AuditTrail] : []
        }
    };

    private static LicenseConfigs CreateDevConfigs()
    {
        LicenseConfigs cfg = new()
        {
            EnforcementMode = LicenseEnforcementMode.Development,
            LicenseFilePath = "LIC-CS"
        };
        cfg.Enterprise.TrustedLicenseServerHosts = ["license.muonroi.com"];
        return cfg;
    }

    [Fact]
    public async Task SubmitAsync_TenantResolutionAndEmptyEntries_Covered()
    {
        using ActivityListener listener = new()
        {
            ShouldListenTo = s => s.Name == AuditTrailRuntimeTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);

        ChainSubmitter submitter = new(CreateDevConfigs(), Substitute.For<IHttpClientFactory>(), Substitute.For<IMLog<ChainSubmitter>>(), CreateEnterpriseState());

        // Null / empty entries -> Accepted=true
        (await submitter.SubmitAsync(null!, "t1")).Accepted.Should().BeTrue();
        (await submitter.SubmitAsync([], "t1")).Accepted.Should().BeTrue();

        // Mixed tenants when tenantId is null -> rejected
        ChainSubmissionResponse mixed = await submitter.SubmitAsync(
        [
            new FingerprintChainEntry { Sequence = 1, TenantId = "t1" },
            new FingerprintChainEntry { Sequence = 2, TenantId = "t2" }
        ], null);
        mixed.Accepted.Should().BeFalse();
        mixed.Error.Should().Contain("mixed tenant");

        // Mismatched tenant when tenantId specified -> rejected
        ChainSubmissionResponse mismatch = await submitter.SubmitAsync(
            [new FingerprintChainEntry { Sequence = 1, TenantId = "t2" }],
            "t1");
        mismatch.Accepted.Should().BeFalse();
        mismatch.Error.Should().Contain("do not match");
    }

    [Fact]
    public async Task SubmitAsync_EnterpriseRemoteTrustAndDomainVerification_AllBranchesCovered()
    {
        string? origEnv = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        try
        {
            LicenseState ent = CreateEnterpriseState();

            // 1. Enterprise Production fail-closed: certificate pinning disabled -> blocked
            LicenseConfigs prodCfg = new() { EnforcementMode = LicenseEnforcementMode.Production };
            prodCfg.Enterprise.EnableSecureDefaults = true;
            prodCfg.Enterprise.AllowEndpointTrustBypassInProduction = false;
            prodCfg.Enterprise.RequireCertificatePinningInProduction = true;
            prodCfg.Online.EnableCertificatePinning = false;
            ChainSubmitter subNoPin = new(prodCfg, Substitute.For<IHttpClientFactory>(), Substitute.For<IMLog<ChainSubmitter>>(), ent);
            ChainSubmissionResponse r1 = await subNoPin.SubmitAsync([new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }], "t1");
            r1.Accepted.Should().BeFalse();
            r1.Error.Should().Contain("certificate pinning");

            // 2. Pinning enabled but no thumbprint material -> blocked
            prodCfg.Online.EnableCertificatePinning = true;
            prodCfg.Online.ExpectedCertificateThumbprint = "";
            prodCfg.Online.TrustedCertificateThumbprints = [];
            ChainSubmissionResponse r2 = await subNoPin.SubmitAsync([new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }], "t1");
            r2.Accepted.Should().BeFalse();
            r2.Error.Should().Contain("ExpectedCertificateThumbprint");

            // 3. Pinning material present, untrusted host -> fails trusted endpoint check
            prodCfg.Online.ExpectedCertificateThumbprint = "THUMB123";
            prodCfg.Enterprise.RequireTrustedEndpointInProduction = true;
            prodCfg.Enterprise.TrustedLicenseServerHosts = ["license.muonroi.com"];
            IHttpClientFactory untrustedHttp = Substitute.For<IHttpClientFactory>();
            untrustedHttp.CreateClient("LicenseServer").Returns(_ => new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)))
            {
                BaseAddress = new Uri("https://evil.example.com")
            });
            ChainSubmitter subUntrustedProd = new(prodCfg, untrustedHttp, Substitute.For<IMLog<ChainSubmitter>>(), ent);
            ChainSubmissionResponse r3 = await subUntrustedProd.SubmitAsync([new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }], "t1");
            r3.Accepted.Should().BeFalse();
            r3.Error.Should().Contain("trusted license server");

            // 4. Localhost in Production vs Development
            IHttpClientFactory localhostHttp = Substitute.For<IHttpClientFactory>();
            localhostHttp.CreateClient("LicenseServer").Returns(_ => new HttpClient(new StubHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new ChainSubmissionResponse { Accepted = true })
                }))
            {
                BaseAddress = new Uri("http://localhost:5000")
            });

            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Production");
            ChainSubmitter subLocalProd = new(CreateDevConfigs(), localhostHttp, Substitute.For<IMLog<ChainSubmitter>>(), ent);
            (await subLocalProd.SubmitAsync([new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }], "t1")).Accepted.Should().BeFalse();

            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");
            (await subLocalProd.SubmitAsync([new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }], "t1")).Accepted.Should().BeTrue();

            // 5. Null BaseAddress -> allowed in dev (not RequireTrustedEndpoint), blocked in prod
            IHttpClientFactory nullBaseHttp = Substitute.For<IHttpClientFactory>();
            nullBaseHttp.CreateClient("LicenseServer").Returns(_ => new HttpClient(new StubHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new ChainSubmissionResponse { Accepted = true })
                })));
            ChainSubmitter subNullBaseProd = new(prodCfg, nullBaseHttp, Substitute.For<IMLog<ChainSubmitter>>(), ent);
            (await subNullBaseProd.SubmitAsync([new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }], "t1")).Accepted.Should().BeFalse();

            // 6. Exception inside VerifyEndpointDomain -> caught
            IHttpClientFactory throwHttp = Substitute.For<IHttpClientFactory>();
            throwHttp.CreateClient("LicenseServer").Returns(_ => throw new InvalidOperationException("http fail"));
            ChainSubmitter subThrowProd = new(prodCfg, throwHttp, Substitute.For<IMLog<ChainSubmitter>>(), ent);
            (await subThrowProd.SubmitAsync([new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }], "t1")).Accepted.Should().BeFalse();
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", origEnv);
        }
    }

    [Fact]
    public async Task SubmitAsync_ResponseSignatureVerificationAndScopeGuard_AllBranchesCovered()
    {
        using RSA rsa = RSA.Create(2048);
        string pubPemPath = Path.Combine(_tempDir, "server_pub.pem");
        File.WriteAllText(pubPemPath, rsa.ExportRSAPublicKeyPem());

        LicenseConfigs cfg = CreateDevConfigs();
        cfg.PublicKeyPath = pubPemPath;
        LicenseState ent = CreateEnterpriseState();

        // Scope factory with ILicenseGuard
        ILicenseGuard guard = Substitute.For<ILicenseGuard>();
        IServiceScope scope = Substitute.For<IServiceScope>();
        IServiceProvider scopeSp = Substitute.For<IServiceProvider>();
        scopeSp.GetService(typeof(ILicenseGuard)).Returns(guard);
        scope.ServiceProvider.Returns(scopeSp);
        IServiceScopeFactory scopeFactory = Substitute.For<IServiceScopeFactory>();
        scopeFactory.CreateScope().Returns(scope);

        // 1. Valid RSA signed response
        string signingData = $"True|nonce-1|{cfg.LicenseFilePath}";
        string validSig = Convert.ToBase64String(rsa.SignData(Encoding.UTF8.GetBytes(signingData), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        IHttpClientFactory okSignedHttp = CreateClientFactory(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new ChainSubmissionResponse { Accepted = true, NewNonce = "nonce-1", Signature = validSig })
        });
        ChainSubmitter subOk = new(cfg, okSignedHttp, Substitute.For<IMLog<ChainSubmitter>>(), ent, scopeFactory);
        (await subOk.SubmitAsync([new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }], "t1")).Accepted.Should().BeTrue();
        guard.Received(1).EnsureFeature(FreeTierFeatures.Premium.AuditTrail);

        // 2. Tampered RSA signature -> rejected
        IHttpClientFactory badSigHttp = CreateClientFactory(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new ChainSubmissionResponse { Accepted = true, NewNonce = "tampered", Signature = validSig })
        });
        ChainSubmitter subBadSig = new(cfg, badSigHttp, Substitute.For<IMLog<ChainSubmitter>>(), ent);
        (await subBadSig.SubmitAsync([new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }], "t1")).Accepted.Should().BeFalse();

        // 3. Invalid base64 signature -> caught -> false
        IHttpClientFactory corruptSigHttp = CreateClientFactory(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new ChainSubmissionResponse { Accepted = true, NewNonce = "n", Signature = "!!!not-base64!!!" })
        });
        ChainSubmitter subCorruptSig = new(cfg, corruptSigHttp, Substitute.For<IMLog<ChainSubmitter>>(), ent);
        (await subCorruptSig.SubmitAsync([new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }], "t1")).Accepted.Should().BeFalse();

        // 4. Server returns JSON "null" -> "Empty response from server."
        IHttpClientFactory nullJsonHttp = CreateClientFactory(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("null", Encoding.UTF8, "application/json")
        });
        ChainSubmitter subNullJson = new(cfg, nullJsonHttp, Substitute.For<IMLog<ChainSubmitter>>(), ent);
        ChainSubmissionResponse nullRes = await subNullJson.SubmitAsync([new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }], "t1");
        nullRes.Accepted.Should().BeFalse();
        nullRes.Error.Should().Contain("Empty response");

        // 5. Missing public key when signature present: dev allows (returns true), prod fail-closed rejects
        LicenseConfigs noKeyDevCfg = CreateDevConfigs();
        noKeyDevCfg.PublicKeyPath = Path.Combine(_tempDir, "missing.pem");
        ChainSubmitter subNoKeyDev = new(noKeyDevCfg, okSignedHttp, Substitute.For<IMLog<ChainSubmitter>>(), ent);
        (await subNoKeyDev.SubmitAsync([new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }], "t1")).Accepted.Should().BeTrue();

        LicenseConfigs prodSigCfg = new()
        {
            EnforcementMode = LicenseEnforcementMode.Production,
            PublicKeyPath = Path.Combine(_tempDir, "missing.pem"),
            LicenseFilePath = "LIC-CS"
        };
        prodSigCfg.Enterprise.EnableSecureDefaults = true;
        prodSigCfg.Enterprise.AllowEndpointTrustBypassInProduction = false;
        prodSigCfg.Enterprise.RequireCertificatePinningInProduction = false;
        prodSigCfg.Enterprise.RequireTrustedEndpointInProduction = true;
        prodSigCfg.Enterprise.RequireServerResponseSignatureInProduction = true;
        prodSigCfg.Enterprise.TrustedLicenseServerHosts = ["license.muonroi.com"];

        // Missing signature in prod -> rejected
        IHttpClientFactory noSigHttp = CreateClientFactory(() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new ChainSubmissionResponse { Accepted = true, Signature = null })
        });
        ChainSubmitter subNoSigProd = new(prodSigCfg, noSigHttp, Substitute.For<IMLog<ChainSubmitter>>(), ent);
        (await subNoSigProd.SubmitAsync([new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }], "t1")).Accepted.Should().BeFalse();

        // Missing public key in prod when signature present -> rejected
        ChainSubmitter subNoKeyProd = new(prodSigCfg, okSignedHttp, Substitute.For<IMLog<ChainSubmitter>>(), ent);
        (await subNoKeyProd.SubmitAsync([new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }], "t1")).Accepted.Should().BeFalse();

        // 6. Unlicensed state (Free tier without audit-trail feature) -> throws caught inside SubmitInternalAsync
        ChainSubmitter subUnlicensed = new(cfg, okSignedHttp, Substitute.For<IMLog<ChainSubmitter>>(), LicenseState.CreateFree());
        ChainSubmissionResponse unlicRes = await subUnlicensed.SubmitAsync([new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }], "t1");
        unlicRes.Accepted.Should().BeFalse();
        unlicRes.Error.Should().Contain("audit-trail");
    }

    [Fact]
    public async Task SubmitAsync_TransientFailuresPersistenceAndRetryPending_Covered()
    {
        LicenseConfigs cfg = CreateDevConfigs();
        LicenseState ent = CreateEnterpriseState();
        IFailedChainSubmissionStore failedStore = Substitute.For<IFailedChainSubmissionStore>();

        // 1. 400 BadRequest -> NOT enqueued
        ChainSubmitter sub400 = new(cfg, CreateClientFactory(() => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("bad") }),
            Substitute.For<IMLog<ChainSubmitter>>(), ent, null, failedStore);
        (await sub400.SubmitAsync([new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }], "t1")).Accepted.Should().BeFalse();
        await failedStore.DidNotReceive().EnqueueAsync(Arg.Any<PendingChainSubmission>(), Arg.Any<CancellationToken>());

        // 2. 500 InternalServerError -> enqueued; test store throwing during enqueue is swallowed & logged
        failedStore.EnqueueAsync(Arg.Any<PendingChainSubmission>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new IOException("disk full")));
        ChainSubmitter sub500 = new(cfg, CreateClientFactory(() => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("err") }),
            Substitute.For<IMLog<ChainSubmitter>>(), ent, null, failedStore);
        (await sub500.SubmitAsync([new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }], "t1")).Accepted.Should().BeFalse();
        await failedStore.Received(1).EnqueueAsync(Arg.Any<PendingChainSubmission>(), Arg.Any<CancellationToken>());

        // 3. Transient exceptions: TaskCanceledException (timeout), IOException, inner SocketException -> enqueued
        failedStore.ClearReceivedCalls();
        failedStore.EnqueueAsync(Arg.Any<PendingChainSubmission>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        Exception[] transients =
        [
            new HttpRequestException("net"),
            new TaskCanceledException("timeout"),
            new IOException("io"),
            new Exception("wrap", new SocketException())
        ];
        foreach (Exception ex in transients)
        {
            IHttpClientFactory exFactory = Substitute.For<IHttpClientFactory>();
            exFactory.CreateClient("LicenseServer").Returns(_ => new HttpClient(new StubHandler(_ => throw ex))
            {
                BaseAddress = new Uri("https://license.muonroi.com")
            });
            ChainSubmitter subEx = new(cfg, exFactory, Substitute.For<IMLog<ChainSubmitter>>(), ent, null, failedStore);
            (await subEx.SubmitAsync([new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }], "t1")).Accepted.Should().BeFalse();
        }
        await failedStore.Received(4).EnqueueAsync(Arg.Any<PendingChainSubmission>(), Arg.Any<CancellationToken>());

        // 4. Caller-cancelled OperationCanceledException -> NOT enqueued
        failedStore.ClearReceivedCalls();
        using CancellationTokenSource cancelledCts = new();
        cancelledCts.Cancel();
        IHttpClientFactory cancelFactory = Substitute.For<IHttpClientFactory>();
        cancelFactory.CreateClient("LicenseServer").Returns(_ => new HttpClient(new StubHandler(_ => throw new OperationCanceledException(cancelledCts.Token)))
        {
            BaseAddress = new Uri("https://license.muonroi.com")
        });
        ChainSubmitter subCancel = new(cfg, cancelFactory, Substitute.For<IMLog<ChainSubmitter>>(), ent, null, failedStore);
        (await subCancel.SubmitAsync([new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }], "t1", cancelledCts.Token)).Accepted.Should().BeFalse();
        await failedStore.DidNotReceive().EnqueueAsync(Arg.Any<PendingChainSubmission>(), Arg.Any<CancellationToken>());

        // 5. RetryPendingAsync with null failedStore -> empty result
        ChainSubmitter subNoStore = new(cfg, CreateClientFactory(() => new HttpResponseMessage(HttpStatusCode.OK)), null, ent, null, null);
        ChainRetryResult emptyRetry = await subNoStore.RetryPendingAsync();
        emptyRetry.Succeeded.Should().Be(0);

        // 6. RetryPendingAsync: 1 succeeds, 1 still pending, 1 dropped (dead-letter)
        int callIdx = 0;
        IHttpClientFactory retryHttp = Substitute.For<IHttpClientFactory>();
        retryHttp.CreateClient("LicenseServer").Returns(_ => new HttpClient(new StubHandler(_ =>
        {
            int idx = Interlocked.Increment(ref callIdx);
            return idx == 1
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new ChainSubmissionResponse { Accepted = true }) }
                : new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("fail") };
        }))
        {
            BaseAddress = new Uri("https://license.muonroi.com")
        });

        List<PendingChainSubmission> pendingList =
        [
            new() { Id = "p-ok", AttemptCount = 1, Request = new ChainSubmissionRequest { TenantId = "t1", Entries = [new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }] } },
            new() { Id = "p-retry", AttemptCount = 1, Request = new ChainSubmissionRequest { TenantId = "t1", Entries = [new FingerprintChainEntry { Sequence = 2, TenantId = "t1" }] } },
            new() { Id = "p-drop", AttemptCount = 2, Request = new ChainSubmissionRequest { TenantId = "t1", Entries = [new FingerprintChainEntry { Sequence = 3, TenantId = "t1" }] } }
        ];
        failedStore.ListPendingAsync(Arg.Any<CancellationToken>()).Returns(pendingList);

        ChainSubmitter subRetry = new(cfg, retryHttp, Substitute.For<IMLog<ChainSubmitter>>(), ent, null, failedStore);
        ChainRetryResult retryResult = await subRetry.RetryPendingAsync(maxAttempts: 3);

        retryResult.Succeeded.Should().Be(1);
        retryResult.StillPending.Should().Be(1);
        retryResult.Dropped.Should().Be(1);
        await failedStore.Received(1).RemoveAsync("p-ok", Arg.Any<CancellationToken>());
        await failedStore.Received(1).UpdateAsync(Arg.Is<PendingChainSubmission>(p => p.Id == "p-retry"), Arg.Any<CancellationToken>());
        await failedStore.Received(1).RemoveAsync("p-drop", Arg.Any<CancellationToken>());
    }

    private static IHttpClientFactory CreateClientFactory(Func<HttpResponseMessage> responseFactory)
    {
        IHttpClientFactory factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("LicenseServer").Returns(_ => new HttpClient(new StubHandler(_ => responseFactory()))
        {
            BaseAddress = new Uri("https://license.muonroi.com")
        });
        return factory;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(fn(request));
    }
}
