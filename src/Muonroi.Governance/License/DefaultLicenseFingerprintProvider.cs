namespace Muonroi.Governance.License;

/// <summary>
/// Thin adapter delegating to the single-source <see cref="LicenseFingerprintCalculator"/> in
/// <c>Muonroi.Governance.Abstractions</c>.
/// </summary>
internal sealed class DefaultLicenseFingerprintProvider(
    LicenseConfigs configs,
    IHostEnvironment? environment) : ILicenseFingerprintProvider
{
    public string GetFingerprint() => LicenseFingerprintCalculator.Compute(configs, environment);
}
