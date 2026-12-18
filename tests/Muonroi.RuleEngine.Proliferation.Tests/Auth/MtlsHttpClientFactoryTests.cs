using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Muonroi.RuleEngine.Proliferation.Tests.Auth;

public sealed class MtlsHttpClientFactoryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _pfxNoPassPath;
    private readonly string _p12WithPassPath;
    private readonly string _pemPath;
    private readonly string _caCertPath;
    private readonly X509Certificate2 _selfSignedCert;

    public MtlsHttpClientFactoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"mtls-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        using RSA rsa = RSA.Create(2048);
        CertificateRequest req = new("CN=mtls-test-client", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, false));
        _selfSignedCert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

        _pfxNoPassPath = Path.Combine(_tempDir, "client.pfx");
        File.WriteAllBytes(_pfxNoPassPath, _selfSignedCert.Export(X509ContentType.Pfx));

        _p12WithPassPath = Path.Combine(_tempDir, "client.p12");
        File.WriteAllBytes(_p12WithPassPath, _selfSignedCert.Export(X509ContentType.Pfx, "s3cr3t"));

        _pemPath = Path.Combine(_tempDir, "client.pem");
        string certPem = _selfSignedCert.ExportCertificatePem();
        string keyPem = rsa.ExportPkcs8PrivateKeyPem();
        File.WriteAllText(_pemPath, certPem + "\n" + keyPem);

        _caCertPath = Path.Combine(_tempDir, "ca.cer");
        File.WriteAllBytes(_caCertPath, _selfSignedCert.Export(X509ContentType.Cert));
    }

    public void Dispose()
    {
        _selfSignedCert.Dispose();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void CreateClient_PfxWithoutPassword_CachesPerProjectId()
    {
        Mock<IMLog<MtlsHttpClientFactory>> logger = new();
        MtlsHttpClientFactory factory = new(logger.Object);
        MtlsConfig config = new() { CertificatePath = _pfxNoPassPath };

        HttpClient client1 = factory.CreateClient("proj-1", config);
        HttpClient client2 = factory.CreateClient("proj-1", config);
        HttpClient client3 = factory.CreateClient("proj-2", config);

        client1.Should().BeSameAs(client2);
        client3.Should().NotBeSameAs(client1);
    }

    [Fact]
    public void CreateClient_P12WithPassword_And_Pem_LoadCertificates()
    {
        MtlsHttpClientFactory factory = new();

        HttpClient p12Client = factory.CreateClient("proj-p12", new MtlsConfig
        {
            CertificatePath = _p12WithPassPath,
            CertificatePassword = "s3cr3t"
        });
        p12Client.Should().NotBeNull();

        HttpClient pemClient = factory.CreateClient("proj-pem", new MtlsConfig
        {
            CertificatePath = _pemPath
        });
        pemClient.Should().NotBeNull();
    }

    [Fact]
    public void CreateClient_WithCaCertificate_ConfiguresCustomServerValidationCallback()
    {
        MtlsHttpClientFactory factory = new();
        HttpClient client = factory.CreateClient("proj-ca", new MtlsConfig
        {
            CertificatePath = _pfxNoPassPath,
            CaCertificatePath = _caCertPath
        });

        FieldInfo? handlerField = typeof(HttpMessageInvoker).GetField("_handler", BindingFlags.Instance | BindingFlags.NonPublic);
        handlerField.Should().NotBeNull();
        HttpClientHandler handler = handlerField!.GetValue(client).Should().BeOfType<HttpClientHandler>().Subject;
        handler.ServerCertificateCustomValidationCallback.Should().NotBeNull();

        using HttpRequestMessage req = new(HttpMethod.Get, "https://example.test");
        Func<HttpRequestMessage, X509Certificate2?, X509Chain?, System.Net.Security.SslPolicyErrors, bool> cb =
            handler.ServerCertificateCustomValidationCallback!;

        // Null cert or null chain returns false
        cb(req, null, new X509Chain(), System.Net.Security.SslPolicyErrors.None).Should().BeFalse();
        cb(req, _selfSignedCert, null, System.Net.Security.SslPolicyErrors.None).Should().BeFalse();

        // Valid self-signed cert verified against itself as CA returns true
        using X509Chain chain = new();
        cb(req, _selfSignedCert, chain, System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors).Should().BeTrue();
    }
}
