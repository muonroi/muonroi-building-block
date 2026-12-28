using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.Guards;
using Muonroi.Core.Abstractions.Security;
using Muonroi.Logging.Abstractions;

namespace Muonroi.Governance.License;

/// <summary>
/// Lightweight, abstractions-only license registration extensions shipped inside
/// <c>Muonroi.SecurityTesting.Enterprise</c> so test harnesses and non-Muonroi apps can activate
/// offline or online Enterprise licenses via <c>services.AddLicenseProtection(configuration)</c>
/// without pulling any Muonroi runtime implementation packages (<c>Muonroi.Governance</c>,
/// <c>Muonroi.Core</c>, <c>Muonroi.Tenancy.Core</c>).
/// </summary>
public static class SecurityTestingLicenseServiceCollectionExtensions
{
    /// <summary>
    /// Registers lightweight, abstractions-only Muonroi license protection (<see cref="LicenseConfigs"/>,
    /// <see cref="ILicenseFingerprintProvider"/>, <see cref="LicenseRuntimeStatus"/>,
    /// <see cref="LicenseState"/>, and <see cref="ILicenseGuard"/>) without referencing
    /// <c>Muonroi.Governance</c> or any Muonroi runtime implementation package.
    /// </summary>
    /// <remarks>
    /// The optional <paramref name="configure"/> parameter preserves the standard
    /// <c>services.AddLicenseProtection(configuration)</c> call shape for harnesses while ensuring
    /// zero overload ambiguity (<c>CS0121</c>) when a host application also references
    /// <c>Muonroi.Governance</c> (C# overload resolution prefers the 2-parameter exact overload in
    /// <c>Muonroi.Governance</c> whenever both assemblies are present).
    /// </remarks>
    /// <param name="services">The target service collection.</param>
    /// <param name="configuration">Application configuration containing the <c>License</c> section.</param>
    /// <param name="configure">Optional callback to customize the bound <see cref="LicenseConfigs"/>.</param>
    /// <returns>The updated <see cref="IServiceCollection"/>.</returns>
    public static IServiceCollection AddLicenseProtection(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<LicenseConfigs>? configure = null)
    {
        MGuard.NotNull(services);
        MGuard.NotNull(configuration);

        LicenseConfigs configs = new();
        configuration.GetSection(LicenseConfigs.SectionName).Bind(configs);
        configure?.Invoke(configs);
        if (string.IsNullOrWhiteSpace(configs.ChainFilePath))
        {
            configs.ChainFilePath = Path.Combine("logs", "license-chain.log");
        }

        services.TryAddSingleton(configs);
        services.TryAddSingleton<ILicenseFingerprintProvider>(static sp =>
            new SecurityTestingLicenseFingerprintProvider(
                sp.GetRequiredService<LicenseConfigs>(),
                sp.GetService<IHostEnvironment>()));
        services.TryAddSingleton<LicenseRuntimeStatus>();

        services.TryAddSingleton(static sp =>
        {
            LicenseConfigs cfg = sp.GetRequiredService<LicenseConfigs>();
            IHostEnvironment? env = sp.GetService<IHostEnvironment>();
            ILicenseFingerprintProvider fpProvider = sp.GetRequiredService<ILicenseFingerprintProvider>();
            LicenseRuntimeStatus runtimeStatus = sp.GetRequiredService<LicenseRuntimeStatus>();
            IMLog<LicenseState>? logger = sp.GetService<IMLogFactory>()?.CreateLogger<LicenseState>()
                ?? sp.GetService<IMLog<LicenseState>>();

            SecurityTestingOfflineLicenseVerifier verifier = new(cfg, env, logger);
            string fingerprint = fpProvider.GetFingerprint();
            ActivationProof? activationProof = verifier.LoadActivationProof();

            LicensePayload? payload = null;
            if (cfg.Mode == LicenseMode.Online && !string.IsNullOrWhiteSpace(cfg.Online.Endpoint))
            {
                payload = verifier.TryValidateOnline(fingerprint);
            }

            payload ??= verifier.LoadPayload(activationProof);
            LicenseState state = verifier.Verify(payload, activationProof, fingerprint);
            runtimeStatus.InitializeFromProof(state.ActivationProof);
            return state;
        });

        services.TryAddScoped<ILicenseGuard>(static sp =>
            new SecurityTestingLicenseGuard(
                sp.GetRequiredService<LicenseConfigs>(),
                sp.GetRequiredService<LicenseState>(),
                sp.GetService<LicenseRuntimeStatus>()));

        return services;
    }
}

internal sealed class SecurityTestingLicenseFingerprintProvider(
    LicenseConfigs configs,
    IHostEnvironment? environment) : ILicenseFingerprintProvider
{
    public string GetFingerprint()
    {
        string appName = environment?.ApplicationName ?? "MUONROI_APP";
        string projectSeed = configs.ProjectSeed ?? "DEFAULT_SEED";

        string[] parts = configs.FingerprintScope == LicenseFingerprintScope.ProjectOnly
            ? [appName, projectSeed]
            : [GetHardwareId(), Environment.OSVersion.Platform.ToString(), appName, projectSeed];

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

internal sealed class SecurityTestingLicenseTrustAnchors
{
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

    internal static SecurityTestingLicenseTrustAnchors Embedded { get; } = new(
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ProductionRootKeyId] = ProductionRootPublicKeyPem
        });

    internal SecurityTestingLicenseTrustAnchors(IReadOnlyDictionary<string, string> rootPublicKeyPemById)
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

    internal bool IsRootKey(RSA key)
    {
        MGuard.NotNull(key);
        byte[] spki = key.ExportSubjectPublicKeyInfo();
        return _rootSpkiById.Values.Any(root => root.AsSpan().SequenceEqual(spki));
    }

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

internal sealed class SecurityTestingOfflineLicenseVerifier
{
    private const string PublicKeyNotFoundError = "public key not found";

    private static readonly JsonSerializerOptions ProofJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly LicenseConfigs _configs;
    private readonly IHostEnvironment? _environment;
    private readonly IMLog? _logger;
    private readonly SecurityTestingLicenseTrustAnchors _trustAnchors;

    internal SecurityTestingOfflineLicenseVerifier(
        LicenseConfigs configs,
        IHostEnvironment? environment,
        IMLog? logger = null)
        : this(configs, environment, logger, SecurityTestingLicenseTrustAnchors.Embedded)
    {
    }

    internal SecurityTestingOfflineLicenseVerifier(
        LicenseConfigs configs,
        IHostEnvironment? environment,
        IMLog? logger,
        SecurityTestingLicenseTrustAnchors trustAnchors)
    {
        _configs = MGuard.NotNull(configs);
        _environment = environment;
        _logger = logger;
        _trustAnchors = MGuard.NotNull(trustAnchors);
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
            return JsonSerializer.Deserialize<ActivationProof>(proofContent, ProofJsonOptions);
        }
        catch (Exception ex)
        {
            _logger?.Warn(
                "[SecurityTestingLicense] Could not load activation proof '{Path}': {Message}",
                proofPath,
                ex.Message);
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
                LicensePayload? payload = JsonSerializer.Deserialize<LicensePayload>(content);
                if (payload is not null && !string.IsNullOrWhiteSpace(payload.LicenseId))
                {
                    return payload;
                }
            }
            catch (Exception ex)
            {
                _logger?.Warn(
                    "[SecurityTestingLicense] Could not deserialize license payload '{Path}': {Message}",
                    path,
                    ex.Message);
            }
        }

        ActivationProof? proof = cachedProof ?? LoadActivationProof();
        return proof?.SignedLicensePayload;
    }

    internal LicensePayload? TryValidateOnline(string fingerprint)
    {
        try
        {
            LicensePayload? existingLicense = LoadPayload();
            if (existingLicense?.LicenseId is null || string.Equals(existingLicense.LicenseId, "FREE", StringComparison.Ordinal))
            {
                return null;
            }

            using HttpClient client = new();
            client.Timeout = TimeSpan.FromSeconds(_configs.Online.TimeoutSeconds > 0 ? _configs.Online.TimeoutSeconds : 10);

            var request = new
            {
                existingLicense.LicenseId,
                Fingerprint = fingerprint,
                _configs.ProjectSeed,
                existingLicense.ServerNonce
            };

            HttpResponseMessage response = client
                .PostAsJsonAsync($"{_configs.Online.Endpoint}/validate", request)
                .GetAwaiter()
                .GetResult();
            if (response.IsSuccessStatusCode)
            {
                _logger?.Debug("[SecurityTestingLicense] Online license validation succeeded.");
                return response.Content.ReadFromJsonAsync<LicensePayload>().GetAwaiter().GetResult();
            }

            _logger?.Warn(
                "[SecurityTestingLicense] Online license validation returned HTTP {Status}; falling back to local license.",
                (int)response.StatusCode);
        }
        catch (Exception ex)
        {
            _logger?.Warn(
                "[SecurityTestingLicense] Online license validation failed ({Message}); falling back to local license.",
                ex.Message);
        }

        return null;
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
            _logger?.Warn(
                "[SecurityTestingLicense] Signature verification failed for license {LicenseId}.",
                payload.LicenseId ?? "UNKNOWN");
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
                _logger?.Warn(
                    "[SecurityTestingLicense] Activation proof rejected for license {LicenseId}: {Error}",
                    payload.LicenseId ?? "UNKNOWN",
                    proofError);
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
        _logger?.Info("[SecurityTestingLicense] Verified tier: {Tier}. Enforcement Mode: {Mode}", state.Tier, mode);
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
            _logger?.Warn(
                "[SecurityTestingLicense] License payload signing key rejected for {LicenseId}: {Error}",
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
                "[SecurityTestingLicense] License payload signature for {LicenseId} is not valid base64: {Error}",
                payload.LicenseId ?? "UNKNOWN",
                ex.Message);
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
            _logger?.Warn(
                "[SecurityTestingLicense] Activation proof signature is not valid base64: {Error}",
                ex.Message);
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
            _logger?.Warn(
                "[SecurityTestingLicense] Activation proof {ProofId} was issued for another machine fingerprint.",
                proof.ProofId);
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
            _logger?.Warn("[SecurityTestingLicense] Could not read license public key '{Path}': {Error}", keyPath, ex.Message);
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
            _logger?.Warn("[SecurityTestingLicense] License public key '{Path}' is not a valid RSA PEM: {Error}", keyPath, ex.Message);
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

internal sealed class SecurityTestingLicenseGuard : ILicenseGuard
{
    private readonly LicenseConfigs _configs;
    private readonly LicenseRuntimeStatus _runtimeStatus;

    internal SecurityTestingLicenseGuard(
        LicenseConfigs configs,
        LicenseState state,
        LicenseRuntimeStatus? runtimeStatus = null)
    {
        _configs = MGuard.NotNull(configs);
        Current = MGuard.NotNull(state);
        _runtimeStatus = runtimeStatus ?? new LicenseRuntimeStatus();
        _runtimeStatus.InitializeFromProof(state.ActivationProof);
        _ = configs.GetEffectiveEnforcementMode(Tier);
    }

    public LicenseState Current { get; }

    public LicenseTier Tier => _runtimeStatus.GetEffectiveTier(Current);

    public bool IsFreeMode => Tier == LicenseTier.Free;

    public void EnsureValid(
        string actionType,
        string? actionName = null,
        string? payloadHash = null,
        string? correlationId = null)
    {
        _runtimeStatus.EvaluateGracePeriod(DateTimeOffset.UtcNow);

        if (!Current.IsValid && _configs.FailMode != LicenseFailMode.Soft)
        {
            MGuard.Fail<object>("[SEC_ERR_01] License validation failed.");
        }

        if (!HasFeature(actionType))
        {
            MGuard.Fail<object>(
                $"[LICENSE] Feature '{actionType}' is not included in your license. Tier: {Tier}.");
        }
    }

    public bool HasFeature(string featureName) =>
        _runtimeStatus.HasFeature(Current, featureName);

    public void EnsureFeature(string featureName)
    {
        if (!HasFeature(featureName))
        {
            MGuard.Fail<object>(
                $"[LICENSE] Feature '{featureName}' is not available under your current license. Tier: {Tier}.");
        }
    }

    public void RecordAction(LicenseActionContext context)
    {
        MGuard.NotNull(context);
    }

    public string GetChainToken() => "INITIAL_BOOT";

    public string DecryptSecurely(string purpose, string encryptedData, Func<string, string, string> decryptor)
    {
        MGuard.NotNull(decryptor);
        string projectSeed = _configs.ProjectSeed ?? "DEFAULT";
        using HMACSHA256 hmac = new(Encoding.UTF8.GetBytes(projectSeed));
        string key = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes($"INITIAL_BOOT:{purpose}")));
        return decryptor(key, encryptedData);
    }
}
