namespace Muonroi.Governance.License;

/// <summary>
/// Represents the License Verifier.
/// </summary>
public sealed class LicenseVerifier
{
    private const string PublicKeyNotFoundError = "public key not found";

    private readonly LicenseConfigs configs;
    private readonly IHostEnvironment? environment;
    private readonly IMJsonSerializeService jsonSerializeService;
    private readonly IMLog<LicenseVerifier>? logger;
    private readonly LicenseTrustAnchors trustAnchors;

    /// <summary>
    /// Creates a verifier that trusts only the Muonroi root keys compiled into this assembly.
    /// </summary>
    public LicenseVerifier(
        LicenseConfigs configs,
        IHostEnvironment? environment,
        IMJsonSerializeService jsonSerializeService,
        IMLog<LicenseVerifier>? logger = null)
        : this(configs, environment, jsonSerializeService, logger, LicenseTrustAnchors.Embedded)
    {
    }

    /// <summary>
    /// Creates a verifier with explicit trust anchors (tests only; intentionally not public).
    /// </summary>
    internal LicenseVerifier(
        LicenseConfigs configs,
        IHostEnvironment? environment,
        IMJsonSerializeService jsonSerializeService,
        IMLog<LicenseVerifier>? logger,
        LicenseTrustAnchors trustAnchors)
    {
        this.configs = MGuard.NotNull(configs);
        this.environment = environment;
        this.jsonSerializeService = MGuard.NotNull(jsonSerializeService);
        this.logger = logger;
        this.trustAnchors = MGuard.NotNull(trustAnchors);
    }
    /// <summary>
    /// Executes the Verify Async operation.
    /// </summary>
    public async Task<LicenseState> VerifyAsync(
        LicensePayload? payload,
        ActivationProof? activationProof,
        string runtimeFingerprint)
    {
        await Task.CompletedTask;
        return Verify(payload, activationProof, runtimeFingerprint);
    }

    /// <summary>
    /// Synchronous verification method (backward compatibility).
    /// </summary>
    public LicenseState Verify(LicensePayload? payload, string runtimeFingerprint)
    {
        return Verify(payload, null, runtimeFingerprint);
    }

    /// <summary>
    /// Executes the Verify operation.
    /// </summary>
    public LicenseState Verify(
        LicensePayload? payload,
        ActivationProof? activationProof,
        string runtimeFingerprint)
    {
        if (activationProof?.SignedLicensePayload != null)
        {
            payload = activationProof.SignedLicensePayload;
        }

        // No license file = Free tier (always valid, limited features)
        if (payload is null)
        {
            return Finalize(LicenseState.CreateFree());
        }

        // Free license ID means explicit free tier
        if (payload.LicenseId == "FREE")
        {
            return Finalize(LicenseState.CreateFree());
        }

        if (payload.NotBefore.HasValue && payload.NotBefore.Value > DateTimeOffset.UtcNow)
        {
            return new LicenseState { IsValid = false, Error = "License not active yet.", Payload = payload };
        }

        if (payload.ExpiresAt.HasValue && payload.ExpiresAt.Value < DateTimeOffset.UtcNow)
        {
            return new LicenseState
            {
                IsValid = false,
                IsExpired = true,
                Error = "License expired.",
                Payload = payload
            };
        }

        if (!string.IsNullOrWhiteSpace(payload.Fingerprint) &&
            !payload.Fingerprint.Equals(runtimeFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return new LicenseState { IsValid = false, Error = "Software fingerprint mismatch.", Payload = payload };
        }

        // Deep Hardware Binding Check
        if (!string.IsNullOrWhiteSpace(payload.HardwareId) &&
            !payload.HardwareId.Equals(runtimeFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return new LicenseState { IsValid = false, Error = "Hardware binding mismatch. License is registered for another machine.", Payload = payload };
        }

        // Signature verification is always required for non-free licenses.
        // This prevents fake key / fake payload privilege escalation via config bypass.
        if (!VerifySignature(payload))
        {
            if (configs.SkipSignatureVerification)
            {
                logger?.Warn(
                    "[License] SkipSignatureVerification is ignored for non-free licenses. Signature validation is mandatory.");
            }
            logger?.Warn(
                "[License] Signature verification failed for license {LicenseId}. Falling back to restricted mode.",
                payload.LicenseId ?? "UNKNOWN");
            return new LicenseState { IsValid = false, Error = "Signature invalid.", Payload = payload };
        }

        // Determine tier based on AllowedFeatures
        string[] features = payload.AllowedFeatures ?? [];
        LicenseTier tier = DetermineTier(payload);
        ActivationProof? verifiedProof = null;
        if (activationProof != null)
        {
            string? proofError = VerifyActivationProof(activationProof, payload, runtimeFingerprint);
            if (proofError != null)
            {
                logger?.Warn("[License] Activation proof rejected for license {LicenseId}: {Error}",
                    payload.LicenseId ?? "UNKNOWN",
                    proofError);
                return new LicenseState { IsValid = false, Error = proofError, Payload = payload };
            }

            verifiedProof = activationProof;
            tier = activationProof.Tier;
            features = activationProof.Features ?? features;
        }

        return Finalize(new LicenseState
        {
            IsValid = true,
            Payload = payload,
            Tier = tier,
            ActivationProof = verifiedProof,
            LicenseId = verifiedProof?.LicenseId ?? payload.LicenseId,
            OrganizationName = verifiedProof?.OrganizationName,
            ExpiresAt = verifiedProof?.ExpiresAt ?? payload.ExpiresAt,
            Features = features
        });
    }

    private LicenseState Finalize(LicenseState state)
    {
        LicenseEnforcementMode mode = configs.GetEffectiveEnforcementMode(state.Tier);
        logger?.Info("[License] Verified tier: {Tier}. Enforcement Mode: {Mode}", state.Tier, mode);
        return state;
    }

    private static LicenseTier DetermineTier(LicensePayload payload)
    {
        if (payload.AllowedFeatures == null || payload.AllowedFeatures.Length == 0)
        {
            return LicenseTier.Licensed;
        }

        // Wildcard = Enterprise
        if (payload.AllowedFeatures.Contains("*"))
        {
            return LicenseTier.Enterprise;
        }

        return LicenseTier.Licensed;
    }

    private bool VerifySignature(LicensePayload payload)
    {
        if (string.IsNullOrWhiteSpace(payload.Signature))
        {
            return false;
        }

        using RSA? rsa = ResolveVerificationKey(payload.SigningKeyCertificate, out string? keyError);
        if (rsa is null)
        {
            logger?.Warn("[License] License payload signing key rejected for {LicenseId}: {Error}",
                payload.LicenseId ?? "UNKNOWN",
                keyError ?? "unknown");
            return false;
        }

        var signingData = new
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
        };
        string json = jsonSerializeService.Serialize(signingData);
        byte[] data = Encoding.UTF8.GetBytes(json);
        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(payload.Signature);
        }
        catch (FormatException ex)
        {
            logger?.Warn("[License] License payload signature for {LicenseId} is not valid base64: {Error}",
                payload.LicenseId ?? "UNKNOWN",
                ex.Message);
            return false;
        }

        return rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private string? VerifyActivationProof(ActivationProof proof, LicensePayload payload, string runtimeFingerprint)
    {
        // Only the machine-bound signature covers MachineFingerprint; the v1 Signature (kept for older
        // clients) does not, so accepting it would let a proof be copied to any machine.
        if (string.IsNullOrWhiteSpace(proof.MachineBoundSignature))
        {
            return "Activation proof is not machine-bound. Re-activate against the current license server.";
        }

        if (proof.SigningKeyCertificate != null &&
            !string.IsNullOrWhiteSpace(proof.SigningKeyId) &&
            !string.Equals(proof.SigningKeyId, proof.SigningKeyCertificate.KeyId, StringComparison.Ordinal))
        {
            return "Activation proof signing key id does not match its certificate.";
        }

        using RSA? rsa = ResolveVerificationKey(proof.SigningKeyCertificate, out string? keyError);
        if (rsa is null)
        {
            return keyError == PublicKeyNotFoundError
                ? "Activation proof public key not found."
                : $"Activation proof signing key untrusted: {keyError}";
        }

        byte[] signatureBytes;
        try
        {
            signatureBytes = Convert.FromBase64String(proof.MachineBoundSignature);
        }
        catch (FormatException ex)
        {
            logger?.Warn("[License] Activation proof signature is not valid base64: {Error}", ex.Message);
            return "Activation proof signature invalid.";
        }

        byte[] signedData = Encoding.UTF8.GetBytes(proof.GetMachineBoundSigningData());
        if (!rsa.VerifyData(signedData, signatureBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
        {
            return "Activation proof signature invalid.";
        }

        // The fingerprint is signed, so it cannot be edited; it must name the machine we are running on.
        // FingerprintScope.ProjectOnly yields a hardware-free fingerprint, keeping such licenses portable.
        if (string.IsNullOrWhiteSpace(proof.MachineFingerprint) ||
            !string.Equals(proof.MachineFingerprint, runtimeFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            logger?.Warn("[License] Activation proof {ProofId} was issued for another machine fingerprint.", proof.ProofId);
            return "Activation proof was issued for another machine. Re-activate on this machine.";
        }

        if (proof.SignedLicensePayload == null)
        {
            return "Activation proof payload missing.";
        }

        if (!string.Equals(proof.LicenseId, payload.LicenseId, StringComparison.Ordinal))
        {
            return "Activation proof license mismatch.";
        }

        // Compare to second precision — sub-second precision may differ due to serialization rounding
        // across the license server's top-level ExpiresAt vs SignedLicensePayload.ExpiresAt
        long proofSec   = proof.ExpiresAt.ToUniversalTime().Ticks / TimeSpan.TicksPerSecond;
        long payloadSec = payload.ExpiresAt.HasValue
            ? payload.ExpiresAt.Value.ToUniversalTime().Ticks / TimeSpan.TicksPerSecond
            : 0;
        if (proofSec != payloadSec)
        {
            return "Activation proof expiry mismatch.";
        }

        return null;
    }

    /// <summary>
    /// Resolves the key that must have produced a signature.
    /// <list type="bullet">
    /// <item>With a <see cref="SigningKeyCertificate"/>: the certified key, if the certificate chains to a compiled-in root.</item>
    /// <item>Without one: the key at <see cref="LicenseConfigs.PublicKeyPath"/>, accepted ONLY when it is a compiled-in
    /// root key. A host-supplied key file can no longer make a self-signed license valid.</item>
    /// </list>
    /// The caller owns the returned key.
    /// </summary>
    private RSA? ResolveVerificationKey(SigningKeyCertificate? certificate, out string? error)
    {
        if (certificate != null)
        {
            return trustAnchors.TryCreateCertifiedKey(certificate, DateTimeOffset.UtcNow, out error);
        }

        string? keyPath = ResolvePath(configs.PublicKeyPath, environment);
        if (string.IsNullOrWhiteSpace(keyPath))
        {
            error = PublicKeyNotFoundError;
            return null;
        }

        string publicKey;
        try
        {
            publicKey = MSecureFileReader.ReadKeyFile(keyPath);
        }
        catch (Exception ex)
        {
            logger?.Warn("[License] Could not read license public key {Path}: {Error}", keyPath, ex.Message);
            error = PublicKeyNotFoundError;
            return null;
        }

        RSA rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(publicKey.ToCharArray());
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            logger?.Warn("[License] License public key {Path} is not a valid RSA PEM: {Error}", keyPath, ex.Message);
            rsa.Dispose();
            error = "public key is not a valid RSA PEM";
            return null;
        }

        if (!trustAnchors.IsRootKey(rsa))
        {
            rsa.Dispose();
            error = "no signing key certificate was supplied and the configured public key is not a trusted Muonroi root key";
            return null;
        }

        error = null;
        return rsa;
    }

    private static string? ResolvePath(string? path, IHostEnvironment? environment)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (Path.IsPathRooted(path))
        {
            return path;
        }

        string root = !string.IsNullOrWhiteSpace(environment?.ContentRootPath)
            ? environment.ContentRootPath
            : AppContext.BaseDirectory;
        return Path.GetFullPath(Path.Combine(root, path));
    }
}
