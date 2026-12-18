namespace Muonroi.Governance.Tests;

public sealed class LicenseActivationServiceTests
{
    [Fact]
    public void Request_Dtos_Preserve_Assigned_Properties()
    {
        LicenseActivationRequest activationRequest = new()
        {
            LicenseKey = "KEY-1",
            Fingerprint = "FP-1",
            ProjectSeed = "SEED-1",
            MachineName = "HOST-1",
            ApplicationName = "APP-1"
        };

        activationRequest.LicenseKey.Should().Be("KEY-1");
        activationRequest.Fingerprint.Should().Be("FP-1");
        activationRequest.ProjectSeed.Should().Be("SEED-1");
        activationRequest.MachineName.Should().Be("HOST-1");
        activationRequest.ApplicationName.Should().Be("APP-1");

        LicenseRefreshRequest refreshRequest = new()
        {
            LicenseId = "LIC-1",
            Fingerprint = "FP-2",
            ServerNonce = "NONCE-1"
        };

        refreshRequest.LicenseId.Should().Be("LIC-1");
        refreshRequest.Fingerprint.Should().Be("FP-2");
        refreshRequest.ServerNonce.Should().Be("NONCE-1");
    }

    [Fact]
    public void Constructor_Uses_Default_HttpClient_And_Timeout_When_Not_Provided()
    {
        LicenseConfigs configs = new() { Online = new OnlineLicenseConfigs { TimeoutSeconds = 0 } };
        ILicenseFingerprintProvider fp = Substitute.For<ILicenseFingerprintProvider>();
        IAssemblyHashCollector hashCollector = Substitute.For<IAssemblyHashCollector>();

        LicenseActivationService service = new(configs, fp, new MJsonSerializeService(), hashCollector);

        service.Should().NotBeNull();
    }

    [Fact]
    public async Task ActivateAsync_Returns_Failed_When_Endpoint_Not_Configured()
    {
        LicenseActivationService service = CreateService(new LicenseConfigs());

        LicenseActivationResult result = await service.ActivateAsync("KEY-1");

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().Contain("endpoint not configured");
    }

    [Fact]
    public async Task ActivateAsync_Succeeds_And_Saves_Proof_And_License_With_Relative_Paths()
    {
        using TempDir temp = new();
        IHostEnvironment env = CreateEnvironment(temp.Path, "MyApp", "Staging");
        LicensePayload payload = new()
        {
            LicenseId = "LIC-100",
            TenantId = "tenant-1",
            AllowedFeatures = ["*"]
        };
        ActivationProof proof = new()
        {
            ProofId = "PROOF-1",
            LicenseId = "LIC-100",
            SignedLicensePayload = payload
        };
        ActivationResponse serverResponse = new()
        {
            Success = true,
            Proof = proof
        };

        Uri? capturedUri = null;
        string? capturedBody = null;
        FakeHandler handler = new(async req =>
        {
            capturedUri = req.RequestUri;
            capturedBody = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(serverResponse)
            };
        });

        LicenseConfigs configs = new()
        {
            LicenseFilePath = "nested/lic/license.json",
            ActivationProofPath = "nested/proof/activation_proof.json",
            Online = new OnlineLicenseConfigs
            {
                Endpoint = "https://license.example/",
                TimeoutSeconds = 15
            }
        };

        LicenseActivationService service = CreateService(configs, handler, env);

        LicenseActivationResult result = await service.ActivateAsync("MRR-KEY-123");

        result.IsSuccess.Should().BeTrue();
        result.Payload.Should().NotBeNull();
        result.Payload!.LicenseId.Should().Be("LIC-100");
        capturedUri!.ToString().Should().Be("https://license.example/api/v1/activate");
        capturedBody.Should().Contain("MRR-KEY-123");
        capturedBody.Should().Contain("MyApp");
        capturedBody.Should().Contain("Staging");
        File.Exists(Path.Combine(temp.Path, "nested", "lic", "license.json")).Should().BeTrue();
        File.Exists(Path.Combine(temp.Path, "nested", "proof", "activation_proof.json")).Should().BeTrue();
    }

    [Fact]
    public async Task ActivateAsync_Succeeds_With_Rooted_Existing_Dir_And_Null_Environment()
    {
        using TempDir temp = new();
        string licensePath = Path.Combine(temp.Path, "license.json");
        string proofPath = Path.Combine(temp.Path, "proof.json");
        ActivationResponse serverResponse = new()
        {
            Success = true,
            Proof = new ActivationProof
            {
                ProofId = "P-2",
                LicenseId = "LIC-200",
                SignedLicensePayload = new LicensePayload { LicenseId = "LIC-200" }
            }
        };

        string? capturedBody = null;
        FakeHandler handler = new(async req =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(serverResponse)
            };
        });

        LicenseConfigs configs = new()
        {
            LicenseFilePath = licensePath,
            ActivationProofPath = proofPath,
            Online = new OnlineLicenseConfigs { Endpoint = "https://license.example" }
        };

        LicenseActivationService service = CreateService(configs, handler, environment: null);

        LicenseActivationResult result = await service.ActivateAsync("KEY-ROOT");

        result.IsSuccess.Should().BeTrue();
        capturedBody.Should().Contain("unknown");
        capturedBody.Should().Contain("Production");
        File.Exists(licensePath).Should().BeTrue();
        File.Exists(proofPath).Should().BeTrue();
    }

    [Fact]
    public async Task ActivateAsync_Succeeds_When_File_Paths_Are_Null_And_Relative_Without_Env()
    {
        ActivationResponse serverResponse = new()
        {
            Success = true,
            Proof = new ActivationProof
            {
                ProofId = "P-3",
                LicenseId = "LIC-300",
                SignedLicensePayload = new LicensePayload { LicenseId = "LIC-300" }
            }
        };

        FakeHandler handler = new(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(serverResponse)
        }));

        LicenseConfigs nullPathConfigs = new()
        {
            LicenseFilePath = null,
            ActivationProofPath = null,
            Online = new OnlineLicenseConfigs { Endpoint = "https://license.example" }
        };

        LicenseActivationService nullPathService = CreateService(nullPathConfigs, handler, environment: null);
        LicenseActivationResult nullPathResult = await nullPathService.ActivateAsync("KEY-NULL");
        nullPathResult.IsSuccess.Should().BeTrue();

        // Also cover relative path fallback to AppContext.BaseDirectory when environment is null
        string relFolder = $"_test_act_{Guid.NewGuid():N}";
        string baseFullDir = Path.Combine(AppContext.BaseDirectory, relFolder);
        try
        {
            LicenseConfigs relConfigs = new()
            {
                LicenseFilePath = Path.Combine(relFolder, "lic.json"),
                ActivationProofPath = Path.Combine(relFolder, "proof.json"),
                Online = new OnlineLicenseConfigs { Endpoint = "https://license.example" }
            };
            LicenseActivationService relService = CreateService(relConfigs, handler, environment: null);
            LicenseActivationResult relResult = await relService.ActivateAsync("KEY-REL");
            relResult.IsSuccess.Should().BeTrue();
            File.Exists(Path.Combine(baseFullDir, "lic.json")).Should().BeTrue();
            File.Exists(Path.Combine(baseFullDir, "proof.json")).Should().BeTrue();
        }
        finally
        {
            if (Directory.Exists(baseFullDir))
            {
                Directory.Delete(baseFullDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ActivateAsync_Returns_Failed_On_NonSuccess_Http_Status()
    {
        FakeHandler handler = new(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("bad key")
        }));
        LicenseConfigs configs = new() { Online = new OnlineLicenseConfigs { Endpoint = "https://license.example" } };
        LicenseActivationService service = CreateService(configs, handler);

        LicenseActivationResult result = await service.ActivateAsync("BAD");

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().Contain("BadRequest").And.Contain("bad key");
    }

    [Theory]
    [InlineData("null", "invalid activation proof")]
    [InlineData("{\"success\":false,\"error\":\"Key revoked\"}", "Key revoked")]
    [InlineData("{\"success\":true,\"proof\":null}", "invalid activation proof")]
    [InlineData("{\"success\":true,\"proof\":{\"signedLicensePayload\":null}}", "invalid activation proof")]
    public async Task ActivateAsync_Returns_Failed_When_Response_Payload_Invalid(string json, string expectedError)
    {
        FakeHandler handler = new(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        }));
        LicenseConfigs configs = new() { Online = new OnlineLicenseConfigs { Endpoint = "https://license.example" } };
        LicenseActivationService service = CreateService(configs, handler);

        LicenseActivationResult result = await service.ActivateAsync("KEY");

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().Contain(expectedError);
    }

    [Fact]
    public async Task ActivateAsync_Handles_HttpRequestException_TaskCanceledException_And_GeneralException()
    {
        LicenseConfigs configs = new() { Online = new OnlineLicenseConfigs { Endpoint = "https://license.example" } };

        LicenseActivationService netService = CreateService(
            configs,
            new FakeHandler(_ => throw new HttpRequestException("dns failed")));
        LicenseActivationResult netResult = await netService.ActivateAsync("KEY");
        netResult.IsSuccess.Should().BeFalse();
        netResult.Error.Should().Contain("Network error").And.Contain("dns failed");

        LicenseActivationService timeoutService = CreateService(
            configs,
            new FakeHandler(_ => throw new TaskCanceledException("timeout")));
        LicenseActivationResult timeoutResult = await timeoutService.ActivateAsync("KEY");
        timeoutResult.IsSuccess.Should().BeFalse();
        timeoutResult.Error.Should().Contain("Request timed out");

        LicenseActivationService unexpectedService = CreateService(
            configs,
            new FakeHandler(_ => throw new InvalidOperationException("boom")));
        LicenseActivationResult unexpectedResult = await unexpectedService.ActivateAsync("KEY");
        unexpectedResult.IsSuccess.Should().BeFalse();
        unexpectedResult.Error.Should().Contain("Unexpected error").And.Contain("boom");
    }

    [Fact]
    public async Task RefreshAsync_Returns_Failed_When_Endpoint_Missing_Or_No_Active_License()
    {
        LicenseActivationService noEndpoint = CreateService(new LicenseConfigs());
        (await noEndpoint.RefreshAsync()).Error.Should().Contain("endpoint not configured");

        using TempDir temp = new();
        IHostEnvironment env = CreateEnvironment(temp.Path);

        // No file
        LicenseActivationService noFile = CreateService(
            new LicenseConfigs
            {
                LicenseFilePath = "missing.json",
                Online = new OnlineLicenseConfigs { Endpoint = "https://license.example" }
            },
            environment: env);
        (await noFile.RefreshAsync()).Error.Should().Contain("No active license");

        // Null path
        LicenseActivationService nullPath = CreateService(
            new LicenseConfigs
            {
                LicenseFilePath = null,
                Online = new OnlineLicenseConfigs { Endpoint = "https://license.example" }
            },
            environment: env);
        (await nullPath.RefreshAsync()).Error.Should().Contain("No active license");

        // Corrupt JSON
        string corruptPath = Path.Combine(temp.Path, "corrupt.json");
        File.WriteAllText(corruptPath, "{not-valid");
        LicenseActivationService corrupt = CreateService(
            new LicenseConfigs
            {
                LicenseFilePath = corruptPath,
                Online = new OnlineLicenseConfigs { Endpoint = "https://license.example" }
            },
            environment: env);
        (await corrupt.RefreshAsync()).Error.Should().Contain("No active license");

        // FREE license
        string freePath = Path.Combine(temp.Path, "free.json");
        File.WriteAllText(freePath, JsonSerializer.Serialize(new LicensePayload { LicenseId = "FREE" }));
        LicenseActivationService freeService = CreateService(
            new LicenseConfigs
            {
                LicenseFilePath = freePath,
                Online = new OnlineLicenseConfigs { Endpoint = "https://license.example" }
            },
            environment: env);
        (await freeService.RefreshAsync()).Error.Should().Contain("No active license");

        // Null LicenseId
        string nullIdPath = Path.Combine(temp.Path, "nullid.json");
        File.WriteAllText(nullIdPath, JsonSerializer.Serialize(new LicensePayload { LicenseId = null }));
        LicenseActivationService nullIdService = CreateService(
            new LicenseConfigs
            {
                LicenseFilePath = nullIdPath,
                Online = new OnlineLicenseConfigs { Endpoint = "https://license.example" }
            },
            environment: env);
        (await nullIdService.RefreshAsync()).Error.Should().Contain("No active license");
    }

    [Fact]
    public async Task RefreshAsync_Handles_Success_HttpError_EmptyPayload_And_Exception()
    {
        using TempDir temp = new();
        string licPath = Path.Combine(temp.Path, "license.json");
        File.WriteAllText(licPath, JsonSerializer.Serialize(new LicensePayload
        {
            LicenseId = "LIC-ACTIVE",
            ServerNonce = "nonce-1"
        }));

        LicenseConfigs configs = new()
        {
            LicenseFilePath = licPath,
            Online = new OnlineLicenseConfigs { Endpoint = "https://license.example" }
        };

        // Success
        LicensePayload refreshed = new() { LicenseId = "LIC-ACTIVE", ServerNonce = "nonce-2" };
        LicenseActivationService okService = CreateService(
            configs,
            new FakeHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(refreshed)
            })));
        LicenseActivationResult okResult = await okService.RefreshAsync();
        okResult.IsSuccess.Should().BeTrue();
        okResult.Payload!.ServerNonce.Should().Be("nonce-2");
        File.ReadAllText(licPath).Should().Contain("nonce-2");

        // Non-success status
        LicenseActivationService errService = CreateService(
            configs,
            new FakeHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))));
        LicenseActivationResult errResult = await errService.RefreshAsync();
        errResult.IsSuccess.Should().BeFalse();
        errResult.Error.Should().Contain("Refresh failed");

        // Empty payload ("null")
        LicenseActivationService emptyService = CreateService(
            configs,
            new FakeHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("null", Encoding.UTF8, "application/json")
            })));
        LicenseActivationResult emptyResult = await emptyService.RefreshAsync();
        emptyResult.IsSuccess.Should().BeFalse();
        emptyResult.Error.Should().Contain("empty payload");

        // Exception
        LicenseActivationService exService = CreateService(
            configs,
            new FakeHandler(_ => throw new HttpRequestException("offline")));
        LicenseActivationResult exResult = await exService.RefreshAsync();
        exResult.IsSuccess.Should().BeFalse();
        exResult.Error.Should().Contain("Refresh error").And.Contain("offline");
    }

    [Fact]
    public async Task DeactivateAsync_Covers_NoLicense_Free_Online_Offline_ServerError_And_AlreadyDeleted()
    {
        using TempDir temp = new();

        // 1. No license file -> returns true
        LicenseActivationService noLic = CreateService(new LicenseConfigs { LicenseFilePath = Path.Combine(temp.Path, "none.json") });
        (await noLic.DeactivateAsync()).Should().BeTrue();

        // 2. FREE license -> returns true without deleting
        string freePath = Path.Combine(temp.Path, "free.json");
        File.WriteAllText(freePath, JsonSerializer.Serialize(new LicensePayload { LicenseId = "FREE" }));
        LicenseActivationService freeSvc = CreateService(new LicenseConfigs { LicenseFilePath = freePath });
        (await freeSvc.DeactivateAsync()).Should().BeTrue();
        File.Exists(freePath).Should().BeTrue();

        // 3. Active license with online endpoint -> posts deactivate and deletes local file
        string activePath = Path.Combine(temp.Path, "active.json");
        File.WriteAllText(activePath, JsonSerializer.Serialize(new LicensePayload { LicenseId = "LIC-DEL" }));
        bool calledServer = false;
        FakeHandler okHandler = new(_ =>
        {
            calledServer = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        LicenseActivationService onlineSvc = CreateService(
            new LicenseConfigs
            {
                LicenseFilePath = activePath,
                Online = new OnlineLicenseConfigs { Endpoint = "https://license.example" }
            },
            okHandler);
        (await onlineSvc.DeactivateAsync()).Should().BeTrue();
        calledServer.Should().BeTrue();
        File.Exists(activePath).Should().BeFalse();

        // 4. Active license without online endpoint -> skips HTTP and deletes local file
        string offlinePath = Path.Combine(temp.Path, "offline.json");
        File.WriteAllText(offlinePath, JsonSerializer.Serialize(new LicensePayload { LicenseId = "LIC-OFF" }));
        LicenseActivationService offlineSvc = CreateService(
            new LicenseConfigs { LicenseFilePath = offlinePath });
        (await offlineSvc.DeactivateAsync()).Should().BeTrue();
        File.Exists(offlinePath).Should().BeFalse();

        // 5. Active license where HTTP throws AND file is removed before final File.Exists check -> still returns true
        string errPath = Path.Combine(temp.Path, "err.json");
        File.WriteAllText(errPath, JsonSerializer.Serialize(new LicensePayload { LicenseId = "LIC-ERR" }));
        FakeHandler failHandler = new(_ =>
        {
            File.Delete(errPath);
            throw new HttpRequestException("server down");
        });
        LicenseActivationService errSvc = CreateService(
            new LicenseConfigs
            {
                LicenseFilePath = errPath,
                Online = new OnlineLicenseConfigs { Endpoint = "https://license.example" }
            },
            failHandler);
        (await errSvc.DeactivateAsync()).Should().BeTrue();
        File.Exists(errPath).Should().BeFalse();
    }

    private static LicenseActivationService CreateService(
        LicenseConfigs configs,
        HttpMessageHandler? handler = null,
        IHostEnvironment? environment = null)
    {
        ILicenseFingerprintProvider fp = Substitute.For<ILicenseFingerprintProvider>();
        fp.GetFingerprint().Returns("FP-TEST");
        IAssemblyHashCollector hashCollector = Substitute.For<IAssemblyHashCollector>();
        hashCollector.Collect().Returns([]);
        HttpClient httpClient = handler != null ? new HttpClient(handler) : new HttpClient();
        return new LicenseActivationService(configs, fp, new MJsonSerializeService(), hashCollector, environment, httpClient);
    }

    private static IHostEnvironment CreateEnvironment(
        string contentRootPath,
        string appName = "TestApp",
        string envName = "Development")
    {
        IHostEnvironment env = Substitute.For<IHostEnvironment>();
        env.ContentRootPath.Returns(contentRootPath);
        env.ApplicationName.Returns(appName);
        env.EnvironmentName.Returns(envName);
        return env;
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return responder(request);
        }
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "muonroi-governance-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
