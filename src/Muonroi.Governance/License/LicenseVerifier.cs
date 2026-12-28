namespace Muonroi.Governance.License;

/// <summary>
/// Represents the License Verifier. Delegates cryptographic verification and root-of-trust
/// validation to the single-source <see cref="LicenseVerificationEngine"/> in
/// <c>Muonroi.Governance.Abstractions</c>.
/// </summary>
public sealed class LicenseVerifier
{
    private readonly LicenseVerificationEngine _engine;

    /// <summary>
    /// Creates a verifier that trusts only the Muonroi root keys compiled into <c>Muonroi.Governance.Abstractions</c>.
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
        _engine = new LicenseVerificationEngine(
            MGuard.NotNull(configs),
            environment,
            MGuard.NotNull(jsonSerializeService),
            MGuard.NotNull(trustAnchors),
            logInfo: logger is null ? null : (tpl, args) => logger.Info(tpl, args),
            logWarn: logger is null ? null : (tpl, args) => logger.Warn(tpl, args));
    }

    /// <summary>
    /// Executes the Verify Async operation.
    /// </summary>
    public Task<LicenseState> VerifyAsync(
        LicensePayload? payload,
        ActivationProof? activationProof,
        string runtimeFingerprint)
    {
        return Task.FromResult(Verify(payload, activationProof, runtimeFingerprint));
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
        return _engine.Verify(payload, activationProof, runtimeFingerprint);
    }
}
