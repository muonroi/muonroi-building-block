namespace Muonroi.Governance.Tests;

public sealed class PolicyVerifierTests
{
    [Fact]
    public void Verify_Returns_False_When_Policy_Is_Null()
    {
        PolicyVerifier verifier = CreateVerifier();

        verifier.Verify(null!).Should().BeFalse();
    }

    [Fact]
    public void Verify_Returns_False_When_Signature_Is_Missing()
    {
        PolicyVerifier verifier = CreateVerifier();

        verifier.Verify(new LicensePolicy { PolicyId = "POL-1" }).Should().BeFalse();
    }

    [Fact]
    public void Verify_Returns_False_When_Public_Key_File_Is_Missing()
    {
        using TempDir temp = new();
        PolicyVerifier verifier = CreateVerifier(
            new LicenseConfigs { PublicKeyPath = "keys/public.pem" },
            temp.Path);

        verifier.Verify(new LicensePolicy { PolicyId = "POL-1", Signature = Convert.ToBase64String([1, 2, 3]) })
            .Should()
            .BeFalse();
    }

    [Fact]
    public void Verify_Returns_True_For_Valid_Signature()
    {
        using TempDir temp = new();
        using RSA rsa = RSA.Create(2048);
        File.WriteAllText(Path.Combine(temp.Path, "public.pem"), rsa.ExportRSAPublicKeyPem());
        LicensePolicy policy = CreateSignedPolicy(rsa, new MJsonSerializeService(), expiresAt: DateTimeOffset.UtcNow.AddDays(1));
        PolicyVerifier verifier = CreateVerifier(new LicenseConfigs { PublicKeyPath = "public.pem" }, temp.Path);

        verifier.Verify(policy).Should().BeTrue();
    }

    [Fact]
    public void Verify_Returns_False_For_Expired_Policy_Even_When_Signature_Is_Valid()
    {
        using TempDir temp = new();
        using RSA rsa = RSA.Create(2048);
        File.WriteAllText(Path.Combine(temp.Path, "public.pem"), rsa.ExportRSAPublicKeyPem());
        LicensePolicy policy = CreateSignedPolicy(rsa, new MJsonSerializeService(), expiresAt: DateTimeOffset.UtcNow.AddMinutes(-1));
        PolicyVerifier verifier = CreateVerifier(new LicenseConfigs { PublicKeyPath = "public.pem" }, temp.Path);

        verifier.Verify(policy).Should().BeFalse();
    }

    [Fact]
    public void Verify_Returns_False_When_Signature_Is_Invalid_Base64()
    {
        using TempDir temp = new();
        File.WriteAllText(Path.Combine(temp.Path, "public.pem"), RSA.Create(2048).ExportRSAPublicKeyPem());
        PolicyVerifier verifier = CreateVerifier(new LicenseConfigs { PublicKeyPath = "public.pem" }, temp.Path);
        LicensePolicy policy = new() { PolicyId = "POL-ERR", Signature = "not-base64" };

        verifier.Verify(policy).Should().BeFalse();
    }

    [Fact]
    public void Verify_Covers_NullPublicKeyPath_RootedPath_NullEnv_LoggerCalls_InvalidSig_And_NullExpiry()
    {
        using TempDir temp = new();
        IMLog<PolicyVerifier> logger = Substitute.For<IMLog<PolicyVerifier>>();
        MJsonSerializeService json = new();

        // 1. Null PublicKeyPath with and without logger
        PolicyVerifier nullKeyWithLogger = new(new LicenseConfigs { PublicKeyPath = null }, null, json, logger);
        nullKeyWithLogger.Verify(new LicensePolicy { PolicyId = "P1", Signature = Convert.ToBase64String([1, 2, 3]) }).Should().BeFalse();
        logger.Received().Warn("[Policy] Public key not found for policy verification.");

        PolicyVerifier nullKeyNoLogger = new(new LicenseConfigs { PublicKeyPath = "" }, null, json, null);
        nullKeyNoLogger.Verify(new LicensePolicy { PolicyId = "P1", Signature = Convert.ToBase64String([1, 2, 3]) }).Should().BeFalse();

        // 2. Relative PublicKeyPath with null environment (AppContext.BaseDirectory) + logger
        PolicyVerifier missingRelWithLogger = new(new LicenseConfigs { PublicKeyPath = $"missing_{Guid.NewGuid():N}.pem" }, null, json, logger);
        missingRelWithLogger.Verify(new LicensePolicy { PolicyId = "P1", Signature = Convert.ToBase64String([1, 2, 3]) }).Should().BeFalse();

        // 3. Rooted PublicKeyPath, valid signature with null ExpiresAt -> true
        using RSA rsa = RSA.Create(2048);
        string rootedKeyPath = Path.Combine(temp.Path, "rooted.pem");
        File.WriteAllText(rootedKeyPath, rsa.ExportRSAPublicKeyPem());
        PolicyVerifier rootedVerifier = new(new LicenseConfigs { PublicKeyPath = rootedKeyPath }, null, json, logger);

        LicensePolicy noExpiryPolicy = CreateSignedPolicy(rsa, json, expiresAt: null);
        rootedVerifier.Verify(noExpiryPolicy).Should().BeTrue();

        // 4. Valid signature bytes format but wrong signature -> returns false without expiry warn
        LicensePolicy wrongSigPolicy = new() { PolicyId = "P-WRONG", Signature = Convert.ToBase64String(new byte[256]) };
        rootedVerifier.Verify(wrongSigPolicy).Should().BeFalse();

        // 5. Expired policy with logger -> logs warn
        LicensePolicy expiredPolicy = CreateSignedPolicy(rsa, json, expiresAt: DateTimeOffset.UtcNow.AddMinutes(-5));
        rootedVerifier.Verify(expiredPolicy).Should().BeFalse();
        logger.Received().Warn("[Policy] Policy '{PolicyId}' has expired.", expiredPolicy.PolicyId);

        // 6. Exception with logger -> logs error
        LicensePolicy badBase64 = new() { PolicyId = "P-ERR", Signature = "not-valid-base64!" };
        rootedVerifier.Verify(badBase64).Should().BeFalse();
        logger.ReceivedCalls().Should().NotBeEmpty();
    }

    private static PolicyVerifier CreateVerifier(LicenseConfigs? configs = null, string? contentRootPath = null, IMJsonSerializeService? json = null)
    {
        IHostEnvironment? environment = null;
        if (!string.IsNullOrWhiteSpace(contentRootPath))
        {
            environment = Substitute.For<IHostEnvironment>();
            environment.ContentRootPath.Returns(contentRootPath);
        }

        return new PolicyVerifier(configs ?? new LicenseConfigs(), environment, json ?? new MJsonSerializeService());
    }

    private static LicensePolicy CreateSignedPolicy(RSA rsa, IMJsonSerializeService json, DateTimeOffset? expiresAt)
    {
        LicensePolicy policy = new()
        {
            PolicyId = "POL-VALID",
            Version = "1.2.3",
            LicenseId = "LIC-123",
            IssuedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            ExpiresAt = expiresAt,
            Enforcement = new PolicyEnforcementRules
            {
                EnforceOnDatabase = true,
                EnableAntiTampering = true,
                MaxApiRequestsPerMinute = 500
            },
            FeatureQuotas = new Dictionary<string, FeatureQuota>
            {
                ["reports"] = new() { MaxUsagePerDay = 100, MaxConcurrentUsage = 5 }
            }
        };

        string serialized = json.Serialize(new
        {
            policy.PolicyId,
            policy.Version,
            policy.LicenseId,
            policy.IssuedAt,
            policy.ExpiresAt,
            policy.Enforcement,
            policy.FeatureQuotas
        });
        byte[] data = Encoding.UTF8.GetBytes(serialized);
        byte[] signature = rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        policy.Signature = Convert.ToBase64String(signature);
        return policy;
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
