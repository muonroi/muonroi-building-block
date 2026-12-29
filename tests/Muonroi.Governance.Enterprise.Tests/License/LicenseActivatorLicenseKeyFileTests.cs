namespace Muonroi.Governance.Enterprise.Tests.License;

/// <summary>
/// Regression tests for reading the license key from <c>LicenseFilePath</c>:
/// the license server's generate response uses camelCase <c>licenseKey</c>, older
/// files use PascalCase <c>LicenseKey</c>, and a raw key file must keep working.
/// Each test asserts the key actually sent in the activation request.
/// </summary>
[Collection("EnvVarSequential")]
public sealed class LicenseActivatorLicenseKeyFileTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string? _origEnvKey;

    public LicenseActivatorLicenseKeyFileTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "muonroi-lic-keyfile", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _origEnvKey = Environment.GetEnvironmentVariable("MUONROI_LICENSE_KEY");
        Environment.SetEnvironmentVariable("MUONROI_LICENSE_KEY", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("MUONROI_LICENSE_KEY", _origEnvKey);
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Theory]
    // Server generate response shape (camelCase, with sibling fields)
    [InlineData(
        "{\"licenseKey\":\"ENT-CAMEL-123\",\"tier\":\"Enterprise\",\"expiresAt\":\"2027-12-28T00:00:00Z\"}",
        "ENT-CAMEL-123")]
    // Legacy PascalCase file
    [InlineData("{\"LicenseKey\":\"ENT-PASCAL-123\"}", "ENT-PASCAL-123")]
    // Any other casing
    [InlineData("{\"LICENSEKEY\":\"ENT-UPPER-123\"}", "ENT-UPPER-123")]
    // Nested inside a wrapper object
    [InlineData("{\"license\":{\"licenseKey\":\"ENT-NESTED-123\"}}", "ENT-NESTED-123")]
    // Top-level key wins over a nested one
    [InlineData(
        "{\"license\":{\"licenseKey\":\"ENT-NESTED-123\"},\"licenseKey\":\"ENT-TOP-123\"}",
        "ENT-TOP-123")]
    public async Task ActivateAsync_JsonLicenseFile_SendsExtractedKey(string fileContent, string expectedKey)
    {
        (LicenseActivator activator, CapturingHandler handler) = CreateActivator(fileContent);

        await activator.ActivateAsync();

        SentLicenseKey(handler).Should().Be(expectedKey);
    }

    [Fact]
    public async Task ActivateAsync_RawKeyFile_SendsTrimmedKey()
    {
        (LicenseActivator activator, CapturingHandler handler) = CreateActivator("  ENT-RAW-123\n");

        await activator.ActivateAsync();

        SentLicenseKey(handler).Should().Be("ENT-RAW-123");
    }

    [Fact]
    public async Task ActivateAsync_JsonWithoutLicenseKey_ThrowsAndSendsNothing()
    {
        (LicenseActivator activator, CapturingHandler handler) =
            CreateActivator("{\"tier\":\"Enterprise\",\"organization\":\"Acme\"}");

        await Assert.ThrowsAsync<LicenseException>(() => activator.ActivateAsync());

        handler.ActivateRequestBody.Should().BeNull();
    }

    [Fact]
    public async Task ActivateAsync_JsonWithEmptyLicenseKey_ThrowsAndSendsNothing()
    {
        (LicenseActivator activator, CapturingHandler handler) = CreateActivator("{\"licenseKey\":\"  \"}");

        await Assert.ThrowsAsync<LicenseException>(() => activator.ActivateAsync());

        handler.ActivateRequestBody.Should().BeNull();
    }

    [Fact]
    public async Task ActivateAsync_JsonWithoutLicenseKey_FallsBackToEnvironmentVariable()
    {
        Environment.SetEnvironmentVariable("MUONROI_LICENSE_KEY", "ENT-ENV-123");
        (LicenseActivator activator, CapturingHandler handler) = CreateActivator("{\"tier\":\"Enterprise\"}");

        await activator.ActivateAsync();

        SentLicenseKey(handler).Should().Be("ENT-ENV-123");
    }

    private (LicenseActivator Activator, CapturingHandler Handler) CreateActivator(string licenseFileContent)
    {
        string keyFile = Path.Combine(_tempDir, "license.json");
        File.WriteAllText(keyFile, licenseFileContent);

        LicenseConfigs configs = new()
        {
            LicenseFilePath = keyFile,
            ActivationProofPath = Path.Combine(_tempDir, "proof.json"),
            ActivationJwtPath = Path.Combine(_tempDir, "jwt.txt"),
            PublicKeyPath = Path.Combine(_tempDir, "public.pem"),
            SkipAssemblyWhitelist = true
        };
        configs.Online.Endpoint = "https://license.muonroi.com";

        CapturingHandler handler = new();
        IHttpClientFactory httpFactory = Substitute.For<IHttpClientFactory>();
        httpFactory.CreateClient("LicenseServer").Returns(_ => new HttpClient(handler));

        LicenseActivator activator = new(
            httpFactory,
            configs,
            new MJsonSerializeService(),
            Substitute.For<IAssemblyHashCollector>(),
            null,
            Substitute.For<IMLog<LicenseActivator>>());
        return (activator, handler);
    }

    private static string? SentLicenseKey(CapturingHandler handler)
    {
        handler.ActivateRequestBody.Should().NotBeNull();
        using JsonDocument doc = JsonDocument.Parse(handler.ActivateRequestBody!);
        foreach (JsonProperty property in doc.RootElement.EnumerateObject())
        {
            if (string.Equals(property.Name, "licenseKey", StringComparison.OrdinalIgnoreCase))
            {
                return property.Value.GetString();
            }
        }

        return null;
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string? ActivateRequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/api/v1/activate"))
            {
                ActivateRequestBody = request.Content is null
                    ? null
                    : await request.Content.ReadAsStringAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new ActivationResponse
                    {
                        Success = true,
                        Proof = new ActivationProof { LicenseId = "LIC-1" }
                    })
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }
}
