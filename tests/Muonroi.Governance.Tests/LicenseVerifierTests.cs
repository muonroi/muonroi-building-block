namespace Muonroi.Governance.Tests;

public partial class LicenseVerifierTests
{
    private static LicenseVerifier CreateVerifier()
    {
        LicenseConfigs configs = new();
        IMJsonSerializeService json = Substitute.For<IMJsonSerializeService>();
        return new LicenseVerifier(configs, null, json);
    }

    /// <summary>Treats the test key as a trusted root (the production root key is compiled in).</summary>
    private static LicenseTrustAnchors RootAnchors(RSA rsa)
    {
        return new LicenseTrustAnchors(new Dictionary<string, string> { ["test-root"] = rsa.ExportSubjectPublicKeyInfoPem() });
    }

    [Fact]
    public void Verify_Returns_Free_When_Payload_Is_Null()
    {
        LicenseVerifier verifier = CreateVerifier();

        LicenseState result = verifier.Verify(null, null, "fingerprint-123");

        result.IsValid.Should().BeTrue();
        result.Tier.Should().Be(LicenseTier.Free);
    }

    [Fact]
    public void Verify_Returns_Free_When_LicenseId_Is_FREE()
    {
        LicenseVerifier verifier = CreateVerifier();
        LicensePayload payload = new() { LicenseId = "FREE" };

        LicenseState result = verifier.Verify(payload, null, "fingerprint-123");

        result.IsValid.Should().BeTrue();
        result.Tier.Should().Be(LicenseTier.Free);
    }

    [Fact]
    public void Verify_Returns_Invalid_When_NotBefore_Is_In_Future()
    {
        LicenseVerifier verifier = CreateVerifier();
        LicensePayload payload = new()
        {
            LicenseId = "LIC-001",
            NotBefore = DateTimeOffset.UtcNow.AddDays(1)
        };

        LicenseState result = verifier.Verify(payload, null, "fingerprint-123");

        result.IsValid.Should().BeFalse();
        result.Error.Should().Contain("not active yet");
    }

    [Fact]
    public void Verify_Returns_Invalid_When_Expired()
    {
        LicenseVerifier verifier = CreateVerifier();
        LicensePayload payload = new()
        {
            LicenseId = "LIC-001",
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(-1)
        };

        LicenseState result = verifier.Verify(payload, null, "fingerprint-123");

        result.IsValid.Should().BeFalse();
        result.IsExpired.Should().BeTrue();
        result.Error.Should().Contain("expired");
    }

    [Fact]
    public void Verify_Returns_Invalid_When_Fingerprint_Mismatch()
    {
        LicenseVerifier verifier = CreateVerifier();
        LicensePayload payload = new()
        {
            LicenseId = "LIC-001",
            Fingerprint = "expected-fp"
        };

        LicenseState result = verifier.Verify(payload, null, "different-fp");

        result.IsValid.Should().BeFalse();
        result.Error.Should().Contain("fingerprint mismatch");
    }

    [Fact]
    public void Verify_Returns_Invalid_When_HardwareId_Mismatch()
    {
        LicenseVerifier verifier = CreateVerifier();
        LicensePayload payload = new()
        {
            LicenseId = "LIC-001",
            HardwareId = "expected-hw"
        };

        LicenseState result = verifier.Verify(payload, null, "different-hw");

        result.IsValid.Should().BeFalse();
        result.Error.Should().Contain("Hardware binding mismatch");
    }

    [Fact]
    public void Verify_Returns_Invalid_When_Signature_Is_Missing()
    {
        LicenseVerifier verifier = CreateVerifier();
        LicensePayload payload = new()
        {
            LicenseId = "LIC-001"
            // No signature
        };

        LicenseState result = verifier.Verify(payload, null, "fingerprint-123");

        result.IsValid.Should().BeFalse();
        result.Error.Should().Contain("Signature invalid");
    }

    [Fact]
    public async Task VerifyAsync_Delegates_To_Verify()
    {
        LicenseVerifier verifier = CreateVerifier();

        LicenseState result = await verifier.VerifyAsync(null, null, "fp");

        result.IsValid.Should().BeTrue();
        result.Tier.Should().Be(LicenseTier.Free);
    }

    [Fact]
    public void Verify_Two_Arg_Overload_Passes_Null_Proof()
    {
        LicenseVerifier verifier = CreateVerifier();
        LicensePayload payload = new() { LicenseId = "FREE" };

        LicenseState result = verifier.Verify(payload, "fp");

        result.IsValid.Should().BeTrue();
        result.Tier.Should().Be(LicenseTier.Free);
    }

    [Fact]
    public void Verify_Uses_ActivationProof_Payload_When_Available()
    {
        LicenseVerifier verifier = CreateVerifier();
        LicensePayload proofPayload = new() { LicenseId = "FREE" };
        ActivationProof proof = new()
        {
            SignedLicensePayload = proofPayload
        };

        LicenseState result = verifier.Verify(null, proof, "fp");

        result.IsValid.Should().BeTrue();
        result.Tier.Should().Be(LicenseTier.Free);
    }

    [Fact]
    public void Verify_Logs_SkipSignatureVerification_Warning_And_Handles_Null_LicenseId()
    {
        IMLog<LicenseVerifier> logger = Substitute.For<IMLog<LicenseVerifier>>();
        LicenseConfigs configs = new() { SkipSignatureVerification = true, PublicKeyPath = null };
        LicenseVerifier verifier = new(configs, null, new MJsonSerializeService(), logger);
        LicensePayload payload = new() { LicenseId = null, Signature = "sig" };

        LicenseState result = verifier.Verify(payload, null, "fp");

        result.IsValid.Should().BeFalse();
        result.Error.Should().Be("Signature invalid.");
        logger.Received().Warn(
            "[License] SkipSignatureVerification is ignored for non-free licenses. Signature validation is mandatory.");
        logger.Received().Warn(
            "[License] Signature verification failed for license {LicenseId}. Falling back to restricted mode.",
            "UNKNOWN");
    }

    [Fact]
    public void Verify_Returns_Invalid_When_PublicKey_File_Missing_Or_Signature_Tampered()
    {
        using TempDir temp = new();
        IHostEnvironment env = CreateEnvironment(temp.Path);
        MJsonSerializeService json = new();

        // Missing key file (relative path)
        LicenseVerifier missingKeyVerifier = new(
            new LicenseConfigs { PublicKeyPath = "keys/missing.pem" },
            env,
            json);
        LicenseState missingKeyResult = missingKeyVerifier.Verify(
            new LicensePayload { LicenseId = "LIC-1", Signature = Convert.ToBase64String([1, 2, 3]) },
            null,
            "fp");
        missingKeyResult.IsValid.Should().BeFalse();

        // Missing key file with null environment (AppContext.BaseDirectory fallback)
        LicenseVerifier nullEnvVerifier = new(
            new LicenseConfigs { PublicKeyPath = $"missing_{Guid.NewGuid():N}.pem" },
            null,
            json);
        nullEnvVerifier.Verify(
            new LicensePayload { LicenseId = "LIC-1", Signature = Convert.ToBase64String([1, 2, 3]) },
            null,
            "fp").IsValid.Should().BeFalse();

        // Valid key file (rooted path), wrong signature bytes
        using RSA rsa = RSA.Create(2048);
        string pubKeyPath = Path.Combine(temp.Path, "pub.pem");
        File.WriteAllText(pubKeyPath, rsa.ExportRSAPublicKeyPem());

        LicenseVerifier badSigVerifier = new(new LicenseConfigs { PublicKeyPath = pubKeyPath }, null, json, null, RootAnchors(rsa));
        LicenseState badSigResult = badSigVerifier.Verify(
            new LicensePayload { LicenseId = "LIC-1", Signature = Convert.ToBase64String(new byte[256]) },
            null,
            "fp");
        badSigResult.IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData(null, LicenseTier.Licensed)]
    [InlineData(new string[0], LicenseTier.Licensed)]
    [InlineData(new[] { "feature.a" }, LicenseTier.Licensed)]
    [InlineData(new[] { "*" }, LicenseTier.Enterprise)]
    public void Verify_Succeeds_For_Valid_Signed_Payload_And_Determines_Tier(string[]? features, LicenseTier expectedTier)
    {
        using TempDir temp = new();
        using RSA rsa = RSA.Create(2048);
        string pubKeyPath = Path.Combine(temp.Path, "pub.pem");
        File.WriteAllText(pubKeyPath, rsa.ExportRSAPublicKeyPem());
        MJsonSerializeService json = new();
        IMLog<LicenseVerifier> logger = Substitute.For<IMLog<LicenseVerifier>>();

        LicensePayload payload = CreateSignedPayload(
            rsa,
            json,
            licenseId: "LIC-VALID",
            allowedFeatures: features,
            fingerprint: "FP-MATCH",
            hardwareId: "FP-MATCH",
            notBefore: DateTimeOffset.UtcNow.AddDays(-1),
            expiresAt: DateTimeOffset.UtcNow.AddDays(30));

        LicenseVerifier verifier = new(new LicenseConfigs { PublicKeyPath = pubKeyPath }, null, json, logger, RootAnchors(rsa));
        LicenseState state = verifier.Verify(payload, null, "fp-match");

        state.IsValid.Should().BeTrue();
        state.Tier.Should().Be(expectedTier);
        state.LicenseId.Should().Be("LIC-VALID");
        state.ActivationProof.Should().BeNull();
        state.Features.Should().BeEquivalentTo(features ?? []);
        logger.Received().Info("[License] Verified tier: {Tier}. Enforcement Mode: {Mode}", expectedTier, Arg.Any<LicenseEnforcementMode>());
    }

    [Fact]
    public void Verify_With_ActivationProof_Accepts_MachineBound_Proof_And_Rejects_V1_Only_Proof()
    {
        using TempDir temp = new();
        using RSA rsa = RSA.Create(2048);
        string pubKeyPath = Path.Combine(temp.Path, "pub.pem");
        File.WriteAllText(pubKeyPath, rsa.ExportRSAPublicKeyPem());
        MJsonSerializeService json = new();
        DateTimeOffset expiresAt = DateTimeOffset.UtcNow.AddDays(60);

        // 1. Machine-bound proof with custom features
        LicensePayload payload = CreateSignedPayload(rsa, json, "LIC-PROOF-1", ["f1"], expiresAt: expiresAt);
        ActivationProof currentProof = CreateSignedProof(
            rsa,
            payload,
            LicenseTier.Enterprise,
            features: ["*"],
            v1Only: false);

        LicenseVerifier verifier = new(new LicenseConfigs { PublicKeyPath = pubKeyPath }, null, json, null, RootAnchors(rsa));
        LicenseState currentState = verifier.Verify(null, currentProof, "fp");

        currentState.IsValid.Should().BeTrue();
        currentState.Tier.Should().Be(LicenseTier.Enterprise);
        currentState.OrganizationName.Should().Be("Acme Corp");
        currentState.ActivationProof.Should().BeSameAs(currentProof);
        currentState.Features.Should().Contain("*");

        // 2. Null proof.Features falls back to payload features
        ActivationProof noFeaturesProof = CreateSignedProof(rsa, payload, LicenseTier.Licensed, features: null, v1Only: false);
        LicenseState noFeaturesState = verifier.Verify(null, noFeaturesProof, "fp");
        noFeaturesState.IsValid.Should().BeTrue();
        noFeaturesState.Tier.Should().Be(LicenseTier.Licensed);
        noFeaturesState.Features.Should().Contain("f1");

        // 3. A proof carrying only the v1 signature (older server) does not cover the fingerprint: rejected
        ActivationProof v1OnlyProof = CreateSignedProof(rsa, payload, LicenseTier.Licensed, features: null, v1Only: true);
        LicenseState v1OnlyState = verifier.Verify(null, v1OnlyProof, "fp");
        v1OnlyState.IsValid.Should().BeFalse();
        v1OnlyState.Error.Should().Contain("not machine-bound");
    }

    [Fact]
    public void Verify_With_ActivationProof_Rejects_Invalid_Proof_Conditions()
    {
        using TempDir temp = new();
        using RSA rsa = RSA.Create(2048);
        string pubKeyPath = Path.Combine(temp.Path, "pub.pem");
        File.WriteAllText(pubKeyPath, rsa.ExportRSAPublicKeyPem());
        MJsonSerializeService json = new();
        IMLog<LicenseVerifier> logger = Substitute.For<IMLog<LicenseVerifier>>();
        DateTimeOffset expiresAt = DateTimeOffset.UtcNow.AddDays(60);

        LicenseVerifier verifier = new(new LicenseConfigs { PublicKeyPath = pubKeyPath }, null, json, logger, RootAnchors(rsa));
        LicensePayload validPayload = CreateSignedPayload(rsa, json, "LIC-PROOF-ERR", ["f1"], expiresAt: expiresAt);

        // 1. Missing machine-bound signature
        ActivationProof noSigProof = new()
        {
            ProofId = "P1",
            LicenseId = "LIC-PROOF-ERR",
            ExpiresAt = expiresAt,
            SignedLicensePayload = validPayload,
            Signature = "",
            MachineBoundSignature = ""
        };
        LicenseState noSig = verifier.Verify(null, noSigProof, "fp");
        noSig.IsValid.Should().BeFalse();
        noSig.Error.Should().Contain("not machine-bound");

        // 2. Invalid machine-bound signature
        ActivationProof badSigProof = new()
        {
            ProofId = "P2",
            LicenseId = "LIC-PROOF-ERR",
            ExpiresAt = expiresAt,
            SignedLicensePayload = validPayload,
            MachineFingerprint = "fp",
            MachineBoundSignature = Convert.ToBase64String(new byte[256])
        };
        LicenseState badSig = verifier.Verify(null, badSigProof, "fp");
        badSig.IsValid.Should().BeFalse();
        badSig.Error.Should().Contain("signature invalid");

        // 3. Proof SignedLicensePayload is null (caller passes valid payload + signed proof with null SignedLicensePayload)
        ActivationProof nullInnerPayloadProof = CreateSignedProof(rsa, validPayload, LicenseTier.Enterprise, ["*"], v1Only: false);
        nullInnerPayloadProof.SignedLicensePayload = null;
        LicenseState nullInner = verifier.Verify(validPayload, nullInnerPayloadProof, "fp");
        nullInner.IsValid.Should().BeFalse();
        nullInner.Error.Should().Contain("payload missing");

        // 4. LicenseId mismatch
        ActivationProof mismatchIdProof = CreateSignedProof(rsa, validPayload, LicenseTier.Enterprise, ["*"], v1Only: false, proofLicenseId: "LIC-OTHER");
        LicenseState mismatchId = verifier.Verify(null, mismatchIdProof, "fp");
        mismatchId.IsValid.Should().BeFalse();
        mismatchId.Error.Should().Contain("license mismatch");

        // 5. Expiry mismatch (non-null payload expiry vs different proof expiry)
        ActivationProof mismatchExpProof = CreateSignedProof(rsa, validPayload, LicenseTier.Enterprise, ["*"], v1Only: false, proofExpiresAt: expiresAt.AddHours(2));
        LicenseState mismatchExp = verifier.Verify(null, mismatchExpProof, "fp");
        mismatchExp.IsValid.Should().BeFalse();
        mismatchExp.Error.Should().Contain("expiry mismatch");

        // 6. Expiry mismatch when payload.ExpiresAt is null
        LicensePayload noExpPayload = CreateSignedPayload(rsa, json, "LIC-NOEXP", ["f1"], expiresAt: null);
        ActivationProof expOnNullPayloadProof = CreateSignedProof(rsa, noExpPayload, LicenseTier.Enterprise, ["*"], v1Only: false, proofExpiresAt: expiresAt);
        LicenseState mismatchNullExp = verifier.Verify(null, expOnNullPayloadProof, "fp");
        mismatchNullExp.IsValid.Should().BeFalse();
        mismatchNullExp.Error.Should().Contain("expiry mismatch");

        // 7. PublicKeyPath becomes null or key unreadable between VerifySignature and VerifyActivationProof
        LicenseConfigs mutatingConfigs = new() { PublicKeyPath = pubKeyPath };
        IMJsonSerializeService mutatingJson = Substitute.For<IMJsonSerializeService>();
        mutatingJson.Serialize(Arg.Any<object>()).Returns(call =>
        {
            string res = json.Serialize(call.Arg<object>());
            mutatingConfigs.PublicKeyPath = null;
            return res;
        });
        ActivationProof validProof = CreateSignedProof(rsa, validPayload, LicenseTier.Enterprise, ["*"], v1Only: false);
        LicenseVerifier mutatingVerifier1 = new(mutatingConfigs, null, mutatingJson, null, RootAnchors(rsa));
        LicenseState keyNullState = mutatingVerifier1.Verify(null, validProof, "fp");
        keyNullState.IsValid.Should().BeFalse();
        keyNullState.Error.Should().Contain("public key not found");

        // Key file deleted between VerifySignature and VerifyActivationProof
        string tempKeyPath = Path.Combine(temp.Path, "temp-pub.pem");
        File.WriteAllText(tempKeyPath, rsa.ExportRSAPublicKeyPem());
        LicenseConfigs deletingConfigs = new() { PublicKeyPath = tempKeyPath };
        IMJsonSerializeService deletingJson = Substitute.For<IMJsonSerializeService>();
        deletingJson.Serialize(Arg.Any<object>()).Returns(call =>
        {
            string res = json.Serialize(call.Arg<object>());
            if (File.Exists(tempKeyPath))
            {
                File.Delete(tempKeyPath);
            }
            return res;
        });
        LicenseVerifier mutatingVerifier2 = new(deletingConfigs, null, deletingJson, null, RootAnchors(rsa));
        LicenseState keyDeletedState = mutatingVerifier2.Verify(null, validProof, "fp");
        keyDeletedState.IsValid.Should().BeFalse();
        keyDeletedState.Error.Should().Contain("public key not found");
    }

    private static LicensePayload CreateSignedPayload(
        RSA rsa,
        IMJsonSerializeService json,
        string licenseId,
        string[]? allowedFeatures = null,
        string? fingerprint = null,
        string? hardwareId = null,
        DateTimeOffset? notBefore = null,
        DateTimeOffset? expiresAt = null)
    {
        LicensePayload payload = new()
        {
            LicenseId = licenseId,
            ProjectId = "proj-1",
            TenantId = "tenant-1",
            AllowedFeatures = allowedFeatures,
            Fingerprint = fingerprint,
            HardwareId = hardwareId,
            ServerNonce = "nonce-1",
            NotBefore = notBefore,
            ExpiresAt = expiresAt
        };

        string signingJson = json.Serialize(new
        {
            payload.LicenseId,
            payload.ProjectId,
            payload.TenantId,
            payload.AllowedFeatures,
            payload.Fingerprint,
            payload.HardwareId,
            payload.ServerNonce,
            payload.NotBefore,
            payload.ExpiresAt
        });
        byte[] sig = rsa.SignData(Encoding.UTF8.GetBytes(signingJson), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        payload.Signature = Convert.ToBase64String(sig);
        return payload;
    }

    /// <summary>
    /// Signs a proof the way the current license server does: v1 <see cref="ActivationProof.Signature"/> plus
    /// <see cref="ActivationProof.MachineBoundSignature"/>. <paramref name="v1Only"/> mimics a proof from an older
    /// server (no machine-bound signature).
    /// </summary>
    private static ActivationProof CreateSignedProof(
        RSA rsa,
        LicensePayload payload,
        LicenseTier tier,
        string[]? features,
        bool v1Only,
        string? proofLicenseId = null,
        DateTimeOffset? proofExpiresAt = null,
        string? machineFingerprint = "fp")
    {
        ActivationProof proof = new()
        {
            ProofId = "PROOF-1",
            LicenseId = proofLicenseId ?? payload.LicenseId ?? string.Empty,
            OrganizationName = "Acme Corp",
            Tier = tier,
            ActivatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            ExpiresAt = proofExpiresAt ?? payload.ExpiresAt ?? DateTimeOffset.UtcNow.AddDays(30),
            ActivatedEnvironment = "Production",
            MaxSeats = 10,
            Features = features!,
            MachineFingerprint = machineFingerprint,
            SignedLicensePayload = payload
        };

        proof.Signature = Sign(rsa, proof.GetSigningData());
        if (!v1Only)
        {
            proof.MachineBoundSignature = Sign(rsa, proof.GetMachineBoundSigningData());
        }

        return proof;
    }

    private static string Sign(RSA rsa, string data) =>
        Convert.ToBase64String(rsa.SignData(Encoding.UTF8.GetBytes(data), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

    private static IHostEnvironment CreateEnvironment(string contentRootPath)
    {
        IHostEnvironment env = Substitute.For<IHostEnvironment>();
        env.ContentRootPath.Returns(contentRootPath);
        return env;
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
