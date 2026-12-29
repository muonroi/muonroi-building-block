namespace Muonroi.Pdf.Enterprise.License;

/// <summary>
/// Real <see cref="IFeatureGate"/> bound to the shared Muonroi license state.
/// </summary>
/// <remarks>
/// The preferred constructor takes the singleton <see cref="LicenseState"/> +
/// <see cref="LicenseRuntimeStatus"/> pair, so the gate itself can safely be a
/// singleton. The <see cref="ILicenseGuard"/> constructor is kept for compatibility;
/// note <c>ILicenseGuard</c> is registered <i>scoped</i> by governance, so a singleton
/// gate must not capture it (captive dependency — Development hosts with scope
/// validation fail to build). <c>AddPdfEnterprise</c> wires the singleton pair.
/// Do NOT call <c>ILicenseGuard.EnsureFeature</c> — that throws <c>MInternalException</c>
/// (governance-specific boundary). Throw the PDF-specific
/// <see cref="FeatureNotLicensedException"/> to preserve the clean boundary.
/// </remarks>
public sealed class LicenseFeatureGate : IFeatureGate
{
    private readonly Func<string, bool> _hasFeature;

    /// <summary>Creates a gate over the singleton license state (preferred).</summary>
    public LicenseFeatureGate(LicenseState state, LicenseRuntimeStatus? runtimeStatus = null)
    {
        MGuard.NotNull(state);
        LicenseRuntimeStatus status = runtimeStatus ?? new LicenseRuntimeStatus();
        _hasFeature = key => status.HasFeature(state, key);
    }

    /// <summary>Creates a gate delegating to a license guard (compatibility).</summary>
    public LicenseFeatureGate(ILicenseGuard licenseGuard)
    {
        MGuard.NotNull(licenseGuard);
        _hasFeature = licenseGuard.HasFeature;
    }

    /// <inheritdoc/>
    public bool IsEnabled(string capabilityKey)
        => !string.IsNullOrWhiteSpace(capabilityKey) && _hasFeature(capabilityKey);

    /// <inheritdoc/>
    public void EnsureFeatureOrThrow(string capabilityKey)
    {
        if (!IsEnabled(capabilityKey))
        {
#pragma warning disable MSTD0001
            throw new FeatureNotLicensedException(capabilityKey);
#pragma warning restore MSTD0001
        }
    }
}
