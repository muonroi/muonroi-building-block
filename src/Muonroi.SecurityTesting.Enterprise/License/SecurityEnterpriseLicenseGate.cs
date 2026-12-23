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

    /// <summary>
    /// Initializes a new instance of the <see cref="SecurityEnterpriseLicenseGate"/> class with an optional direct <see cref="ILicenseGuard"/>.
    /// </summary>
    /// <param name="licenseGuard">Optional direct license guard instance.</param>
    /// <param name="logger">Optional structured logger.</param>
    public SecurityEnterpriseLicenseGate(
        ILicenseGuard? licenseGuard = null,
        IMLog<SecurityEnterpriseLicenseGate>? logger = null)
    {
        _licenseGuard = licenseGuard;
        _logger = logger;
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
    }

    /// <inheritdoc />
    public bool IsLicensed(ILicenseGuard? overrideGuard = null)
    {
        if (overrideGuard is not null)
        {
            return EvaluateGuard(overrideGuard);
        }

        if (_licenseGuard is not null)
        {
            return EvaluateGuard(_licenseGuard);
        }

        if (_scopeFactory is not null)
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            ILicenseGuard? scopedGuard = scope.ServiceProvider.GetService<ILicenseGuard>();
            return scopedGuard is not null && EvaluateGuard(scopedGuard);
        }

        return false;
    }

    /// <inheritdoc />
    public void EnsureLicensed(ILicenseGuard? overrideGuard = null)
    {
        if (overrideGuard is not null)
        {
            if (EvaluateGuard(overrideGuard))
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

            ThrowUnlicensed(scopedGuard?.Tier.ToString() ?? "Unconfigured");
        }

        ThrowUnlicensed("Unconfigured");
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
