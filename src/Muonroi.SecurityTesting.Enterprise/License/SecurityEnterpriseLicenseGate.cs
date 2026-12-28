namespace Muonroi.SecurityTesting.Enterprise.License;

/// <summary>
/// Exception thrown when an application attempts to execute the commercial Muonroi Enterprise
/// Runtime Security and IAST audit suite without an active <c>security.runtime_audit</c> license entitlement.
/// </summary>
public sealed class SecurityTestingLicenseException : MException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SecurityTestingLicenseException"/> class.
    /// </summary>
    /// <param name="message">The human-readable license violation message.</param>
    /// <param name="requiredCapability">The missing license capability identifier.</param>
    /// <param name="callerMember">Compiler-injected calling member name.</param>
    /// <param name="callerFile">Compiler-injected calling source file path.</param>
    /// <param name="callerLine">Compiler-injected calling source line number.</param>
    public SecurityTestingLicenseException(
        string message,
        string requiredCapability = LicenseCapabilityResolver.Capabilities.SecurityRuntimeAudit,
        [CallerMemberName] string? callerMember = null,
        [CallerFilePath] string? callerFile = null,
        [CallerLineNumber] int callerLine = 0)
        : base("SECURITY_RUNTIME_AUDIT_UNLICENSED", message, MExceptionCategory.Security, StatusCodes.Status403Forbidden)
    {
        RequiredCapability = MGuard.NotEmpty(requiredCapability);
        CallerMethod = callerMember;
        CallerFile = callerFile;
        CallerLine = callerLine;
        SourcePackage = ExtractPackageName(callerFile);
        Details["RequiredCapability"] = RequiredCapability;
    }

    /// <summary>
    /// Gets the license capability key required to unlock the Enterprise security audit suite.
    /// </summary>
    public string RequiredCapability { get; }
}

/// <summary>
/// Abstraction over license verification for the commercial Enterprise security testing engine.
/// </summary>
public interface ISecurityEnterpriseLicenseGate
{
    /// <summary>
    /// Determines whether the current or supplied <see cref="ILicenseGuard"/> grants access
    /// to <see cref="LicenseCapabilityResolver.Capabilities.SecurityRuntimeAudit"/>.
    /// </summary>
    /// <param name="overrideGuard">Optional host-scoped <see cref="ILicenseGuard"/> overriding the container instance.</param>
    /// <returns><see langword="true"/> if licensed; otherwise <see langword="false"/>.</returns>
    bool IsLicensed(ILicenseGuard? overrideGuard = null);

    /// <summary>
    /// Verifies that <see cref="LicenseCapabilityResolver.Capabilities.SecurityRuntimeAudit"/> is licensed,
    /// throwing <see cref="SecurityTestingLicenseException"/> when unlicensed.
    /// </summary>
    /// <param name="overrideGuard">Optional host-scoped <see cref="ILicenseGuard"/> overriding the container instance.</param>
    /// <exception cref="SecurityTestingLicenseException">Thrown when the active license does not include runtime security auditing.</exception>
    void EnsureLicensed(ILicenseGuard? overrideGuard = null);
}

/// <summary>
/// Verifies that the active <see cref="ILicenseGuard"/> authorizes the commercial
/// <see cref="LicenseCapabilityResolver.Capabilities.SecurityRuntimeAudit"/> capability (<c>security.runtime_audit</c>).
/// </summary>
public sealed class SecurityEnterpriseLicenseGate : ISecurityEnterpriseLicenseGate
{
    private const string LegacyFeatureAlias = "security-runtime-audit";

    private readonly ILicenseGuard? _licenseGuard;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly IMLog<SecurityEnterpriseLicenseGate>? _logger;
    private readonly LicenseTrustAnchors _trustAnchors;

    /// <summary>
    /// Initializes a new instance of the <see cref="SecurityEnterpriseLicenseGate"/> class with an optional direct <see cref="ILicenseGuard"/>.
    /// </summary>
    /// <param name="licenseGuard">Optional direct license guard instance.</param>
    /// <param name="logger">Optional structured logger.</param>
    public SecurityEnterpriseLicenseGate(
        ILicenseGuard? licenseGuard = null,
        IMLog<SecurityEnterpriseLicenseGate>? logger = null)
        : this(licenseGuard, logger, LicenseTrustAnchors.Embedded)
    {
    }

    internal SecurityEnterpriseLicenseGate(
        ILicenseGuard? licenseGuard,
        IMLog<SecurityEnterpriseLicenseGate>? logger,
        LicenseTrustAnchors trustAnchors)
    {
        _licenseGuard = licenseGuard;
        _logger = logger;
        _trustAnchors = MGuard.NotNull(trustAnchors);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SecurityEnterpriseLicenseGate"/> class using an
    /// <see cref="IServiceScopeFactory"/> so scoped <see cref="ILicenseGuard"/> registrations can be safely
    /// resolved from a singleton gate under ASP.NET Core DI scope validation (<c>ValidateScopes = true</c>).
    /// </summary>
    /// <param name="scopeFactory">Service scope factory used to resolve scoped <see cref="ILicenseGuard"/> instances.</param>
    /// <param name="logger">Optional structured logger.</param>
    public SecurityEnterpriseLicenseGate(
        IServiceScopeFactory scopeFactory,
        IMLog<SecurityEnterpriseLicenseGate>? logger = null)
    {
        _scopeFactory = MGuard.NotNull(scopeFactory);
        _logger = logger;
        _trustAnchors = LicenseTrustAnchors.Embedded;
    }

    /// <inheritdoc />
    public bool IsLicensed(ILicenseGuard? overrideGuard = null) =>
        IsLicensed(overrideGuard, hostServices: null);

    /// <summary>
    /// Evaluates license entitlement against <paramref name="overrideGuard"/>, the container's
    /// <see cref="ILicenseGuard"/>, and — when an older <c>Muonroi.Governance</c> package or earlier
    /// app registration produced a non-entitled guard — verifies the host's configured
    /// <see cref="LicenseConfigs"/> / <see cref="IConfiguration"/> directly via the single-source
    /// <see cref="LicenseVerificationEngine"/>.
    /// </summary>
    internal bool IsLicensed(ILicenseGuard? overrideGuard, IServiceProvider? hostServices)
    {
        if (overrideGuard is not null && EvaluateGuard(overrideGuard))
        {
            return true;
        }

        if (overrideGuard is null && _licenseGuard is not null && EvaluateGuard(_licenseGuard))
        {
            return true;
        }

        if (overrideGuard is null && _scopeFactory is not null)
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            ILicenseGuard? scopedGuard = scope.ServiceProvider.GetService<ILicenseGuard>();
            if (scopedGuard is not null && EvaluateGuard(scopedGuard))
            {
                return true;
            }

            if (TryEvaluateHostLicenseConfiguration(hostServices ?? scope.ServiceProvider))
            {
                return true;
            }
        }
        else if (hostServices is not null && TryEvaluateHostLicenseConfiguration(hostServices))
        {
            return true;
        }

        return false;
    }

    /// <inheritdoc />
    public void EnsureLicensed(ILicenseGuard? overrideGuard = null) =>
        EnsureLicensed(overrideGuard, hostServices: null);

    /// <summary>
    /// Verifies that <see cref="LicenseCapabilityResolver.Capabilities.SecurityRuntimeAudit"/> is licensed,
    /// consulting both <paramref name="overrideGuard"/> / DI <see cref="ILicenseGuard"/> and, when needed for
    /// cross-version <c>Muonroi.Governance</c> compatibility (GAP 129-1), verifying the host's
    /// <see cref="LicenseConfigs"/> / <see cref="IConfiguration"/> through the single-source
    /// <see cref="LicenseVerificationEngine"/>.
    /// </summary>
    internal void EnsureLicensed(ILicenseGuard? overrideGuard, IServiceProvider? hostServices)
    {
        if (overrideGuard is not null)
        {
            if (EvaluateGuard(overrideGuard))
            {
                return;
            }

            if (hostServices is not null && TryEvaluateHostLicenseConfiguration(hostServices))
            {
                return;
            }

            ThrowUnlicensed(overrideGuard.Tier.ToString());
        }

        if (_licenseGuard is not null)
        {
            if (EvaluateGuard(_licenseGuard))
            {
                return;
            }

            if (hostServices is not null && TryEvaluateHostLicenseConfiguration(hostServices))
            {
                return;
            }

            ThrowUnlicensed(_licenseGuard.Tier.ToString());
        }

        if (_scopeFactory is not null)
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            ILicenseGuard? scopedGuard = scope.ServiceProvider.GetService<ILicenseGuard>();
            if (scopedGuard is not null && EvaluateGuard(scopedGuard))
            {
                return;
            }

            if (TryEvaluateHostLicenseConfiguration(hostServices ?? scope.ServiceProvider))
            {
                return;
            }

            ThrowUnlicensed(scopedGuard?.Tier.ToString() ?? "Unconfigured");
        }

        if (hostServices is not null && TryEvaluateHostLicenseConfiguration(hostServices))
        {
            return;
        }

        ThrowUnlicensed("Unconfigured");
    }

    /// <summary>
    /// GAP 129-1: When a target Muonroi app references an older <c>Muonroi.Governance</c> (e.g. alpha.15,
    /// pre-<c>SigningKeyCertificate</c>) or registered an unconfigured Free <see cref="LicenseConfigs"/>
    /// before the test harness applied its configuration, verify the host's <see cref="LicenseConfigs"/>
    /// and <see cref="IConfiguration"/> directly through the single-source <see cref="LicenseVerificationEngine"/>
    /// pinned to <see cref="LicenseTrustAnchors.Embedded"/>. Still fails closed on missing, expired,
    /// wrong-fingerprint, or untrusted/forged proofs.
    /// </summary>
    private bool TryEvaluateHostLicenseConfiguration(IServiceProvider serviceProvider)
    {
        List<LicenseConfigs> candidates = [];

        try
        {
            LicenseConfigs? registered = serviceProvider.GetService<LicenseConfigs>();
            if (registered is not null)
            {
                candidates.Add(registered);
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[SecurityEnterpriseLicenseGate] Could not resolve registered LicenseConfigs: {Message}",
                ex.Message);
        }

        try
        {
            IConfiguration? configuration = serviceProvider.GetService<IConfiguration>();
            if (configuration is not null)
            {
                IConfigurationSection section = configuration.GetSection(LicenseConfigs.SectionName);
                if (section.Exists())
                {
                    LicenseConfigs bound = new();
                    section.Bind(bound);
                    candidates.Add(bound);
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[SecurityEnterpriseLicenseGate] Could not bind LicenseConfigs from host IConfiguration: {Message}",
                ex.Message);
        }

        if (candidates.Count == 0)
        {
            return false;
        }

        IHostEnvironment? env = null;
        try
        {
            env = serviceProvider.GetService<IHostEnvironment>();
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[SecurityEnterpriseLicenseGate] Could not resolve host IHostEnvironment for license fingerprint: {Message}",
                ex.Message);
        }

        foreach (LicenseConfigs cfg in candidates)
        {
            if (string.IsNullOrWhiteSpace(cfg.ActivationProofPath) && string.IsNullOrWhiteSpace(cfg.LicenseFilePath))
            {
                continue;
            }

            try
            {
                LicenseVerificationEngine engine = new(
                    cfg,
                    env,
                    trustAnchors: _trustAnchors,
                    logWarn: _logger is null ? null : (tpl, args) => _logger.Warn(tpl, args));
                string fingerprint = LicenseFingerprintCalculator.Compute(cfg, env);
                ActivationProof? proof = engine.LoadActivationProof();
                LicensePayload? payload = engine.LoadPayload(proof);
                LicenseState state = engine.Verify(payload, proof, fingerprint);
                if (EvaluateState(state))
                {
                    return true;
                }
            }
            catch (Exception ex)
            {
                _logger?.Warn(
                    "[SecurityEnterpriseLicenseGate] Direct LicenseVerificationEngine fallback failed: {Message}",
                    ex.Message);
            }
        }

        return false;
    }

    private static bool EvaluateState(LicenseState state)
    {
        if (!state.IsValid)
        {
            return false;
        }

        if (state.HasFeature(LicenseCapabilityResolver.Capabilities.SecurityRuntimeAudit)
            || state.HasFeature(LegacyFeatureAlias))
        {
            return true;
        }

        return state.TrustedTier == LicenseTier.Enterprise || state.Tier == LicenseTier.Enterprise;
    }

    private static bool EvaluateGuard(ILicenseGuard effectiveGuard)
    {
        if (effectiveGuard.HasFeature(LicenseCapabilityResolver.Capabilities.SecurityRuntimeAudit) ||
            effectiveGuard.HasFeature(LegacyFeatureAlias))
        {
            return true;
        }

        if (effectiveGuard.Tier == LicenseTier.Enterprise)
        {
            LicenseState? currentState = effectiveGuard.Current;
            return currentState is null || currentState.IsValid;
        }

        return false;
    }

    private void ThrowUnlicensed(string tierName)
    {
        string message =
            $"Muonroi.SecurityTesting.Enterprise requires an Enterprise tier license or a Licensed tier entitlement for capability " +
            $"'{LicenseCapabilityResolver.Capabilities.SecurityRuntimeAudit}'. Current license tier: '{tierName}'.";

        _logger?.Warn(
            "[SecurityEnterpriseLicenseGate] License check denied for capability {Capability}. Tier={Tier}",
            LicenseCapabilityResolver.Capabilities.SecurityRuntimeAudit,
            tierName);

        throw new SecurityTestingLicenseException(
            message,
            LicenseCapabilityResolver.Capabilities.SecurityRuntimeAudit);
    }
}
