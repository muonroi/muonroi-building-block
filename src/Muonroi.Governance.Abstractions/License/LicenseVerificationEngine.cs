using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Muonroi.Core.Abstractions.Interfaces;
using Muonroi.Core.Abstractions.Security;
using Muonroi.Core.Abstractions.SeedWorks;

namespace Muonroi.Governance.License;

/// <summary>
/// Single-source root public keys trusted to certify license-server signing keys across both
/// <c>Muonroi.Governance</c> and <c>Muonroi.SecurityTesting.Enterprise</c>.
/// <para>
/// The trust anchors are compiled in and deliberately NOT configurable: a host that could point
/// verification at its own key (the old <see cref="LicenseConfigs.PublicKeyPath"/> behaviour) could
/// self-sign an Enterprise license. Tests construct custom anchors through the internal constructor.
/// </para>
/// </summary>
internal sealed class LicenseTrustAnchors
{
    /// <summary>Identifier of the production Muonroi license root key.</summary>
    internal const string ProductionRootKeyId = "muonroi-license-root-2026";

    private const string ProductionRootPublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MIICIjANBgkqhkiG9w0BAQEFAAOCAg8AMIICCgKCAgEA4jVkooxVTDMqmjWcUqW9
        4ZTUt+0S9SfXs0DOTkNT3K44fa0mf4FxYlyxwH1O7oqXEyPIG/pV/0+6ZNNZzb6z
        /hSAqLJP2mTsHFBj3FfbtJMX7jN7zVFPGI8OjSC+CqLegFAXzsnLOtJSLE/NGGNT
        KEpRzE7OgOM6S3XQCjpxAsJN7SgV11F+l4ptXso8sIAj+ZCXYiP3VH0se+6rQ26a
        CSLGFnfvApSBlpefBtGaE2l97SplmcRlSvlYbF9PV0gSr92cOYV3p40qnAPwqeIe
        JCeCxkDh1LD31LI2I+2LJThW5UevfKHmRdwoozVXdD4AcRHg84IwzSJnJr6NMHl3
        DXZc1L7OO77FCcWp67HOp4fDs9y8Q3PZ0kMsUOzQI1bAs7YoqMR9rrPw38qD2Utw
        dH+F/UgYP/EfaY6Z7lp/UPeU1PckWXC5Krf2mzulHuxyfIcyDrnRHXKq9ywgVByT
        ONSaIpeutufNg7peAlHlIbkwX+rYYbLe+SjSx/kOvMW2I06OCJ7GJWPgHiPfyysW
        S3wdi92/2ffnG3SzAENvChk3x84ASHihEBFaSzmgYnSnmkOw3ICofade467hh4tL
        QGbmjVSQzanO/a0UPzVYpYob1GQ/THS+ufVX5jqZ3OsqPy7Gau5v+gL/3TxKWTSS
        k00E7ILoMxaTRnMXUsSlsr0CAwEAAQ==
        -----END PUBLIC KEY-----
        """;

    private readonly Dictionary<string, byte[]> _rootSpkiById;

    /// <summary>Anchors containing only the production Muonroi root key.</summary>
    internal static LicenseTrustAnchors Embedded { get; } = new(
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ProductionRootKeyId] = ProductionRootPublicKeyPem
        });

    /// <summary>Creates anchors from root key id → PEM public key pairs.</summary>
    internal LicenseTrustAnchors(IReadOnlyDictionary<string, string> rootPublicKeyPemById)
    {
        MGuard.NotNull(rootPublicKeyPemById);
        _rootSpkiById = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> entry in rootPublicKeyPemById)
        {
            using RSA rsa = RSA.Create();
            rsa.ImportFromPem(entry.Value);
            _rootSpkiById[entry.Key] = rsa.ExportSubjectPublicKeyInfo();
        }
    }

    /// <summary>True when <paramref name="key"/> is one of the trusted root keys itself.</summary>
    internal bool IsRootKey(RSA key)
    {
        MGuard.NotNull(key);
        byte[] spki = key.ExportSubjectPublicKeyInfo();
        return _rootSpkiById.Values.Any(root => root.AsSpan().SequenceEqual(spki));
    }

    /// <summary>
    /// Verifies <paramref name="certificate"/> against the trusted roots and, on success, returns the
    /// certified signing key. The caller owns (and must dispose) the returned key.
    /// </summary>
    internal RSA? TryCreateCertifiedKey(SigningKeyCertificate certificate, DateTimeOffset now, out string? error)
    {
        MGuard.NotNull(certificate);

        if (!_rootSpkiById.TryGetValue(certificate.RootKeyId ?? string.Empty, out byte[]? rootSpki))
        {
            error = $"Signing key certificate root '{certificate.RootKeyId}' is not trusted.";
            return null;
        }

        if (now < certificate.NotBefore || now > certificate.NotAfter)
        {
            error = $"Signing key certificate for '{certificate.KeyId}' is outside its validity window.";
            return null;
        }

        byte[] signature;
        string signingData;
        try
        {
            signature = Convert.FromBase64String(certificate.Signature ?? string.Empty);
            signingData = certificate.GetSigningData();
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or ArgumentException)
        {
            error = $"Signing key certificate for '{certificate.KeyId}' is malformed: {ex.Message}";
            return null;
        }

        using RSA root = RSA.Create();
        root.ImportSubjectPublicKeyInfo(rootSpki, out _);
        if (!root.VerifyData(Encoding.UTF8.GetBytes(signingData), signature, HashAlgorithmName.SHA384, RSASignaturePadding.Pkcs1))
        {
            error = $"Signing key certificate signature for '{certificate.KeyId}' is invalid.";
            return null;
        }

        RSA signingKey = RSA.Create();
        signingKey.ImportFromPem(certificate.PublicKeyPem);
        error = null;
        return signingKey;
    }
}

/// <summary>
/// Single-source deterministic license fingerprint calculator shared by <c>Muonroi.Governance</c>
/// and <c>Muonroi.SecurityTesting.Enterprise</c>.
/// </summary>
internal static class LicenseFingerprintCalculator
{
    internal static string Compute(LicenseConfigs configs, IHostEnvironment? environment)
    {
        MGuard.NotNull(configs);
        string appName = environment?.ApplicationName ?? "MUONROI_APP";
        string projectSeed = configs.ProjectSeed ?? "DEFAULT_SEED";

        // ProjectOnly: bind to project identity only (no hardware/OS) so the same license
        // runs on any machine (dev / UAT / prod). MachineAndProject (default) also binds hardware.
        string[] parts = configs.FingerprintScope == LicenseFingerprintScope.ProjectOnly
            ?
            [
                appName,
                projectSeed
            ]
            :
            [
                GetHardwareId(),
                Environment.OSVersion.Platform.ToString(),
                appName,
                projectSeed
            ];

        string raw = string.Join("|", parts) + "|" + (configs.FingerprintSalt ?? string.Empty);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash);
    }

    private static string GetHardwareId()
    {
        string machine = Environment.MachineName;
        string os = RuntimeInformation.OSDescription;
        string arch = RuntimeInformation.OSArchitecture.ToString();
        string proc = Environment.ProcessorCount.ToString(CultureInfo.InvariantCulture);
        return $"{machine}|{os}|{arch}|{proc}";
    }
}

internal sealed class AbstractionsLicenseFingerprintProvider(
    LicenseConfigs configs,
    IHostEnvironment? environment) : ILicenseFingerprintProvider
{
    public string GetFingerprint() => LicenseFingerprintCalculator.Compute(configs, environment);
}

/// <summary>
/// Single-source cryptographic license payload and activation-proof verifier shared by
/// <c>Muonroi.Governance</c> and <c>Muonroi.SecurityTesting.Enterprise</c> without pulling any
/// runtime implementation package.
/// </summary>
internal sealed class LicenseVerificationEngine
{
    private const string PublicKeyNotFoundError = "public key not found";

    private static readonly JsonSerializerOptions ProofJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly LicenseConfigs _configs;
    private readonly IHostEnvironment? _environment;
    private readonly IMJsonSerializeService _jsonSerializeService;
    private readonly LicenseTrustAnchors _trustAnchors;
    private readonly Action<string, object?[]>? _logInfo;
    private readonly Action<string, object?[]>? _logWarn;

    internal LicenseVerificationEngine(
        LicenseConfigs configs,
        IHostEnvironment? environment,
        IMJsonSerializeService? jsonSerializeService = null,
        LicenseTrustAnchors? trustAnchors = null,
        Action<string, object?[]>? logInfo = null,
        Action<string, object?[]>? logWarn = null)
    {
        _configs = MGuard.NotNull(configs);
        _environment = environment;
        _jsonSerializeService = jsonSerializeService ?? new MJsonSerializeService();
        _trustAnchors = trustAnchors ?? LicenseTrustAnchors.Embedded;
        _logInfo = logInfo;
        _logWarn = logWarn;
    }

    internal ActivationProof? LoadActivationProof()
    {
        string? proofPath = ResolvePath(_configs.ActivationProofPath, _environment);
        if (string.IsNullOrWhiteSpace(proofPath) || !File.Exists(proofPath))
        {
            return null;
        }

        try
        {
            string proofContent = File.ReadAllText(proofPath);
            return JsonSerializer.Deserialize<ActivationProof>(proofContent, ProofJsonOptions); // MBB002-exempt: tolerant proof deserialization boundary
        }
        catch (Exception ex)
        {
            _logWarn?.Invoke("[License] Could not load activation proof {Path}: {Error}", [proofPath, ex.Message]);
            return null;
        }
    }

    internal LicensePayload? LoadPayload(ActivationProof? cachedProof = null)
    {
        string? path = ResolvePath(_configs.LicenseFilePath, _environment);
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            try
            {
                string content = File.ReadAllText(path);
                LicensePayload? payload = _jsonSerializeService.Deserialize<LicensePayload>(content);
                if (payload is not null && !string.IsNullOrWhiteSpace(payload.LicenseId))
                {
                    return payload;
                }
            }
            catch (Exception ex)
            {
                _logWarn?.Invoke("[License] Could not load license payload {Path}: {Error}", [path, ex.Message]);
            }
        }

        ActivationProof? proof = cachedProof ?? LoadActivationProof();
        return proof?.SignedLicensePayload;
    }

    internal LicenseState Verify(
        LicensePayload? payload,
        ActivationProof? activationProof,
        string runtimeFingerprint)
    {
        if (activationProof?.SignedLicensePayload is not null)
        {
            payload = activationProof.SignedLicensePayload;
        }

        if (payload is null || string.Equals(payload.LicenseId, "FREE", StringComparison.Ordinal))
        {
            return FinalizeState(LicenseState.CreateFree());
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

        if (!string.IsNullOrWhiteSpace(payload.Fingerprint)
            && !payload.Fingerprint.Equals(runtimeFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return new LicenseState { IsValid = false, Error = "Software fingerprint mismatch.", Payload = payload };
        }

        if (!string.IsNullOrWhiteSpace(payload.HardwareId)
            && !payload.HardwareId.Equals(runtimeFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return new LicenseState
            {
                IsValid = false,
                Error = "Hardware binding mismatch. License is registered for another machine.",
                Payload = payload
            };
        }

        if (!VerifySignature(payload))
        {
            if (_configs.SkipSignatureVerification)
            {
                _logWarn?.Invoke(
                    "[License] SkipSignatureVerification is ignored for non-free licenses. Signature validation is mandatory.",
                    []);
            }

            _logWarn?.Invoke(
                "[License] Signature verification failed for license {LicenseId}. Falling back to restricted mode.",
                [payload.LicenseId ?? "UNKNOWN"]);
            return new LicenseState { IsValid = false, Error = "Signature invalid.", Payload = payload };
        }

        string[] features = payload.AllowedFeatures ?? [];
        LicenseTier tier = DetermineTier(payload);
        ActivationProof? verifiedProof = null;
        if (activationProof is not null)
        {
            string? proofError = VerifyActivationProof(activationProof, payload, runtimeFingerprint);
            if (proofError is not null)
            {
                _logWarn?.Invoke(
                    "[License] Activation proof rejected for license {LicenseId}: {Error}",
                    [payload.LicenseId ?? "UNKNOWN", proofError]);
                return new LicenseState { IsValid = false, Error = proofError, Payload = payload };
            }

            verifiedProof = activationProof;
            tier = activationProof.Tier;
            features = activationProof.Features ?? features;
        }

        return FinalizeState(new LicenseState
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

    private LicenseState FinalizeState(LicenseState state)
    {
        LicenseEnforcementMode mode = _configs.GetEffectiveEnforcementMode(state.Tier);
        _logInfo?.Invoke("[License] Verified tier: {Tier}. Enforcement Mode: {Mode}", [state.Tier, mode]);
        return state;
    }

    private static LicenseTier DetermineTier(LicensePayload payload)
    {
        if (payload.AllowedFeatures is null || payload.AllowedFeatures.Length == 0)
        {
            return LicenseTier.Licensed;
        }

        return payload.AllowedFeatures.Contains("*", StringComparer.Ordinal)
            ? LicenseTier.Enterprise
            : LicenseTier.Licensed;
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
            _logWarn?.Invoke(
                "[License] License payload signing key rejected for {LicenseId}: {Error}",
                [payload.LicenseId ?? "UNKNOWN", keyError ?? "unknown"]);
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
        string json = _jsonSerializeService.Serialize(signingData);
        byte[] data = Encoding.UTF8.GetBytes(json);

        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(payload.Signature);
        }
        catch (FormatException ex)
        {
            _logWarn?.Invoke(
                "[License] License payload signature for {LicenseId} is not valid base64: {Error}",
                [payload.LicenseId ?? "UNKNOWN", ex.Message]);
            return false;
        }

        return rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private string? VerifyActivationProof(ActivationProof proof, LicensePayload payload, string runtimeFingerprint)
    {
        if (string.IsNullOrWhiteSpace(proof.MachineBoundSignature))
        {
            return "Activation proof is not machine-bound. Re-activate against the current license server.";
        }

        if (proof.SigningKeyCertificate is not null
            && !string.IsNullOrWhiteSpace(proof.SigningKeyId)
            && !string.Equals(proof.SigningKeyId, proof.SigningKeyCertificate.KeyId, StringComparison.Ordinal))
        {
            return "Activation proof signing key id does not match its certificate.";
        }

        using RSA? rsa = ResolveVerificationKey(proof.SigningKeyCertificate, out string? keyError);
        if (rsa is null)
        {
            return string.Equals(keyError, PublicKeyNotFoundError, StringComparison.Ordinal)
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
            _logWarn?.Invoke("[License] Activation proof signature is not valid base64: {Error}", [ex.Message]);
            return "Activation proof signature invalid.";
        }

        byte[] signedData = Encoding.UTF8.GetBytes(proof.GetMachineBoundSigningData());
        if (!rsa.VerifyData(signedData, signatureBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
        {
            return "Activation proof signature invalid.";
        }

        if (string.IsNullOrWhiteSpace(proof.MachineFingerprint)
            || !string.Equals(proof.MachineFingerprint, runtimeFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            _logWarn?.Invoke("[License] Activation proof {ProofId} was issued for another machine fingerprint.", [proof.ProofId]);
            return "Activation proof was issued for another machine. Re-activate on this machine.";
        }

        if (proof.SignedLicensePayload is null)
        {
            return "Activation proof payload missing.";
        }

        if (!string.Equals(proof.LicenseId, payload.LicenseId, StringComparison.Ordinal))
        {
            return "Activation proof license mismatch.";
        }

        long proofSec = proof.ExpiresAt.ToUniversalTime().Ticks / TimeSpan.TicksPerSecond;
        long payloadSec = payload.ExpiresAt.HasValue
            ? payload.ExpiresAt.Value.ToUniversalTime().Ticks / TimeSpan.TicksPerSecond
            : 0;
        if (proofSec != payloadSec)
        {
            return "Activation proof expiry mismatch.";
        }

        return null;
    }

    private RSA? ResolveVerificationKey(SigningKeyCertificate? certificate, out string? error)
    {
        if (certificate is not null)
        {
            return _trustAnchors.TryCreateCertifiedKey(certificate, DateTimeOffset.UtcNow, out error);
        }

        string? keyPath = ResolvePath(_configs.PublicKeyPath, _environment);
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
            _logWarn?.Invoke("[License] Could not read license public key {Path}: {Error}", [keyPath, ex.Message]);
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
            _logWarn?.Invoke("[License] License public key {Path} is not a valid RSA PEM: {Error}", [keyPath, ex.Message]);
            rsa.Dispose();
            error = "public key is not a valid RSA PEM";
            return null;
        }

        if (!_trustAnchors.IsRootKey(rsa))
        {
            rsa.Dispose();
            error = "no signing key certificate was supplied and the configured public key is not a trusted Muonroi root key";
            return null;
        }

        error = null;
        return rsa;
    }

    internal static string? ResolvePath(string? path, IHostEnvironment? environment)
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
