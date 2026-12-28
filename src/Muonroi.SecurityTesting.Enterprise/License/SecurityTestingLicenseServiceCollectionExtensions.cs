using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Muonroi.Core.Abstractions.Guards;
using Muonroi.Logging.Abstractions;

namespace Muonroi.Governance.License;

/// <summary>
/// Lightweight, abstractions-only license registration extensions shipped inside
/// <c>Muonroi.SecurityTesting.Enterprise</c> so test harnesses and non-Muonroi apps can activate
/// offline or online Enterprise licenses via <c>services.AddLicenseProtection(configuration)</c>
/// (or the preferred explicit scanner entry point
/// <c>services.AddMuonroiSecurityTestingLicense(configuration)</c>) without pulling any Muonroi
/// runtime implementation packages (<c>Muonroi.Governance</c>, <c>Muonroi.Core</c>,
/// <c>Muonroi.Tenancy.Core</c>).
/// <para>
/// All cryptographic verification and the compiled-in root key live in a single source of truth
/// inside <c>Muonroi.Governance.Abstractions</c> (<see cref="LicenseVerificationEngine"/> and
/// <see cref="LicenseTrustAnchors"/>).
/// </para>
/// </summary>
public static class SecurityTestingLicenseServiceCollectionExtensions
{
    /// <summary>
    /// Registers lightweight, abstractions-only Muonroi license protection (<see cref="LicenseConfigs"/>,
    /// <see cref="ILicenseFingerprintProvider"/>, <see cref="LicenseRuntimeStatus"/>,
    /// <see cref="LicenseState"/>, and <see cref="ILicenseGuard"/>) backed by the single-source
    /// <see cref="LicenseVerificationEngine"/> in <c>Muonroi.Governance.Abstractions</c>.
    /// </summary>
    /// <remarks>
    /// Prefer <c>services.AddMuonroiSecurityTestingLicense(configuration)</c> for new harnesses.
    /// This overload preserves source compatibility for existing harnesses calling
    /// <c>services.AddLicenseProtection(configuration)</c> without pulling <c>Muonroi.Governance</c>;
    /// when a host application also references <c>Muonroi.Governance</c> (including older versions
    /// such as <c>alpha.15</c>), <c>SecurityEnterpriseLicenseGate</c> evaluates both the DI
    /// <see cref="ILicenseGuard"/> and the host's <see cref="LicenseConfigs"/>/<see cref="IConfiguration"/>
    /// via the single-source <see cref="LicenseVerificationEngine"/>.
    /// </remarks>
    /// <param name="services">The target service collection.</param>
    /// <param name="configuration">Application configuration containing the <c>LicenseConfigs</c> section.</param>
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
            new AbstractionsLicenseFingerprintProvider(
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

            LicenseVerificationEngine engine = new(
                cfg,
                env,
                logInfo: logger is null ? null : (tpl, args) => logger.Info(tpl, args),
                logWarn: logger is null ? null : (tpl, args) => logger.Warn(tpl, args));

            string fingerprint = fpProvider.GetFingerprint();
            ActivationProof? activationProof = engine.LoadActivationProof();

            LicensePayload? payload = null;
            if (cfg.Mode == LicenseMode.Online && !string.IsNullOrWhiteSpace(cfg.Online.Endpoint))
            {
                payload = TryValidateOnline(cfg, engine, fingerprint, logger);
            }

            payload ??= engine.LoadPayload(activationProof);
            LicenseState state = engine.Verify(payload, activationProof, fingerprint);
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

    private static LicensePayload? TryValidateOnline(
        LicenseConfigs configs,
        LicenseVerificationEngine engine,
        string fingerprint,
        IMLog<LicenseState>? logger)
    {
        try
        {
            LicensePayload? existingLicense = engine.LoadPayload();
            if (existingLicense?.LicenseId is null || string.Equals(existingLicense.LicenseId, "FREE", StringComparison.Ordinal))
            {
                return null;
            }

            using HttpClient client = new();
            client.Timeout = TimeSpan.FromSeconds(configs.Online.TimeoutSeconds > 0 ? configs.Online.TimeoutSeconds : 10);

            var request = new
            {
                existingLicense.LicenseId,
                Fingerprint = fingerprint,
                configs.ProjectSeed,
                existingLicense.ServerNonce
            };

            HttpResponseMessage response = client
                .PostAsJsonAsync($"{configs.Online.Endpoint}/validate", request)
                .GetAwaiter()
                .GetResult();
            if (response.IsSuccessStatusCode)
            {
                logger?.Debug("[SecurityTestingLicense] Online license validation succeeded.");
                return response.Content.ReadFromJsonAsync<LicensePayload>().GetAwaiter().GetResult();
            }

            logger?.Warn(
                "[SecurityTestingLicense] Online license validation returned HTTP {Status}; falling back to local license.",
                (int)response.StatusCode);
        }
        catch (Exception ex)
        {
            logger?.Warn(
                "[SecurityTestingLicense] Online license validation failed ({Message}); falling back to local license.",
                ex.Message);
        }

        return null;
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
