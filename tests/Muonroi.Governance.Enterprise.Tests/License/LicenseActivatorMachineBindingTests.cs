using System.Security.Cryptography;
using System.Text;

namespace Muonroi.Governance.Enterprise.Tests.License;

/// <summary>
/// The activation proof is signed for the fingerprint the activator sends, and the verifier compares it with
/// the runtime <see cref="ILicenseFingerprintProvider"/>. Both sides must therefore use the same provider, and the
/// provider must honour <see cref="LicenseFingerprintScope"/> so ProjectOnly proofs stay portable.
/// </summary>
public sealed class LicenseActivatorMachineBindingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "muonroi-activator-binding-tests", Guid.NewGuid().ToString("N"));

    public LicenseActivatorMachineBindingTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task ActivateAsync_Sends_The_Runtime_Fingerprint_Provider_Value()
    {
        LicenseConfigs configs = new()
        {
            Mode = LicenseMode.Online,
            LicenseFilePath = Path.Combine(_root, "license.txt"),
            ActivationProofPath = Path.Combine(_root, "activation-proof.json"),
            SkipAssemblyWhitelist = true,
            Online = new OnlineLicenseConfigs { Endpoint = "https://license.muonroi.com" }
        };
        await File.WriteAllTextAsync(configs.LicenseFilePath!, "TEST_KEY");

        ILicenseFingerprintProvider fingerprints = Substitute.For<ILicenseFingerprintProvider>();
        fingerprints.GetFingerprint().Returns("RUNTIME-FINGERPRINT");

        string? sentFingerprint = null;
        HttpClient httpClient = new(new CapturingHandler(async request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/api/v1/activate", StringComparison.OrdinalIgnoreCase))
            {
                ActivationRequest? body = await request.Content!.ReadFromJsonAsync<ActivationRequest>();
                sentFingerprint = body?.MachineFingerprint;
                ActivationProof proof = new() { LicenseId = "LIC-1", Tier = LicenseTier.Licensed, Signature = "sig" };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new ActivationResponse { Success = true, Proof = proof })
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        {
            BaseAddress = new Uri("https://license.muonroi.com")
        };
        IHttpClientFactory httpClientFactory = Substitute.For<IHttpClientFactory>();
        httpClientFactory.CreateClient(Arg.Any<string>()).Returns(httpClient);
        IHostEnvironment hostEnvironment = Substitute.For<IHostEnvironment>();
        hostEnvironment.ContentRootPath.Returns(_root);

        LicenseActivator activator = new(
            httpClientFactory,
            configs,
            new MJsonSerializeService(),
            Substitute.For<IAssemblyHashCollector>(),
            hostEnvironment,
            Substitute.For<IMLog<LicenseActivator>>(),
            fingerprints);

        await activator.ActivateAsync();

        sentFingerprint.Should().Be("RUNTIME-FINGERPRINT");
    }

    [Fact]
    public void FingerprintProvider_ProjectOnly_Is_Hardware_Free_And_Differs_From_MachineAndProject()
    {
        IHostEnvironment environment = Substitute.For<IHostEnvironment>();
        environment.ApplicationName.Returns("Acme.Api");

        string projectOnly = new FingerprintProvider(
            new LicenseConfigs { FingerprintScope = LicenseFingerprintScope.ProjectOnly, ProjectSeed = "seed-1", FingerprintSalt = "salt" },
            environment).GetFingerprint();
        string machineAndProject = new FingerprintProvider(
            new LicenseConfigs { FingerprintScope = LicenseFingerprintScope.MachineAndProject, ProjectSeed = "seed-1", FingerprintSalt = "salt" },
            environment).GetFingerprint();

        string expectedProjectOnly = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("Acme.Api|seed-1|salt")));
        projectOnly.Should().Be(expectedProjectOnly);
        machineAndProject.Should().NotBe(projectOnly);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private sealed class CapturingHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request);
    }
}
