using System.Net.Http.Json;
using Muonroi.SecurityTesting.Enterprise.License;

namespace Muonroi.Governance.License;

/// <summary>
/// Self-contained license registration extensions shipped inside <c>Muonroi.SecurityTesting.Enterprise</c>
/// so test harnesses and non-Muonroi apps can activate offline or online Enterprise licenses via
/// <c>services.AddLicenseProtection(configuration)</c> (or the preferred explicit scanner entry point
/// <c>services.AddMuonroiSecurityTestingLicense(configuration)</c>) with zero dependency on
/// <c>Muonroi.Governance</c>, <c>Muonroi.Governance.Abstractions</c>, or any other shared <c>Muonroi.*</c> package.
/// </summary>
public static class SecurityTestingLicenseServiceCollectionExtensions
{
    /// <summary>
    /// Registers scanner-owned Muonroi license protection (<see cref="SecurityLicenseConfigs"/>,
    /// <see cref="SecurityLicenseState"/>, and <see cref="ISecurityLicenseGuard"/>) backed by
    /// <see cref="SecurityLicenseVerificationEngine"/> and the compiled-in production root key.
    /// </summary>
    /// <remarks>
    /// When a host application also references <c>Muonroi.Governance</c> (at any version, e.g. <c>alpha.15</c>),
    /// C# overload resolution unambiguously selects <c>Muonroi.Governance</c>'s 2-parameter
    /// <c>AddLicenseProtection(IServiceCollection, IConfiguration)</c>, while <see cref="SecurityEnterpriseLicenseGate"/>
    /// verifies the host's configured proof through the scanner's own root-anchored engine without lifting any
    /// shared <c>Muonroi.*</c> assembly.
    /// </remarks>
    /// <param name="services">The target service collection.</param>
    /// <param name="configuration">Application configuration containing the <c>LicenseConfigs</c> section.</param>
    /// <param name="configure">Optional callback to customize the bound <see cref="SecurityLicenseConfigs"/>.</param>
    /// <returns>The updated <see cref="IServiceCollection"/>.</returns>
    public static IServiceCollection AddLicenseProtection(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<SecurityLicenseConfigs>? configure = null)
    {
        SecurityGuard.NotNull(services);
        SecurityGuard.NotNull(configuration);

        SecurityLicenseConfigs configs = new();
        configuration.GetSection(SecurityLicenseConfigs.SectionName).Bind(configs);
        configure?.Invoke(configs);
        if (string.IsNullOrWhiteSpace(configs.ChainFilePath))
        {
            configs.ChainFilePath = Path.Combine("logs", "license-chain.log");
        }

        services.TryAddSingleton(configs);

        services.TryAddSingleton(static sp =>
        {
            SecurityLicenseConfigs cfg = sp.GetRequiredService<SecurityLicenseConfigs>();
            IHostEnvironment? env = sp.GetService<IHostEnvironment>();
            ILogger<SecurityLicenseState>? logger = sp.GetService<ILogger<SecurityLicenseState>>();

            SecurityLicenseVerificationEngine engine = new(cfg, env, logger: logger);
            string fingerprint = SecurityLicenseFingerprintCalculator.Compute(cfg, env);
            SecurityActivationProof? activationProof = engine.LoadActivationProof();

            SecurityLicensePayload? payload = null;
            if (cfg.Mode == SecurityLicenseMode.Online && !string.IsNullOrWhiteSpace(cfg.Online.Endpoint))
            {
                payload = TryValidateOnline(cfg, engine, fingerprint, logger);
            }

            payload ??= engine.LoadPayload(activationProof);
            return engine.Verify(payload, activationProof, fingerprint);
        });

        services.TryAddScoped<ISecurityLicenseGuard>(static sp =>
            new SecurityTestingLicenseGuard(sp.GetRequiredService<SecurityLicenseState>()));

        return services;
    }

    private static SecurityLicensePayload? TryValidateOnline(
        SecurityLicenseConfigs configs,
        SecurityLicenseVerificationEngine engine,
        string fingerprint,
        ILogger? logger)
    {
        try
        {
            SecurityLicensePayload? existingLicense = engine.LoadPayload();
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
                return response.Content.ReadFromJsonAsync<SecurityLicensePayload>().GetAwaiter().GetResult();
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
