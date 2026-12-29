using System.Diagnostics;

namespace Muonroi.Governance.Enterprise.Tests.License;

[Collection("EnvVarSequential")]
public sealed class LicenseActivatorAndHeartbeatExpandedTests : IDisposable
{
    private readonly string _tempDir;

    public LicenseActivatorAndHeartbeatExpandedTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "muonroi-lic-act-hb", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    #region LicenseActivator

    [Fact]
    public async Task LicenseActivator_FullSuccessFlow_WithJwtPublicKeyAndMessage_Works()
    {
        string keyFile = Path.Combine(_tempDir, "lic.json");
        File.WriteAllText(keyFile, """{"LicenseKey":"KEY-JSON-123"}""");

        string proofPath = Path.Combine(_tempDir, "sub1", "proof.json");
        string jwtPath = Path.Combine(_tempDir, "sub2", "jwt.txt");
        string pubPath = Path.Combine(_tempDir, "sub3", "pub.pem");

        LicenseConfigs configs = new()
        {
            LicenseFilePath = keyFile,
            ActivationProofPath = proofPath,
            ActivationJwtPath = jwtPath,
            PublicKeyPath = pubPath,
            SkipAssemblyWhitelist = false
        };
        configs.Online.Endpoint = "https://license.muonroi.com/";

        IHttpClientFactory httpFactory = Substitute.For<IHttpClientFactory>();
        httpFactory.CreateClient("LicenseServer").Returns(_ => new HttpClient(new RoutingHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/api/v1/activate"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new ActivationResponse
                    {
                        Success = true,
                        ActivationJwt = "eyJ.jwt.token",
                        Message = "Welcome Enterprise",
                        Proof = new ActivationProof
                        {
                            LicenseId = "LIC-1",
                            OrganizationName = "Acme",
                            Tier = LicenseTier.Enterprise,
                            ExpiresAt = DateTimeOffset.UtcNow.AddDays(365)
                        }
                    })
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("-----BEGIN PUBLIC KEY-----\nABC\n-----END PUBLIC KEY-----")
            };
        })));

        IAssemblyHashCollector collector = Substitute.For<IAssemblyHashCollector>();
        collector.Collect().Returns([new AssemblyManifestEntry { AssemblyName = "A", Version = "1.0", Sha256Hash = "H" }]);
        IMLog<LicenseActivator> logger = Substitute.For<IMLog<LicenseActivator>>();

        LicenseActivator activator = new(httpFactory, configs, new MJsonSerializeService(), collector, null, logger);
        bool ok = await activator.TryActivateAsync();

        ok.Should().BeTrue();
        File.Exists(proofPath).Should().BeTrue();
        File.ReadAllText(jwtPath).Should().Be("eyJ.jwt.token");
        File.ReadAllText(pubPath).Should().Contain("PUBLIC KEY");
    }

    [Fact]
    public async Task LicenseActivator_KeySourcesRelativePathsAndPublicKeyEdgeCases_Covered()
    {
        string? origEnvKey = Environment.GetEnvironmentVariable("MUONROI_LICENSE_KEY");
        string? origAspEnv = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        try
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Staging");

            // Case 1: Plain text relative license file, SkipAssemblyWhitelist=true, default Online.Endpoint (null),
            // relative proof/jwt/publicKey paths, public key endpoint returns 404
            string relKey = "plain-key.txt";
            File.WriteAllText(Path.Combine(_tempDir, relKey), "  RAW-KEY-999  ");
            IHostEnvironment env = Substitute.For<IHostEnvironment>();
            env.ContentRootPath.Returns(_tempDir);

            LicenseConfigs cfg1 = new()
            {
                LicenseFilePath = relKey,
                ActivationProofPath = null!,
                ActivationJwtPath = null!,
                PublicKeyPath = null!,
                SkipAssemblyWhitelist = true
            };
            cfg1.Online.Endpoint = null!;

            IHttpClientFactory http1 = Substitute.For<IHttpClientFactory>();
            http1.CreateClient("LicenseServer").Returns(_ => new HttpClient(new RoutingHandler(req =>
            {
                if (req.RequestUri!.AbsolutePath.EndsWith("/api/v1/activate"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new ActivationResponse
                        {
                            Success = true,
                            Proof = new ActivationProof { LicenseId = "L1" }
                        })
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            })));

            LicenseActivator act1 = new(http1, cfg1, new MJsonSerializeService(), Substitute.For<IAssemblyHashCollector>(), env, Substitute.For<IMLog<LicenseActivator>>());
            (await act1.ActivateAsync()).LicenseId.Should().Be("L1");

            // Case 2: JSON without a licenseKey property -> not treated as a raw key,
            // falls back to MUONROI_LICENSE_KEY; public key returns whitespace
            string jsonNoKey = Path.Combine(_tempDir, "nokey.json");
            File.WriteAllText(jsonNoKey, """{"Other":"Val"}""");
            Environment.SetEnvironmentVariable("MUONROI_LICENSE_KEY", "ENV-FALLBACK-2");
            LicenseConfigs cfg2 = new() { LicenseFilePath = jsonNoKey };
            cfg2.Online.Endpoint = "https://license.muonroi.com";
            IHttpClientFactory http2 = Substitute.For<IHttpClientFactory>();
            http2.CreateClient("LicenseServer").Returns(_ => new HttpClient(new RoutingHandler(req =>
            {
                if (req.RequestUri!.AbsolutePath.EndsWith("/api/v1/activate"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new ActivationResponse
                        {
                            Success = true,
                            Proof = new ActivationProof { LicenseId = "L2" }
                        })
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("   ") };
            })));
            LicenseActivator act2 = new(http2, cfg2, new MJsonSerializeService(), Substitute.For<IAssemblyHashCollector>(), env, Substitute.For<IMLog<LicenseActivator>>());
            (await act2.ActivateAsync()).LicenseId.Should().Be("L2");

            // Case 3: Corrupt JSON file -> catches error, falls back to MUONROI_LICENSE_KEY; public key throws exception
            string corruptJson = Path.Combine(_tempDir, "corrupt.json");
            File.WriteAllText(corruptJson, "{ bad json");
            Environment.SetEnvironmentVariable("MUONROI_LICENSE_KEY", "ENV-KEY-1");
            LicenseConfigs cfg3 = new() { LicenseFilePath = corruptJson };
            cfg3.Online.Endpoint = "https://license.muonroi.com";
            IHttpClientFactory http3 = Substitute.For<IHttpClientFactory>();
            http3.CreateClient("LicenseServer").Returns(_ => new HttpClient(new RoutingHandler(req =>
            {
                if (req.RequestUri!.AbsolutePath.EndsWith("/api/v1/activate"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new ActivationResponse
                        {
                            Success = true,
                            Proof = new ActivationProof { LicenseId = "L3" }
                        })
                    };
                }

                throw new HttpRequestException("pub key down");
            })));
            LicenseActivator act3 = new(http3, cfg3, new MJsonSerializeService(), Substitute.For<IAssemblyHashCollector>(), env, Substitute.For<IMLog<LicenseActivator>>());
            (await act3.ActivateAsync()).LicenseId.Should().Be("L3");
        }
        finally
        {
            Environment.SetEnvironmentVariable("MUONROI_LICENSE_KEY", origEnvKey);
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", origAspEnv);
        }
    }

    [Fact]
    public async Task LicenseActivator_FailureModes_ThrowLicenseExceptionAndTryActivateReturnsFalse()
    {
        string? origEnvKey = Environment.GetEnvironmentVariable("MUONROI_LICENSE_KEY");
        try
        {
            Environment.SetEnvironmentVariable("MUONROI_LICENSE_KEY", null);
            IMLog<LicenseActivator> logger = Substitute.For<IMLog<LicenseActivator>>();

            // Missing license key
            LicenseActivator missingKey = new(
                Substitute.For<IHttpClientFactory>(),
                new LicenseConfigs { LicenseFilePath = Path.Combine(_tempDir, "missing.lic") },
                new MJsonSerializeService(),
                Substitute.For<IAssemblyHashCollector>(),
                null,
                logger);
            (await missingKey.TryActivateAsync()).Should().BeFalse();

            // Prepare valid key file for HTTP error cases
            string keyFile = Path.Combine(_tempDir, "valid.key");
            File.WriteAllText(keyFile, "KEY-OK");
            LicenseConfigs cfg = new() { LicenseFilePath = keyFile };
            cfg.Online.Endpoint = "https://license.muonroi.com";

            // HttpRequestException
            IHttpClientFactory errHttp = Substitute.For<IHttpClientFactory>();
            errHttp.CreateClient("LicenseServer").Returns(_ => new HttpClient(new RoutingHandler(_ => throw new HttpRequestException("no net"))));
            LicenseActivator actNetErr = new(errHttp, cfg, new MJsonSerializeService(), Substitute.For<IAssemblyHashCollector>(), null, logger);
            await Assert.ThrowsAsync<LicenseException>(() => actNetErr.ActivateAsync());

            // Non-success HTTP status
            IHttpClientFactory badStatus = Substitute.For<IHttpClientFactory>();
            badStatus.CreateClient("LicenseServer").Returns(_ => new HttpClient(new RoutingHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("server err") })));
            LicenseActivator actStatusErr = new(badStatus, cfg, new MJsonSerializeService(), Substitute.For<IAssemblyHashCollector>(), null, logger);
            await Assert.ThrowsAsync<LicenseException>(() => actStatusErr.ActivateAsync());

            // Success=false with error message
            IHttpClientFactory rejected = Substitute.For<IHttpClientFactory>();
            rejected.CreateClient("LicenseServer").Returns(_ => new HttpClient(new RoutingHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new ActivationResponse { Success = false, Error = "Revoked" })
                })));
            LicenseActivator actRej = new(rejected, cfg, new MJsonSerializeService(), Substitute.For<IAssemblyHashCollector>(), null, logger);
            await Assert.ThrowsAsync<LicenseException>(() => actRej.ActivateAsync());

            // Success=true but null Proof and null Error -> "Unknown error"
            IHttpClientFactory nullProof = Substitute.For<IHttpClientFactory>();
            nullProof.CreateClient("LicenseServer").Returns(_ => new HttpClient(new RoutingHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new ActivationResponse { Success = true, Proof = null })
                })));
            LicenseActivator actNullProof = new(nullProof, cfg, new MJsonSerializeService(), Substitute.For<IAssemblyHashCollector>(), null, null);
            await Assert.ThrowsAsync<LicenseException>(() => actNullProof.ActivateAsync());
        }
        finally
        {
            Environment.SetEnvironmentVariable("MUONROI_LICENSE_KEY", origEnvKey);
        }
    }

    #endregion

    #region LicenseHeartbeatService

    [Fact]
    public async Task LicenseHeartbeatService_ExecuteAsync_DisabledAndCancelledWithPersistedNonce_Covered()
    {
        IHttpClientFactory http = Substitute.For<IHttpClientFactory>();
        IMLog<LicenseHeartbeatService> logger = Substitute.For<IMLog<LicenseHeartbeatService>>();
        IHostEnvironment env = Substitute.For<IHostEnvironment>();
        env.ContentRootPath.Returns(_tempDir);

        // Disabled cases
        LicenseHeartbeatService disabledOffline = new(http, new LicenseConfigs { Mode = LicenseMode.Offline }, new LicenseState(), new LicenseRuntimeStatus(), env, logger);
        await disabledOffline.StartAsync(CancellationToken.None);
        await disabledOffline.StopAsync(CancellationToken.None);

        LicenseConfigs noProofCfg = new() { Mode = LicenseMode.Online };
        noProofCfg.Online.Endpoint = "https://license.muonroi.com";
        noProofCfg.Online.EnableHeartbeat = true;
        LicenseHeartbeatService disabledNoProof = new(http, noProofCfg, new LicenseState { ActivationProof = null }, new LicenseRuntimeStatus(), env, logger);
        await disabledNoProof.StartAsync(CancellationToken.None);
        await disabledNoProof.StopAsync(CancellationToken.None);

        // Enabled with persisted nonce file -> initializes from proof, loads nonce, then cancels immediately during 30s delay
        string stateDir = Path.Combine(_tempDir, "licenses");
        Directory.CreateDirectory(stateDir);
        File.WriteAllText(Path.Combine(stateDir, "heartbeat_state.json"), """{"nonce":"PERSISTED-NONCE"}""");

        LicenseConfigs activeCfg = new() { Mode = LicenseMode.Online };
        activeCfg.Online.Endpoint = "https://license.muonroi.com";
        activeCfg.Online.EnableHeartbeat = true;
        activeCfg.Online.HeartbeatIntervalMinutes = 0; // hits default 240 branch

        LicenseState activeState = new()
        {
            ActivationProof = new ActivationProof
            {
                LicenseId = "LIC-HB",
                ProofId = "PRF-HB",
                HeartbeatNonce = "INIT-NONCE"
            }
        };
        LicenseRuntimeStatus status = new();
        LicenseHeartbeatService activeSvc = new(http, activeCfg, activeState, status, env, logger);

        using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(50));
        MethodInfo execMethod = typeof(LicenseHeartbeatService).GetMethod("ExecuteAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        try
        {
            await (Task)execMethod.Invoke(activeSvc, [cts.Token])!;
        }
        catch (OperationCanceledException)
        {
            // Expected when cancelling Task.Delay(30s)
        }

        status.CurrentHeartbeatNonce.Should().Be("PERSISTED-NONCE");
    }

    [Fact]
    public async Task LicenseHeartbeatService_SendHeartbeatAndPersistenceEdgeCases_Covered()
    {
        IHostEnvironment env = Substitute.For<IHostEnvironment>();
        env.ContentRootPath.Returns(_tempDir);
        IMLog<LicenseHeartbeatService> logger = Substitute.For<IMLog<LicenseHeartbeatService>>();

        LicenseConfigs cfg = new() { Mode = LicenseMode.Online };
        cfg.Online.Endpoint = "https://license.muonroi.com/";
        cfg.Online.EnableHeartbeat = true;
        cfg.Online.RevocationGraceHours = 2;

        MethodInfo sendMethod = typeof(LicenseHeartbeatService).GetMethod("SendHeartbeatAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo loadMethod = typeof(LicenseHeartbeatService).GetMethod("LoadHeartbeatNonce", BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo saveMethod = typeof(LicenseHeartbeatService).GetMethod("SaveHeartbeatNonce", BindingFlags.NonPublic | BindingFlags.Instance)!;

        // 1. Missing nonce -> skips
        LicenseHeartbeatService missingNonceSvc = new(
            Substitute.For<IHttpClientFactory>(),
            cfg,
            new LicenseState { ActivationProof = new ActivationProof { LicenseId = "L", ProofId = "P", HeartbeatNonce = "" } },
            new LicenseRuntimeStatus(),
            env,
            logger);
        await (Task)sendMethod.Invoke(missingNonceSvc, [CancellationToken.None])!;

        // 2. Rejected response (Success=false, Error=null)
        IHttpClientFactory rejFactory = Substitute.For<IHttpClientFactory>();
        rejFactory.CreateClient("LicenseServer").Returns(_ => new HttpClient(new RoutingHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new LicenseHeartbeatResponse { Success = false, Error = null })
            })));
        LicenseHeartbeatService rejSvc = new(
            rejFactory,
            cfg,
            new LicenseState { ActivationProof = new ActivationProof { LicenseId = "L", ProofId = "P", HeartbeatNonce = "N1" } },
            new LicenseRuntimeStatus(),
            env,
            logger);
        await (Task)sendMethod.Invoke(rejSvc, [CancellationToken.None])!;

        // 3. Revoked with null GraceUntilUtc -> falls back to RevocationGraceHours
        IHttpClientFactory revFactory = Substitute.For<IHttpClientFactory>();
        revFactory.CreateClient("LicenseServer").Returns(_ => new HttpClient(new RoutingHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new LicenseHeartbeatResponse { Success = true, IsRevoked = true, GraceUntilUtc = null })
            })));
        LicenseRuntimeStatus revStatus = new();
        LicenseHeartbeatService revSvc = new(
            revFactory,
            cfg,
            new LicenseState { ActivationProof = new ActivationProof { LicenseId = "L", ProofId = "P", HeartbeatNonce = "N1" } },
            revStatus,
            env,
            logger);
        await (Task)sendMethod.Invoke(revSvc, [CancellationToken.None])!;
        revStatus.RevocationGraceUntilUtc.Should().NotBeNull();

        // 4. LoadHeartbeatNonce edge cases: missing file, JSON without nonce, corrupt JSON
        loadMethod.Invoke(rejSvc, null).Should().BeNull();
        string hbPath = Path.Combine(_tempDir, "licenses", "heartbeat_state.json");
        Directory.CreateDirectory(Path.GetDirectoryName(hbPath)!);
        File.WriteAllText(hbPath, """{"other":"x"}""");
        loadMethod.Invoke(rejSvc, null).Should().BeNull();
        File.WriteAllText(hbPath, "{bad json");
        loadMethod.Invoke(rejSvc, null).Should().BeNull();

        // 5. SaveHeartbeatNonce whitespace (early return) + null hostEnvironment fallback
        saveMethod.Invoke(rejSvc, ["   "]);
        LicenseHeartbeatService nullEnvSvc = new(rejFactory, cfg, new LicenseState(), new LicenseRuntimeStatus(), null, logger);
        _ = loadMethod.Invoke(nullEnvSvc, null);
    }

    #endregion

    #region LicenseActivationHostedService, MRsaControlPlaneSigner, NonceRotator

    [Fact]
    public async Task LicenseActivationHostedService_AllBranches_Covered()
    {
        IMLog<LicenseActivationHostedService>? logger = null;
        string keyFile = Path.Combine(_tempDir, "hosted-key.txt");
        File.WriteAllText(keyFile, "KEY");

        IHttpClientFactory okHttp = Substitute.For<IHttpClientFactory>();
        okHttp.CreateClient("LicenseServer").Returns(_ => new HttpClient(new RoutingHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/api/v1/activate"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new ActivationResponse
                    {
                        Success = true,
                        Proof = new ActivationProof { LicenseId = "LH" }
                    })
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        })));

        LicenseConfigs cfg = new()
        {
            Mode = LicenseMode.Online,
            LicenseFilePath = keyFile,
            ActivationProofPath = Path.Combine(_tempDir, "hosted-proof.json")
        };
        cfg.Online.Endpoint = "https://license.muonroi.com";

        LicenseActivator okActivator = new(okHttp, cfg, new MJsonSerializeService(), Substitute.For<IAssemblyHashCollector>());

        // Offline mode -> returns early
        LicenseActivationHostedService offlineSvc = new(okActivator, new LicenseConfigs { Mode = LicenseMode.Offline }, LicenseState.CreateFree(), logger);
        await offlineSvc.StartAsync(CancellationToken.None);
        await offlineSvc.StopAsync(CancellationToken.None);

        // Already valid Licensed -> skips activation
        LicenseActivationHostedService validSvc = new(okActivator, cfg, new LicenseState { IsValid = true, Tier = LicenseTier.Enterprise }, logger);
        await validSvc.StartAsync(CancellationToken.None);

        // Free tier -> activates successfully
        LicenseActivationHostedService freeSuccessSvc = new(okActivator, cfg, LicenseState.CreateFree(), logger);
        await freeSuccessSvc.StartAsync(CancellationToken.None);

        // Free tier -> activation fails
        LicenseActivator failActivator = new(
            Substitute.For<IHttpClientFactory>(),
            new LicenseConfigs { LicenseFilePath = Path.Combine(_tempDir, "no-such-key.txt") },
            new MJsonSerializeService(),
            Substitute.For<IAssemblyHashCollector>());
        LicenseActivationHostedService freeFailSvc = new(failActivator, cfg, LicenseState.CreateFree(), logger);
        await freeFailSvc.StartAsync(CancellationToken.None);
    }

    [Fact]
    public void MRsaControlPlaneSigner_AllFactoryVerifyAndDisposeBranches_Covered()
    {
        Action nullRsa = () => _ = new MRsaControlPlaneSigner(null!);
        nullRsa.Should().Throw<MArgumentException>();

        using RSA externalRsa = RSA.Create(2048);
        using (MRsaControlPlaneSigner nonOwning = new(externalRsa, "   ", ownsRsa: false))
        {
            nonOwning.KeyId.Should().Be("control-plane");
            nonOwning.SignatureAlgorithm.Should().Be("RSA-SHA256");
            nonOwning.ExportPublicKeyPem().Should().Contain("PUBLIC KEY");

            string sig = nonOwning.Sign("hello");
            nonOwning.Verify("hello", sig).Should().BeTrue();
            nonOwning.Verify("", sig).Should().BeFalse();
            nonOwning.Verify("hello", "").Should().BeFalse();
            nonOwning.Verify("hello", "not-base64!!!").Should().BeFalse();
            nonOwning.Verify("tampered", sig).Should().BeFalse();
            Action nullSign = () => nonOwning.Sign(null!);
            nullSign.Should().Throw<MArgumentException>();
        }

        // externalRsa should still be usable since ownsRsa was false
        externalRsa.ExportRSAPrivateKeyPem().Should().NotBeNullOrWhiteSpace();

        string pem = externalRsa.ExportRSAPrivateKeyPem();
        string pemPath = Path.Combine(_tempDir, "key.pem");
        File.WriteAllText(pemPath, pem);

        using MRsaControlPlaneSigner fromPem = MRsaControlPlaneSigner.FromPrivateKeyPem(pem, "  custom-id  ");
        fromPem.KeyId.Should().Be("custom-id");

        using MRsaControlPlaneSigner fromFile = MRsaControlPlaneSigner.FromPrivateKeyFile(pemPath, "file-id");
        fromFile.KeyId.Should().Be("file-id");
        string fileSig = fromFile.Sign("payload");
        fromPem.Verify("payload", fileSig).Should().BeTrue();
    }

    [Fact]
    public async Task NonceRotator_AllSuccessRejectedAndExceptionBranches_Covered()
    {
        using ActivityListener listener = new()
        {
            ShouldListenTo = s => s.Name == AuditTrailRuntimeTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);

        LicenseConfigs cfg = new()
        {
            EnforcementMode = LicenseEnforcementMode.Development,
            LicenseFilePath = Path.Combine(_tempDir, "nr-lic.json")
        };
        cfg.Enterprise.TrustedLicenseServerHosts = ["license.muonroi.com"];
        IHostEnvironment env = Substitute.For<IHostEnvironment>();
        env.ContentRootPath.Returns(_tempDir);
        LicenseStore store = new(env, cfg, new MJsonSerializeService());
        LicenseState entState = new()
        {
            IsValid = true,
            Tier = LicenseTier.Enterprise,
            Payload = new LicensePayload { LicenseId = "LIC-NR", AllowedFeatures = [FreeTierFeatures.Premium.AuditTrail] }
        };

        // 1. Accepted + NewNonce when store has NO payload -> UpdateLocalNonce early return
        IHttpClientFactory okFactory = Substitute.For<IHttpClientFactory>();
        okFactory.CreateClient("LicenseServer").Returns(_ => new HttpClient(new RoutingHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new ChainSubmissionResponse { Accepted = true, NewNonce = "n2" })
            }))
        { BaseAddress = new Uri("https://license.muonroi.com") });

        NonceRotator rot1 = new(cfg, new ChainSubmitter(cfg, okFactory, null, entState, null), store, Substitute.For<IMLog<NonceRotator>>());
        await rot1.RotateAsync([new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }], "t1");

        // 2. Accepted + empty NewNonce
        IHttpClientFactory emptyNonceFactory = Substitute.For<IHttpClientFactory>();
        emptyNonceFactory.CreateClient("LicenseServer").Returns(_ => new HttpClient(new RoutingHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new ChainSubmissionResponse { Accepted = true, NewNonce = "" })
            }))
        { BaseAddress = new Uri("https://license.muonroi.com") });
        NonceRotator rot2 = new(cfg, new ChainSubmitter(cfg, emptyNonceFactory, null, entState, null), store, null);
        await rot2.RotateAsync([new FingerprintChainEntry { Sequence = 1 }], null);

        // 3. Rejected with null Error
        IHttpClientFactory rejFactory = Substitute.For<IHttpClientFactory>();
        rejFactory.CreateClient("LicenseServer").Returns(_ => new HttpClient(new RoutingHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new ChainSubmissionResponse { Accepted = false, Error = null })
            }))
        { BaseAddress = new Uri("https://license.muonroi.com") });
        NonceRotator rot3 = new(cfg, new ChainSubmitter(cfg, rejFactory, null, entState, null), store, Substitute.For<IMLog<NonceRotator>>());
        await rot3.RotateAsync([new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }], "t1");

        // 4. Exception thrown from UpdateLocalNonce during store.Save -> hits catch block
        IMJsonSerializeService throwingJson = Substitute.For<IMJsonSerializeService>();
        throwingJson.Deserialize<LicensePayload>(Arg.Any<string>()).Returns(new LicensePayload { LicenseId = "LIC-NR" });
        throwingJson.Serialize(Arg.Any<LicensePayload>()).Returns(_ => throw new InvalidOperationException("ser fail"));
        LicenseStore throwStore = new(env, cfg, throwingJson);
        File.WriteAllText(cfg.LicenseFilePath!, "{}");
        NonceRotator rot4 = new(cfg, new ChainSubmitter(cfg, okFactory, null, entState, null), throwStore, Substitute.For<IMLog<NonceRotator>>());
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rot4.RotateAsync([new FingerprintChainEntry { Sequence = 1, TenantId = "t1" }], "t1"));
    }

    #endregion

    private sealed class RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }
}
