namespace Muonroi.Governance.Tests;

/// <summary>
/// Activation proofs are bound to the fingerprint of the activating host by
/// <see cref="ActivationProof.MachineBoundSignature"/>: copying a proof to another machine, or editing its
/// fingerprint to name that machine, must not verify.
/// </summary>
public partial class LicenseVerifierTests
{
    private static (LicenseVerifier Verifier, LicensePayload Payload, TempDir Temp) MachineBindingSetup(RSA rsa)
    {
        TempDir temp = new();
        string pubKeyPath = Path.Combine(temp.Path, "pub.pem");
        File.WriteAllText(pubKeyPath, rsa.ExportRSAPublicKeyPem());
        MJsonSerializeService json = new();
        LicensePayload payload = CreateSignedPayload(rsa, json, "LIC-BIND", ["f1"], expiresAt: DateTimeOffset.UtcNow.AddDays(30));
        LicenseVerifier verifier = new(new LicenseConfigs { PublicKeyPath = pubKeyPath }, null, json, null, RootAnchors(rsa));
        return (verifier, payload, temp);
    }

    [Fact]
    public void Verify_Rejects_Proof_Copied_To_Another_Machine()
    {
        using RSA rsa = RSA.Create(2048);
        (LicenseVerifier verifier, LicensePayload payload, TempDir temp) = MachineBindingSetup(rsa);
        using TempDir _ = temp;
        ActivationProof proof = CreateSignedProof(rsa, payload, LicenseTier.Enterprise, ["*"], v1Only: false, machineFingerprint: "MACHINE-A");

        verifier.Verify(null, proof, "MACHINE-A").IsValid.Should().BeTrue();

        LicenseState copied = verifier.Verify(null, proof, "MACHINE-B");
        copied.IsValid.Should().BeFalse();
        copied.Error.Should().Contain("another machine");
    }

    [Fact]
    public void Verify_Rejects_Proof_Whose_Fingerprint_Was_Edited_To_Match_This_Machine()
    {
        using RSA rsa = RSA.Create(2048);
        (LicenseVerifier verifier, LicensePayload payload, TempDir temp) = MachineBindingSetup(rsa);
        using TempDir _ = temp;
        ActivationProof proof = CreateSignedProof(rsa, payload, LicenseTier.Enterprise, ["*"], v1Only: false, machineFingerprint: "MACHINE-A");

        proof.MachineFingerprint = "MACHINE-B";
        LicenseState edited = verifier.Verify(null, proof, "MACHINE-B");

        edited.IsValid.Should().BeFalse();
        edited.Error.Should().Contain("signature invalid");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Verify_Rejects_Proof_Signed_Without_A_Fingerprint(string? signedFingerprint)
    {
        using RSA rsa = RSA.Create(2048);
        (LicenseVerifier verifier, LicensePayload payload, TempDir temp) = MachineBindingSetup(rsa);
        using TempDir _ = temp;
        ActivationProof proof = CreateSignedProof(rsa, payload, LicenseTier.Enterprise, ["*"], v1Only: false, machineFingerprint: signedFingerprint);

        LicenseState state = verifier.Verify(null, proof, "MACHINE-A");

        state.IsValid.Should().BeFalse();
        state.Error.Should().Contain("another machine");
    }

    [Fact]
    public void Verify_Compares_Hex_Fingerprints_Case_Insensitively()
    {
        using RSA rsa = RSA.Create(2048);
        (LicenseVerifier verifier, LicensePayload payload, TempDir temp) = MachineBindingSetup(rsa);
        using TempDir _ = temp;
        ActivationProof proof = CreateSignedProof(rsa, payload, LicenseTier.Enterprise, ["*"], v1Only: false, machineFingerprint: "ABCDEF0123");

        verifier.Verify(null, proof, "abcdef0123").IsValid.Should().BeTrue();
    }
}
