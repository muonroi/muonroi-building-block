using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Muonroi.Grpc.Tests;

internal static class GrpcTestHelpers
{
    public static LicenseState CreateGrpcLicense(bool includeMultiTenant = false)
    {
        List<string> features = [FreeTierFeatures.Premium.Grpc];
        if (includeMultiTenant)
        {
            features.Add(FreeTierFeatures.Premium.MultiTenant);
        }

        return new LicenseState
        {
            IsValid = true,
            Tier = LicenseTier.Licensed,
            Features = [.. features]
        };
    }

    public static ActivityListener CreateGrpcActivityListener(List<Activity>? captured = null)
    {
        ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == GrpcRuntimeTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => captured?.Add(activity)
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    public static X509Certificate2 CreateSelfSignedCertificate(string subjectName = "CN=muonroi-grpc-test")
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new(subjectName, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(1));
    }
}

internal sealed class TestServerCallContext : ServerCallContext
{
    private readonly Dictionary<object, object> _userState = [];
    private readonly AuthContext _authContext = new("peer", new Dictionary<string, List<AuthProperty>>());

    public TestServerCallContext(
        string method = "/muonroi.test.Service/Call",
        Metadata? requestHeaders = null,
        CancellationToken cancellationToken = default)
    {
        MethodCore = method;
        RequestHeadersCore = requestHeaders ?? [];
        CancellationTokenCore = cancellationToken;
    }

    protected override string MethodCore { get; }
    protected override string HostCore => "localhost";
    protected override string PeerCore => "ipv4:127.0.0.1:5001";
    protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(5);
    protected override Metadata RequestHeadersCore { get; }
    protected override CancellationToken CancellationTokenCore { get; }
    protected override Metadata ResponseTrailersCore { get; } = [];
    protected override Status StatusCore { get; set; }
    protected override WriteOptions? WriteOptionsCore { get; set; }
    protected override AuthContext AuthContextCore => _authContext;
    protected override IDictionary<object, object> UserStateCore => _userState;

    protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options)
    {
        throw new NotSupportedException();
    }

    protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders)
    {
        return Task.CompletedTask;
    }
}
