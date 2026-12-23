namespace Muonroi.Governance.Tests;

/// <summary>
/// Root-of-trust tests: a license is valid only when its signing key chains to a compiled-in root key.
/// Regression for the bypass where a host generated its own RSA keypair, self-signed an Enterprise
/// license and pointed <see cref="LicenseConfigs.PublicKeyPath"/> at its own public key.
/// </summary>
public partial class LicenseVerifierTests
{
    private const string TestRootId = "test-root";

    [Fact]
    public void Verify_Rejects_SelfSigned_Enterprise_Payload_With_Host_Supplied_PublicKey()
    {
        using TempDir temp = new();
        using RSA attacker = RSA.Create(2048);
        string pubKeyPath = Path.Combine(temp.Path, "attacker.pem");
        File.WriteAllText(pubKeyPath, attacker.ExportRSAPublicKeyPem());
        MJsonSerializeService json = new();
        LicensePayload forged = CreateSignedPayload(attacker, json, "LIC-FORGED", ["*"], expiresAt: DateTimeOffset.UtcNow.AddDays(30));

        // Public constructor = production trust anchors only.
        LicenseVerifier verifier = new(new LicenseConfigs { PublicKeyPath = pubKeyPath }, null, json);
        LicenseState state = verifier.Verify(forged, null, "fp");

        state.IsValid.Should().BeFalse();
        state.Tier.Should().Be(LicenseTier.Free);
        state.Error.Should().Be("Signature invalid.");
    }

    [Fact]
    public void Verify_Rejects_SelfSigned_Enterprise_ActivationProof_With_Host_Supplied_PublicKey()
    {
        using TempDir temp = new();
        using RSA attacker = RSA.Create(2048);
        string pubKeyPath = Path.Combine(temp.Path, "attacker.pem");
        File.WriteAllText(pubKeyPath, attacker.ExportRSAPublicKeyPem());
        MJsonSerializeService json = new();
        LicensePayload forged = CreateSignedPayload(attacker, json, "LIC-FORGED", ["*"], expiresAt: DateTimeOffset.UtcNow.AddDays(30));
        ActivationProof forgedProof = CreateSignedProof(attacker, forged, LicenseTier.Enterprise, ["*"], useLegacy: false);

        LicenseVerifier verifier = new(new LicenseConfigs { PublicKeyPath = pubKeyPath }, null, json);
        LicenseState state = verifier.Verify(null, forgedProof, "fp");

        state.IsValid.Should().BeFalse();
        state.Tier.Should().Be(LicenseTier.Free);
    }

    [Fact]
    public void Verify_Rejects_SelfSigned_Certificate_Chain_Against_Production_Anchors()
    {
        // Attacker builds a full chain with their own "root": still untrusted, the root is not compiled in.
        using RSA attackerRoot = RSA.Create(2048);
        using RSA attackerKey = RSA.Create(2048);
        MJsonSerializeService json = new();
        LicensePayload forged = CreateSignedPayload(attackerKey, json, "LIC-FORGED", ["*"], expiresAt: DateTimeOffset.UtcNow.AddDays(30));
        forged.SigningKeyCertificate = Certify(attackerRoot, attackerKey, "key-forged", LicenseTrustAnchors.ProductionRootKeyId);

        LicenseVerifier verifier = new(new LicenseConfigs(), null, json);

        verifier.Verify(forged, null, "fp").IsValid.Should().BeFalse();
    }

    [Fact]
    public void Verify_Accepts_Payload_Signed_By_Root_Certified_Key_Without_PublicKeyPath()
    {
        using RSA root = RSA.Create(2048);
        using RSA signingKey = RSA.Create(2048);
        MJsonSerializeService json = new();
        LicensePayload payload = CreateSignedPayload(signingKey, json, "LIC-CERT", ["*"], expiresAt: DateTimeOffset.UtcNow.AddDays(30));
        payload.SigningKeyCertificate = Certify(root, signingKey, "key-1");

        LicenseVerifier verifier = new(new LicenseConfigs(), null, json, null, RootAnchors(root));
        LicenseState state = verifier.Verify(payload, null, "fp");

        state.IsValid.Should().BeTrue();
        state.Tier.Should().Be(LicenseTier.Enterprise);
    }

    [Fact]
    public void Verify_Accepts_Payload_And_Proof_Signed_By_Different_Rotated_Keys()
    {
        // The license server rotates its signing key: the payload was signed at issuance (key A),
        // the activation proof later (key B). Each carries its own root-signed certificate.
        using RSA root = RSA.Create(2048);
        using RSA keyA = RSA.Create(2048);
        using RSA keyB = RSA.Create(2048);
        MJsonSerializeService json = new();
        LicensePayload payload = CreateSignedPayload(keyA, json, "LIC-ROTATED", ["*"], expiresAt: DateTimeOffset.UtcNow.AddDays(30));
        payload.SigningKeyCertificate = Certify(root, keyA, "key-A");
        ActivationProof proof = CreateSignedProof(keyB, payload, LicenseTier.Enterprise, ["*"], useLegacy: false);
        proof.SigningKeyId = "key-B";
        proof.SigningKeyCertificate = Certify(root, keyB, "key-B");

        LicenseVerifier verifier = new(new LicenseConfigs(), null, json, null, RootAnchors(root));
        LicenseState state = verifier.Verify(null, proof, "fp");

        state.IsValid.Should().BeTrue(state.Error);
        state.Tier.Should().Be(LicenseTier.Enterprise);
        state.ActivationProof.Should().BeSameAs(proof);
    }

    [Fact]
    public void Verify_Rejects_Certificate_Signed_By_Untrusted_Root()
    {
        using RSA trustedRoot = RSA.Create(2048);
        using RSA otherRoot = RSA.Create(2048);
        using RSA signingKey = RSA.Create(2048);
        MJsonSerializeService json = new();
        LicensePayload payload = CreateSignedPayload(signingKey, json, "LIC-OTHER-ROOT", ["*"], expiresAt: DateTimeOffset.UtcNow.AddDays(30));
        payload.SigningKeyCertificate = Certify(otherRoot, signingKey, "key-1");
        IMLog<LicenseVerifier> logger = Substitute.For<IMLog<LicenseVerifier>>();

        LicenseVerifier verifier = new(new LicenseConfigs(), null, json, logger, RootAnchors(trustedRoot));

        verifier.Verify(payload, null, "fp").IsValid.Should().BeFalse();
        logger.Received().Warn(
            "[License] License payload signing key rejected for {LicenseId}: {Error}",
            "LIC-OTHER-ROOT",
            "Signing key certificate signature for 'key-1' is invalid.");
    }

    [Fact]
    public void Verify_Rejects_Certificate_With_Unknown_Root_Id()
    {
        using RSA root = RSA.Create(2048);
        using RSA signingKey = RSA.Create(2048);
        MJsonSerializeService json = new();
        LicensePayload payload = CreateSignedPayload(signingKey, json, "LIC-UNKNOWN-ROOT", ["*"], expiresAt: DateTimeOffset.UtcNow.AddDays(30));
        payload.SigningKeyCertificate = Certify(root, signingKey, "key-1", rootKeyId: "some-other-root");

        LicenseVerifier verifier = new(new LicenseConfigs(), null, json, null, RootAnchors(root));

        verifier.Verify(payload, null, "fp").IsValid.Should().BeFalse();
    }

    [Fact]
    public void Verify_Rejects_Certificate_With_Substituted_Public_Key()
    {
        // A genuine certificate whose public key is swapped for the attacker's key no longer matches the root signature.
        using RSA root = RSA.Create(2048);
        using RSA genuineKey = RSA.Create(2048);
        using RSA attacker = RSA.Create(2048);
        MJsonSerializeService json = new();
        SigningKeyCertificate certificate = Certify(root, genuineKey, "key-1");
        certificate.PublicKeyPem = attacker.ExportRSAPublicKeyPem();
        LicensePayload forged = CreateSignedPayload(attacker, json, "LIC-SWAP", ["*"], expiresAt: DateTimeOffset.UtcNow.AddDays(30));
        forged.SigningKeyCertificate = certificate;

        LicenseVerifier verifier = new(new LicenseConfigs(), null, json, null, RootAnchors(root));

        verifier.Verify(forged, null, "fp").IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData(-30, -1)]
    [InlineData(1, 30)]
    public void Verify_Rejects_Certificate_Outside_Validity_Window(int notBeforeDays, int notAfterDays)
    {
        using RSA root = RSA.Create(2048);
        using RSA signingKey = RSA.Create(2048);
        MJsonSerializeService json = new();
        LicensePayload payload = CreateSignedPayload(signingKey, json, "LIC-WINDOW", ["*"], expiresAt: DateTimeOffset.UtcNow.AddDays(30));
        payload.SigningKeyCertificate = Certify(
            root,
            signingKey,
            "key-1",
            notBefore: DateTimeOffset.UtcNow.AddDays(notBeforeDays),
            notAfter: DateTimeOffset.UtcNow.AddDays(notAfterDays));

        LicenseVerifier verifier = new(new LicenseConfigs(), null, json, null, RootAnchors(root));

        verifier.Verify(payload, null, "fp").IsValid.Should().BeFalse();
    }

    [Fact]
    public void Verify_Rejects_Proof_When_SigningKeyId_Does_Not_Match_Certificate()
    {
        using RSA root = RSA.Create(2048);
        using RSA signingKey = RSA.Create(2048);
        MJsonSerializeService json = new();
        LicensePayload payload = CreateSignedPayload(signingKey, json, "LIC-KID", ["*"], expiresAt: DateTimeOffset.UtcNow.AddDays(30));
        payload.SigningKeyCertificate = Certify(root, signingKey, "key-1");
        ActivationProof proof = CreateSignedProof(signingKey, payload, LicenseTier.Enterprise, ["*"], useLegacy: false);
        proof.SigningKeyId = "key-other";
        proof.SigningKeyCertificate = Certify(root, signingKey, "key-1");

        LicenseVerifier verifier = new(new LicenseConfigs(), null, json, null, RootAnchors(root));
        LicenseState state = verifier.Verify(null, proof, "fp");

        state.IsValid.Should().BeFalse();
        state.Error.Should().Contain("does not match its certificate");
    }

    [Fact]
    public void Verify_Rejects_Proof_Certificate_From_Untrusted_Root_With_Reason()
    {
        using RSA root = RSA.Create(2048);
        using RSA otherRoot = RSA.Create(2048);
        using RSA signingKey = RSA.Create(2048);
        MJsonSerializeService json = new();
        LicensePayload payload = CreateSignedPayload(signingKey, json, "LIC-PROOF-ROOT", ["*"], expiresAt: DateTimeOffset.UtcNow.AddDays(30));
        payload.SigningKeyCertificate = Certify(root, signingKey, "key-1");
        ActivationProof proof = CreateSignedProof(signingKey, payload, LicenseTier.Enterprise, ["*"], useLegacy: false);
        proof.SigningKeyCertificate = Certify(otherRoot, signingKey, "key-1");

        LicenseVerifier verifier = new(new LicenseConfigs(), null, json, null, RootAnchors(root));
        LicenseState state = verifier.Verify(null, proof, "fp");

        state.IsValid.Should().BeFalse();
        state.Error.Should().StartWith("Activation proof signing key untrusted:");
    }

    [Fact]
    public void Embedded_Anchors_Contain_Production_Root_And_Reject_Arbitrary_Keys()
    {
        using RSA arbitrary = RSA.Create(2048);

        LicenseTrustAnchors.Embedded.IsRootKey(arbitrary).Should().BeFalse();
        LicenseTrustAnchors.ProductionRootKeyId.Should().Be("muonroi-license-root-2026");
    }

    private static SigningKeyCertificate Certify(
        RSA root,
        RSA signingKey,
        string keyId,
        string rootKeyId = TestRootId,
        DateTimeOffset? notBefore = null,
        DateTimeOffset? notAfter = null)
    {
        SigningKeyCertificate certificate = new()
        {
            KeyId = keyId,
            PublicKeyPem = signingKey.ExportRSAPublicKeyPem(),
            RootKeyId = rootKeyId,
            NotBefore = notBefore ?? DateTimeOffset.UtcNow.AddDays(-1),
            NotAfter = notAfter ?? DateTimeOffset.UtcNow.AddDays(365)
        };
        byte[] signature = root.SignData(
            Encoding.UTF8.GetBytes(certificate.GetSigningData()),
            HashAlgorithmName.SHA384,
            RSASignaturePadding.Pkcs1);
        certificate.Signature = Convert.ToBase64String(signature);
        return certificate;
    }
}
