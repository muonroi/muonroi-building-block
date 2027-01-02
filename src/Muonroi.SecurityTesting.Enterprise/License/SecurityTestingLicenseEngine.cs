// Public only as cross-package internal contract ([EditorBrowsable(Never)]).
#pragma warning disable CS1591
using System.Runtime.InteropServices;
using Muonroi.Governance.License;

namespace Muonroi.SecurityTesting.Enterprise.License;

/// <summary>License verification mode for <c>Muonroi.SecurityTesting.Enterprise</c>.</summary>
public enum SecurityLicenseMode
{
    /// <summary>Offline verification against local signed license / activation proof files.</summary>
    Offline = 0,

    /// <summary>Online validation against a configured license server with offline fallback.</summary>
    Online = 1
}

/// <summary>Controls which environment attributes contribute to the runtime license fingerprint.</summary>
public enum SecurityLicenseFingerprintScope
{
    /// <summary>Binds to hardware, OS, application name, project seed, and salt.</summary>
    MachineAndProject = 0,

    /// <summary>Binds only to application name, project seed, and salt.</summary>
    ProjectOnly = 1
}

/// <summary>Controls failure handling when a license check fails.</summary>
public enum SecurityLicenseFailMode
{
    /// <summary>Soft failure mode.</summary>
    Soft = 0,

    /// <summary>Hard failure mode (fail closed).</summary>
    Hard = 1
}

/// <summary>Effective license tier resolved by the scanner-owned verification engine.</summary>
public enum SecurityLicenseTier
{
    /// <summary>Free tier (no commercial Enterprise runtime audit entitlement).</summary>
    Free = 0,

    /// <summary>Licensed tier with explicit feature entitlements.</summary>
    Licensed = 1,

    /// <summary>Enterprise tier unlocking all capabilities including <c>security.runtime_audit</c>.</summary>
    Enterprise = 2
}

/// <summary>Online validation settings bound from <c>LicenseConfigs:Online</c>.</summary>
public sealed class SecurityLicenseOnlineConfigs
{
    /// <summary>Gets or sets the online license validation endpoint base URL.</summary>
    public string? Endpoint { get; set; }

    /// <summary>Gets or sets the HTTP timeout in seconds.</summary>
    public int TimeoutSeconds { get; set; } = 10;
}

/// <summary>Compliance evidence export settings bound from <c>LicenseConfigs:Compliance</c>.</summary>
public sealed class SecurityLicenseComplianceConfigs
{
    /// <summary>Gets or sets the root directory where compliance artifacts are written.</summary>
    public string? ExportRootPath { get; set; }

    /// <summary>Gets or sets the subfolder name for evidence packs.</summary>
    public string? EvidencePackFolderName { get; set; }
}

/// <summary>
/// Scanner-owned configuration model matching the <c>LicenseConfigs</c> JSON configuration section.
/// </summary>
public sealed class SecurityLicenseConfigs
{
    /// <summary>Canonical configuration section name (<c>LicenseConfigs</c>).</summary>
    public const string SectionName = "LicenseConfigs";

    /// <summary>Gets or sets the verification mode.</summary>
    public SecurityLicenseMode Mode { get; set; } = SecurityLicenseMode.Offline;

    /// <summary>Gets or sets the optional path to a standalone signed license JSON file.</summary>
    public string? LicenseFilePath { get; set; }

    /// <summary>Gets or sets the optional path to a root public key PEM file.</summary>
    public string? PublicKeyPath { get; set; }

    /// <summary>Gets or sets the path to the machine-bound activation proof JSON file.</summary>
    public string? ActivationProofPath { get; set; } = "licenses/activation_proof.json";

    /// <summary>Gets or sets the optional fingerprint salt.</summary>
    public string? FingerprintSalt { get; set; }

    /// <summary>Gets or sets the runtime fingerprint scope.</summary>
    public SecurityLicenseFingerprintScope FingerprintScope { get; set; } = SecurityLicenseFingerprintScope.MachineAndProject;

    /// <summary>Gets or sets the project seed bound into the fingerprint.</summary>
    public string? ProjectSeed { get; set; }

    /// <summary>Gets or sets a value indicating whether signature verification skip was requested (always ignored for non-free licenses).</summary>
    public bool SkipSignatureVerification { get; set; }

    /// <summary>Gets or sets the failure handling mode.</summary>
    public SecurityLicenseFailMode FailMode { get; set; } = SecurityLicenseFailMode.Hard;

    /// <summary>Gets or sets the action chain log file path.</summary>
    public string? ChainFilePath { get; set; }

    /// <summary>Gets or sets online validation configuration.</summary>
    public SecurityLicenseOnlineConfigs Online { get; set; } = new();

    /// <summary>Gets or sets compliance export directory configuration.</summary>
    public SecurityLicenseComplianceConfigs Compliance { get; set; } = new();
}

/// <summary>Root-signed certificate for a rotating Muonroi license-server signing key.</summary>
public sealed class SecuritySigningKeyCertificate
{
    private const string SigningDataPrefix = "muonroi-signing-key-cert/v1";

    /// <summary>Gets or sets the certified signing key identifier.</summary>
    public string KeyId { get; set; } = string.Empty;

    /// <summary>Gets or sets the PEM-encoded RSA public key of the signing key.</summary>
    public string PublicKeyPem { get; set; } = string.Empty;

    /// <summary>Gets or sets the start of the certificate validity window.</summary>
    public DateTimeOffset NotBefore { get; set; }

    /// <summary>Gets or sets the end of the certificate validity window.</summary>
    public DateTimeOffset NotAfter { get; set; }

    /// <summary>Gets or sets the identifier of the root key that signed this certificate.</summary>
    public string RootKeyId { get; set; } = string.Empty;

    /// <summary>Gets or sets the Base64 RSA-SHA384 root signature.</summary>
    public string Signature { get; set; } = string.Empty;

    /// <summary>Builds the canonical signing payload verified against the pinned root key.</summary>
    public string GetSigningData()
    {
        using RSA rsa = RSA.Create();
        rsa.ImportFromPem(PublicKeyPem);
        string spki = Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo());

        return string.Join(
            "|",
            SigningDataPrefix,
            KeyId,
            RootKeyId,
            NotBefore.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            NotAfter.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            spki);
    }
}

/// <summary>Assembly manifest hash entry embedded in an activation proof.</summary>
public sealed class SecurityAssemblyManifestEntry
{
    /// <summary>Gets or sets the assembly name.</summary>
    public string AssemblyName { get; set; } = string.Empty;

    /// <summary>Gets or sets the assembly version.</summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>Gets or sets the SHA-256 hash.</summary>
    public string Sha256Hash { get; set; } = string.Empty;

    /// <summary>Gets or sets the optional public key token.</summary>
    public string? PublicKeyToken { get; set; }
}

/// <summary>Signed license payload verified by <see cref="SecurityLicenseVerificationEngine"/>.</summary>
public sealed class SecurityLicensePayload
{
    /// <summary>Gets or sets the license identifier.</summary>
    public string? LicenseId { get; set; }

    /// <summary>Gets or sets the project identifier.</summary>
    public string? ProjectId { get; set; }

    /// <summary>Gets or sets the optional tenant identifier.</summary>
    public string? TenantId { get; set; }

    /// <summary>Gets or sets the allowed feature keys.</summary>
    public string[]? AllowedFeatures { get; set; }

    /// <summary>Gets or sets the software fingerprint.</summary>
    public string? Fingerprint { get; set; }

    /// <summary>Gets or sets the hardware identifier binding.</summary>
    public string? HardwareId { get; set; }

    /// <summary>Gets or sets the server nonce.</summary>
    public string? ServerNonce { get; set; }

    /// <summary>Gets or sets the start of validity.</summary>
    public DateTimeOffset? NotBefore { get; set; }

    /// <summary>Gets or sets the expiration timestamp.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>Gets or sets the Base64 RSA-SHA256 payload signature.</summary>
    public string? Signature { get; set; }

    /// <summary>Gets or sets the root-signed certificate for the signing key.</summary>
    public SecuritySigningKeyCertificate? SigningKeyCertificate { get; set; }
}

/// <summary>Signed activation proof verified by <see cref="SecurityLicenseVerificationEngine"/>.</summary>
public sealed class SecurityActivationProof
{
    /// <summary>Gets or sets the proof identifier.</summary>
    public string ProofId { get; set; } = string.Empty;

    /// <summary>Gets or sets the license key.</summary>
    public string LicenseKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the license identifier.</summary>
    public string LicenseId { get; set; } = string.Empty;

    /// <summary>Gets or sets the organization name.</summary>
    public string OrganizationName { get; set; } = string.Empty;

    /// <summary>Gets or sets the licensed tier.</summary>
    [JsonConverter(typeof(TolerantSecurityLicenseTierJsonConverter))]
    public SecurityLicenseTier Tier { get; set; }

    /// <summary>Gets or sets the activation timestamp.</summary>
    public DateTimeOffset ActivatedAt { get; set; }

    /// <summary>Gets or sets the expiration timestamp.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>Gets or sets the activation environment.</summary>
    public string ActivatedEnvironment { get; set; } = string.Empty;

    /// <summary>Gets or sets the maximum seats.</summary>
    public int MaxSeats { get; set; }

    /// <summary>Gets or sets the enabled features.</summary>
    public string[] Features { get; set; } = [];

    /// <summary>Gets or sets the machine fingerprint bound at activation time.</summary>
    public string? MachineFingerprint { get; set; }

    /// <summary>Gets or sets the product version.</summary>
    public string? ProductVersion { get; set; }

    /// <summary>Gets or sets the embedded signed license payload.</summary>
    public SecurityLicensePayload? SignedLicensePayload { get; set; }

    /// <summary>Gets or sets the signing key identifier.</summary>
    public string? SigningKeyId { get; set; }

    /// <summary>Gets or sets the root-signed certificate for the signing key.</summary>
    public SecuritySigningKeyCertificate? SigningKeyCertificate { get; set; }

    /// <summary>Gets or sets the assembly hash manifest entries.</summary>
    public SecurityAssemblyManifestEntry[] AllowedAssemblyHashes { get; set; } = [];

    /// <summary>Gets or sets the heartbeat nonce.</summary>
    public string? HeartbeatNonce { get; set; }

    /// <summary>Gets or sets the legacy proof signature.</summary>
    public string Signature { get; set; } = string.Empty;

    /// <summary>Gets or sets the machine-bound proof signature.</summary>
    public string? MachineBoundSignature { get; set; }

    /// <summary>Builds the canonical machine-bound signing payload.</summary>
    public string GetMachineBoundSigningData() =>
        $"muonroi-activation-proof/v2|{GetSigningData()}|{MachineFingerprint ?? string.Empty}";

    /// <summary>Builds the canonical signing payload including manifest and nonce.</summary>
    public string GetSigningData()
    {
        string manifest = string.Join(
            ";",
            (AllowedAssemblyHashes ?? [])
                .OrderBy(static x => x.AssemblyName, StringComparer.Ordinal)
                .ThenBy(static x => x.Version, StringComparer.Ordinal)
                .Select(static x =>
                    $"{x.AssemblyName}:{x.Version}:{x.Sha256Hash}:{x.PublicKeyToken ?? string.Empty}"));

        return $"{GetLegacySigningData()}|{manifest}|{HeartbeatNonce ?? string.Empty}";
    }

    /// <summary>Builds the legacy signing payload.</summary>
    public string GetLegacySigningData() =>
        $"{ProofId}|{LicenseId}|{OrganizationName}|{Tier}|" +
        $"{ActivatedAt:O}|{ExpiresAt:O}|{ActivatedEnvironment}|" +
        $"{MaxSeats}|{string.Join(",", Features ?? [])}";
}

internal sealed class TolerantSecurityLicenseTierJsonConverter : JsonConverter<SecurityLicenseTier>
{
    public override SecurityLicenseTier Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int num))
        {
            return Enum.IsDefined(typeof(SecurityLicenseTier), num)
                ? (SecurityLicenseTier)num
                : SecurityLicenseTier.Free;
        }

        if (reader.TokenType == JsonTokenType.String)
        {
            string? raw = reader.GetString();
            if (!string.IsNullOrWhiteSpace(raw) && Enum.TryParse(raw, ignoreCase: true, out SecurityLicenseTier parsed))
            {
                return parsed;
            }
        }

        return SecurityLicenseTier.Free;
    }

    public override void Write(Utf8JsonWriter writer, SecurityLicenseTier value, JsonSerializerOptions options) =>
        writer.WriteNumberValue((int)value);
}

/// <summary>Verified license state computed by <see cref="SecurityLicenseVerificationEngine"/>.</summary>
public sealed class SecurityLicenseState
{
    /// <summary>Gets a value indicating whether the license passed cryptographic and binding checks.</summary>
    public bool IsValid { get; init; }

    /// <summary>Gets a value indicating whether the license is expired.</summary>
    public bool IsExpired { get; init; }

    /// <summary>Gets the failure diagnostic message when invalid.</summary>
    public string? Error { get; init; }

    /// <summary>Gets the verified license payload.</summary>
    public SecurityLicensePayload? Payload { get; init; }

    /// <summary>Gets the verified activation proof.</summary>
    public SecurityActivationProof? ActivationProof { get; init; }

    /// <summary>Gets the resolved license tier.</summary>
    public SecurityLicenseTier Tier { get; init; } = SecurityLicenseTier.Free;

    /// <summary>Gets the license identifier.</summary>
    public string? LicenseId { get; init; }

    /// <summary>Gets the licensed organization name.</summary>
    public string? OrganizationName { get; init; }

    /// <summary>Gets the expiration timestamp.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Gets the enabled features.</summary>
    public string[]? Features { get; init; }

    /// <summary>Gets the trusted tier derived from the activation proof or payload.</summary>
    public SecurityLicenseTier TrustedTier => ActivationProof?.Tier ?? Tier;

    /// <summary>Determines whether <paramref name="featureName"/> is entitled by this state.</summary>
    public bool HasFeature(string featureName)
    {
        if (!IsValid || string.IsNullOrWhiteSpace(featureName))
        {
            return false;
        }

        if (TrustedTier == SecurityLicenseTier.Enterprise)
        {
            return true;
        }

        string[]? candidateFeatures = Features ?? Payload?.AllowedFeatures;
        if (candidateFeatures is null || candidateFeatures.Length == 0)
        {
            return false;
        }

        return candidateFeatures.Any(f =>
            string.Equals(f, "*", StringComparison.Ordinal)
            || string.Equals(f, featureName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Creates a default Free-tier state.</summary>
    public static SecurityLicenseState CreateFree() =>
        new()
        {
            IsValid = true,
            Tier = SecurityLicenseTier.Free,
            Payload = new SecurityLicensePayload
            {
                LicenseId = "FREE",
                AllowedFeatures = []
            }
        };
}

/// <summary>
/// Scanner-owned license guard contract registered by <c>AddMuonroiSecurityTestingLicense</c> and
/// <c>AddLicenseProtection</c> without depending on <c>Muonroi.Governance.Abstractions</c>.
/// </summary>
public interface ISecurityLicenseGuard
{
    /// <summary>Gets the verified <see cref="SecurityLicenseState"/>.</summary>
    SecurityLicenseState Current { get; }

    /// <summary>Gets the effective <see cref="SecurityLicenseTier"/>.</summary>
    SecurityLicenseTier Tier { get; }

    /// <summary>Gets a value indicating whether the active tier is <see cref="SecurityLicenseTier.Free"/>.</summary>
    bool IsFreeMode { get; }

    /// <summary>Determines whether <paramref name="featureName"/> is enabled by the active license.</summary>
    bool HasFeature(string featureName);
}

internal sealed class SecurityTestingLicenseGuard(SecurityLicenseState state) : ISecurityLicenseGuard
{
    public SecurityLicenseState Current { get; } = SecurityGuard.NotNull(state);

    public SecurityLicenseTier Tier => Current.IsValid ? Current.TrustedTier : SecurityLicenseTier.Free;

    public bool IsFreeMode => Tier == SecurityLicenseTier.Free;

    public bool HasFeature(string featureName) => Current.HasFeature(featureName);
}

internal sealed class SecurityLicenseTrustAnchors
{
    internal const string ProductionRootKeyId = LicenseRootKeyAnchor.ProductionRootKeyId;

    private readonly Dictionary<string, byte[]> _rootSpkiById;

    public static SecurityLicenseTrustAnchors Embedded { get; } = new(
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ProductionRootKeyId] = LicenseRootKeyAnchor.ProductionRootPublicKeyPem
        });

    internal SecurityLicenseTrustAnchors(IReadOnlyDictionary<string, string> rootPublicKeyPemById)
    {
        SecurityGuard.NotNull(rootPublicKeyPemById);
        _rootSpkiById = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> entry in rootPublicKeyPemById)
        {
            using RSA rsa = RSA.Create();
            rsa.ImportFromPem(entry.Value);
            _rootSpkiById[entry.Key] = rsa.ExportSubjectPublicKeyInfo();
        }
    }

    internal bool IsRootKey(RSA key)
    {
        SecurityGuard.NotNull(key);
        byte[] spki = key.ExportSubjectPublicKeyInfo();
        return _rootSpkiById.Values.Any(root => root.AsSpan().SequenceEqual(spki));
    }

    internal RSA? TryCreateCertifiedKey(SecuritySigningKeyCertificate certificate, DateTimeOffset now, out string? error)
    {
        SecurityGuard.NotNull(certificate);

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

internal static class SecurityLicenseFingerprintCalculator
{
    public static string Compute(SecurityLicenseConfigs configs, IHostEnvironment? environment)
    {
        SecurityGuard.NotNull(configs);
        string appName = environment?.ApplicationName ?? "MUONROI_APP";
        string projectSeed = configs.ProjectSeed ?? "DEFAULT_SEED";

        string[] parts = configs.FingerprintScope == SecurityLicenseFingerprintScope.ProjectOnly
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

internal sealed class SecurityLicenseVerificationEngine
{
    private const string PublicKeyNotFoundError = "public key not found";

    private static readonly JsonSerializerOptions ProofJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly SecurityLicenseConfigs _configs;
    private readonly IHostEnvironment? _environment;
    private readonly SecurityLicenseTrustAnchors _trustAnchors;
    private readonly ILogger? _logger;

    internal SecurityLicenseVerificationEngine(
        SecurityLicenseConfigs configs,
        IHostEnvironment? environment,
        SecurityLicenseTrustAnchors? trustAnchors = null,
        ILogger? logger = null)
    {
        _configs = SecurityGuard.NotNull(configs);
        _environment = environment;
        _trustAnchors = trustAnchors ?? SecurityLicenseTrustAnchors.Embedded;
        _logger = logger;
    }

    internal SecurityActivationProof? LoadActivationProof()
    {
        string? proofPath = ResolvePath(_configs.ActivationProofPath, _environment);
        if (string.IsNullOrWhiteSpace(proofPath) || !File.Exists(proofPath))
        {
            return null;
        }

        try
        {
            string proofContent = File.ReadAllText(proofPath);
            return JsonSerializer.Deserialize<SecurityActivationProof>(proofContent, ProofJsonOptions);
        }
        catch (Exception ex)
        {
            _logger?.Warn("[SecurityLicense] Could not load activation proof {Path}: {Error}", proofPath, ex.Message);
            return null;
        }
    }

    internal SecurityLicensePayload? LoadPayload(SecurityActivationProof? cachedProof = null)
    {
        string? path = ResolvePath(_configs.LicenseFilePath, _environment);
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            try
            {
                string content = File.ReadAllText(path);
                SecurityLicensePayload? payload = JsonSerializer.Deserialize<SecurityLicensePayload>(content, ProofJsonOptions);
                if (payload is not null && !string.IsNullOrWhiteSpace(payload.LicenseId))
                {
                    return payload;
                }
            }
            catch (Exception ex)
            {
                _logger?.Warn("[SecurityLicense] Could not load license payload {Path}: {Error}", path, ex.Message);
            }
        }

        SecurityActivationProof? proof = cachedProof ?? LoadActivationProof();
        return proof?.SignedLicensePayload;
    }

    public SecurityLicenseState Verify(
        SecurityLicensePayload? payload,
        SecurityActivationProof? activationProof,
        string runtimeFingerprint)
    {
        if (activationProof?.SignedLicensePayload is not null)
        {
            payload = activationProof.SignedLicensePayload;
        }

        if (payload is null || string.Equals(payload.LicenseId, "FREE", StringComparison.Ordinal))
        {
            return SecurityLicenseState.CreateFree();
        }

        if (payload.NotBefore.HasValue && payload.NotBefore.Value > DateTimeOffset.UtcNow)
        {
            return new SecurityLicenseState { IsValid = false, Error = "License not active yet.", Payload = payload };
        }

        if (payload.ExpiresAt.HasValue && payload.ExpiresAt.Value < DateTimeOffset.UtcNow)
        {
            return new SecurityLicenseState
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
            return new SecurityLicenseState { IsValid = false, Error = "Software fingerprint mismatch.", Payload = payload };
        }

        if (!string.IsNullOrWhiteSpace(payload.HardwareId)
            && !payload.HardwareId.Equals(runtimeFingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return new SecurityLicenseState
            {
                IsValid = false,
                Error = "Hardware binding mismatch. License is registered for another machine.",
                Payload = payload
            };
        }

        if (!VerifySignature(payload))
        {
            _logger?.Warn(
                "[SecurityLicense] Signature verification failed for license {LicenseId}.",
                payload.LicenseId ?? "UNKNOWN");
            return new SecurityLicenseState { IsValid = false, Error = "Signature invalid.", Payload = payload };
        }

        string[] features = payload.AllowedFeatures ?? [];
        SecurityLicenseTier tier = DetermineTier(payload);
        SecurityActivationProof? verifiedProof = null;
        if (activationProof is not null)
        {
            string? proofError = VerifyActivationProof(activationProof, payload, runtimeFingerprint);
            if (proofError is not null)
            {
                _logger?.Warn(
                    "[SecurityLicense] Activation proof rejected for license {LicenseId}: {Error}",
                    payload.LicenseId ?? "UNKNOWN",
                    proofError);
                return new SecurityLicenseState { IsValid = false, Error = proofError, Payload = payload };
            }

            verifiedProof = activationProof;
            tier = activationProof.Tier;
            features = activationProof.Features ?? features;
        }

        return new SecurityLicenseState
        {
            IsValid = true,
            Payload = payload,
            Tier = tier,
            ActivationProof = verifiedProof,
            LicenseId = verifiedProof?.LicenseId ?? payload.LicenseId,
            OrganizationName = verifiedProof?.OrganizationName,
            ExpiresAt = verifiedProof?.ExpiresAt ?? payload.ExpiresAt,
            Features = features
        };
    }

    private static SecurityLicenseTier DetermineTier(SecurityLicensePayload payload)
    {
        if (payload.AllowedFeatures is null || payload.AllowedFeatures.Length == 0)
        {
            return SecurityLicenseTier.Licensed;
        }

        return payload.AllowedFeatures.Contains("*", StringComparer.Ordinal)
            ? SecurityLicenseTier.Enterprise
            : SecurityLicenseTier.Licensed;
    }

    private bool VerifySignature(SecurityLicensePayload payload)
    {
        if (string.IsNullOrWhiteSpace(payload.Signature))
        {
            return false;
        }

        using RSA? rsa = ResolveVerificationKey(payload.SigningKeyCertificate, out string? keyError);
        if (rsa is null)
        {
            _logger?.Warn(
                "[SecurityLicense] License payload signing key rejected for {LicenseId}: {Error}",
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
        string json = JsonSerializer.Serialize(signingData);
        byte[] data = Encoding.UTF8.GetBytes(json);

        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(payload.Signature);
        }
        catch (FormatException ex)
        {
            _logger?.Warn(
                "[SecurityLicense] License payload signature for {LicenseId} is not valid base64: {Error}",
                payload.LicenseId ?? "UNKNOWN",
                ex.Message);
            return false;
        }

        return rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private string? VerifyActivationProof(SecurityActivationProof proof, SecurityLicensePayload payload, string runtimeFingerprint)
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
            _logger?.Warn("[SecurityLicense] Activation proof signature is not valid base64: {Error}", ex.Message);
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
            _logger?.Warn("[SecurityLicense] Activation proof {ProofId} was issued for another machine fingerprint.", proof.ProofId);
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

    private RSA? ResolveVerificationKey(SecuritySigningKeyCertificate? certificate, out string? error)
    {
        if (certificate is not null)
        {
            return _trustAnchors.TryCreateCertifiedKey(certificate, DateTimeOffset.UtcNow, out error);
        }

        string? keyPath = ResolvePath(_configs.PublicKeyPath, _environment);
        if (string.IsNullOrWhiteSpace(keyPath) || !File.Exists(keyPath))
        {
            error = PublicKeyNotFoundError;
            return null;
        }

        string publicKey;
        try
        {
            publicKey = File.ReadAllText(keyPath);
        }
        catch (Exception ex)
        {
            _logger?.Warn("[SecurityLicense] Could not read license public key {Path}: {Error}", keyPath, ex.Message);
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
            _logger?.Warn("[SecurityLicense] License public key {Path} is not a valid RSA PEM: {Error}", keyPath, ex.Message);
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
