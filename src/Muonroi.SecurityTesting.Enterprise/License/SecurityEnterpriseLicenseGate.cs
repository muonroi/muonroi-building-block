using Muonroi.SecurityTesting.Enterprise.Iast;

namespace Muonroi.SecurityTesting.Enterprise.License;

/// <summary>
/// Exception thrown when an application attempts to execute the commercial Muonroi Enterprise
/// Runtime Security and IAST audit suite without an active <c>security.runtime_audit</c> license entitlement.
/// </summary>
public sealed class SecurityTestingLicenseException : Exception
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
        string requiredCapability = SecurityEnterpriseLicenseGate.SecurityRuntimeAuditCapability,
        [CallerMemberName] string? callerMember = null,
        [CallerFilePath] string? callerFile = null,
        [CallerLineNumber] int callerLine = 0)
        : base(message)
    {
        ErrorCode = "SECURITY_RUNTIME_AUDIT_UNLICENSED";
        StatusCode = StatusCodes.Status403Forbidden;
        RequiredCapability = SecurityGuard.NotEmpty(requiredCapability);
        CallerMethod = callerMember;
        CallerFile = callerFile;
        CallerLine = callerLine;
        SourcePackage = "Muonroi.SecurityTesting.Enterprise";
        Details = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["RequiredCapability"] = RequiredCapability
        };
    }

    /// <summary>Gets the canonical machine-readable error code.</summary>
    public string ErrorCode { get; }

    /// <summary>Gets the HTTP status code associated with license denial (<c>403</c>).</summary>
    public int StatusCode { get; }

    /// <summary>Gets the HTTP status code associated with license denial (<c>403</c>), preserving compatibility with <c>MException.HttpStatusCode</c>.</summary>
    public int HttpStatusCode => StatusCode;

    /// <summary>Gets the license capability key required to unlock the Enterprise security audit suite.</summary>
    public string RequiredCapability { get; }

    /// <summary>Gets the caller member name.</summary>
    public string? CallerMethod { get; }

    /// <summary>Gets the caller source file path.</summary>
    public string? CallerFile { get; }

    /// <summary>Gets the caller source line number.</summary>
    public int CallerLine { get; }

    /// <summary>Gets the source package identifier.</summary>
    public string SourcePackage { get; }

    /// <summary>Gets structured diagnostic details for the license failure.</summary>
    public IDictionary<string, object?> Details { get; }
}

/// <summary>
/// Abstraction over license verification for the commercial Enterprise security testing engine.
/// </summary>
public interface ISecurityEnterpriseLicenseGate
{
    /// <summary>
    /// Determines whether the current or supplied license guard (<see cref="ISecurityLicenseGuard"/> or a host
    /// <c>Muonroi.Governance.License.ILicenseGuard</c>) grants access to <c>security.runtime_audit</c>.
    /// </summary>
    /// <param name="overrideGuard">Optional host-scoped license guard overriding the container instance.</param>
    /// <returns><see langword="true"/> if licensed; otherwise <see langword="false"/>.</returns>
    bool IsLicensed(object? overrideGuard = null);

    /// <summary>
    /// Verifies that <c>security.runtime_audit</c> is licensed, throwing
    /// <see cref="SecurityTestingLicenseException"/> when unlicensed.
    /// </summary>
    /// <param name="overrideGuard">Optional host-scoped license guard overriding the container instance.</param>
    /// <exception cref="SecurityTestingLicenseException">Thrown when the active license does not include runtime security auditing.</exception>
    void EnsureLicensed(object? overrideGuard = null);
}

/// <summary>
/// Verifies that the active license guard or host <c>LicenseConfigs</c> authorizes the commercial
/// <c>security.runtime_audit</c> capability without taking any compile-time or NuGet dependency on
/// <c>Muonroi.Governance</c> or <c>Muonroi.Governance.Abstractions</c>.
/// </summary>
public sealed class SecurityEnterpriseLicenseGate : ISecurityEnterpriseLicenseGate
{
    /// <summary>Canonical capability key required to execute the Enterprise runtime security audit suite.</summary>
    public const string SecurityRuntimeAuditCapability = "security.runtime_audit";

    private const string LegacyFeatureAlias = "security-runtime-audit";
    private const string HostLicenseGuardInterfaceName = "Muonroi.Governance.License.ILicenseGuard";
    private const string HostLicenseConfigsTypeName = "Muonroi.Governance.Abstractions.License.LicenseConfigs";
    private const string LegacyHostLicenseConfigsTypeName = "Muonroi.Governance.License.LicenseConfigs";

    private readonly object? _licenseGuard;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly ILogger<SecurityEnterpriseLicenseGate>? _logger;
    private readonly SecurityLicenseTrustAnchors _trustAnchors;

    /// <summary>
    /// Initializes a new instance of the <see cref="SecurityEnterpriseLicenseGate"/> class with an optional direct guard.
    /// </summary>
    /// <param name="licenseGuard">Optional direct <see cref="ISecurityLicenseGuard"/> or host <c>ILicenseGuard</c>.</param>
    /// <param name="logger">Optional structured logger.</param>
    public SecurityEnterpriseLicenseGate(
        object? licenseGuard = null,
        ILogger<SecurityEnterpriseLicenseGate>? logger = null)
        : this(licenseGuard, logger, SecurityLicenseTrustAnchors.Embedded)
    {
    }

    internal SecurityEnterpriseLicenseGate(
        object? licenseGuard,
        ILogger<SecurityEnterpriseLicenseGate>? logger,
        SecurityLicenseTrustAnchors trustAnchors)
    {
        _licenseGuard = licenseGuard;
        _logger = logger;
        _trustAnchors = SecurityGuard.NotNull(trustAnchors);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SecurityEnterpriseLicenseGate"/> class using an
    /// <see cref="IServiceScopeFactory"/> so scoped license guards can be safely resolved under
    /// ASP.NET Core DI scope validation (<c>ValidateScopes = true</c>).
    /// </summary>
    /// <param name="scopeFactory">Service scope factory used to resolve scoped license guards.</param>
    /// <param name="logger">Optional structured logger.</param>
    public SecurityEnterpriseLicenseGate(
        IServiceScopeFactory scopeFactory,
        ILogger<SecurityEnterpriseLicenseGate>? logger = null)
    {
        _scopeFactory = SecurityGuard.NotNull(scopeFactory);
        _logger = logger;
        _trustAnchors = SecurityLicenseTrustAnchors.Embedded;
    }

    /// <inheritdoc />
    public bool IsLicensed(object? overrideGuard = null) =>
        IsLicensed(overrideGuard, hostServices: null);

    internal bool IsLicensed(object? overrideGuard, IServiceProvider? hostServices)
    {
        if (overrideGuard is not null && EvaluateAnyGuard(overrideGuard))
        {
            return true;
        }

        if (overrideGuard is null && _licenseGuard is not null && EvaluateAnyGuard(_licenseGuard))
        {
            return true;
        }

        if (overrideGuard is null && _scopeFactory is not null)
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            IServiceProvider effectiveSp = hostServices ?? scope.ServiceProvider;
            object? scopedGuard = ResolveAnyGuardFromProvider(scope.ServiceProvider);
            if (scopedGuard is not null && EvaluateAnyGuard(scopedGuard))
            {
                return true;
            }

            if (hostServices is not null)
            {
                object? hostGuard = ResolveAnyGuardFromProvider(hostServices);
                if (hostGuard is not null && EvaluateAnyGuard(hostGuard))
                {
                    return true;
                }
            }

            if (TryEvaluateHostLicenseConfiguration(effectiveSp))
            {
                return true;
            }
        }
        else if (hostServices is not null)
        {
            object? hostGuard = ResolveAnyGuardFromProvider(hostServices);
            if (hostGuard is not null && EvaluateAnyGuard(hostGuard))
            {
                return true;
            }

            if (TryEvaluateHostLicenseConfiguration(hostServices))
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc />
    public void EnsureLicensed(object? overrideGuard = null) =>
        EnsureLicensed(overrideGuard, hostServices: null);

    internal void EnsureLicensed(object? overrideGuard, IServiceProvider? hostServices)
    {
        if (overrideGuard is not null)
        {
            if (EvaluateAnyGuard(overrideGuard))
            {
                return;
            }

            if (hostServices is not null)
            {
                object? hostGuard = ResolveAnyGuardFromProvider(hostServices);
                if (hostGuard is not null && EvaluateAnyGuard(hostGuard))
                {
                    return;
                }

                if (TryEvaluateHostLicenseConfiguration(hostServices))
                {
                    return;
                }
            }

            ThrowUnlicensed(ReadGuardTierLabel(overrideGuard));
        }

        if (_licenseGuard is not null)
        {
            if (EvaluateAnyGuard(_licenseGuard))
            {
                return;
            }

            if (hostServices is not null && TryEvaluateHostLicenseConfiguration(hostServices))
            {
                return;
            }

            ThrowUnlicensed(ReadGuardTierLabel(_licenseGuard));
        }

        if (_scopeFactory is not null)
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            object? scopedGuard = ResolveAnyGuardFromProvider(scope.ServiceProvider);
            if (scopedGuard is not null && EvaluateAnyGuard(scopedGuard))
            {
                return;
            }

            if (hostServices is not null)
            {
                object? hostGuard = ResolveAnyGuardFromProvider(hostServices);
                if (hostGuard is not null && EvaluateAnyGuard(hostGuard))
                {
                    return;
                }
            }

            if (TryEvaluateHostLicenseConfiguration(hostServices ?? scope.ServiceProvider))
            {
                return;
            }

            ThrowUnlicensed(scopedGuard is not null ? ReadGuardTierLabel(scopedGuard) : "Unconfigured");
        }

        if (hostServices is not null)
        {
            object? hostGuard = ResolveAnyGuardFromProvider(hostServices);
            if (hostGuard is not null && EvaluateAnyGuard(hostGuard))
            {
                return;
            }

            if (TryEvaluateHostLicenseConfiguration(hostServices))
            {
                return;
            }
        }

        ThrowUnlicensed("Unconfigured");
    }

    internal static object? ResolveAnyGuardFromProvider(IServiceProvider serviceProvider)
    {
        ISecurityLicenseGuard? scannerGuard = serviceProvider.GetService<ISecurityLicenseGuard>();
        if (scannerGuard is not null)
        {
            return scannerGuard;
        }

        Type? hostGuardType = EnterpriseDynamicSpyBridge.ResolveLoadedType(HostLicenseGuardInterfaceName);
        return hostGuardType is not null ? serviceProvider.GetService(hostGuardType) : null;
    }

    private bool TryEvaluateHostLicenseConfiguration(IServiceProvider serviceProvider)
    {
        List<SecurityLicenseConfigs> candidates = [];

        try
        {
            SecurityLicenseConfigs? scannerConfigs = serviceProvider.GetService<SecurityLicenseConfigs>();
            if (scannerConfigs is not null)
            {
                candidates.Add(scannerConfigs);
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[SecurityEnterpriseLicenseGate] Could not resolve SecurityLicenseConfigs: {Message}",
                ex.Message);
        }

        TryReadHostLicenseConfigs(serviceProvider, HostLicenseConfigsTypeName, candidates);
        TryReadHostLicenseConfigs(serviceProvider, LegacyHostLicenseConfigsTypeName, candidates);

        try
        {
            IConfiguration? configuration = serviceProvider.GetService<IConfiguration>();
            if (configuration is not null)
            {
                IConfigurationSection section = configuration.GetSection(SecurityLicenseConfigs.SectionName);
                if (section.Exists())
                {
                    SecurityLicenseConfigs bound = new();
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

        foreach (SecurityLicenseConfigs cfg in candidates)
        {
            if (string.IsNullOrWhiteSpace(cfg.ActivationProofPath) && string.IsNullOrWhiteSpace(cfg.LicenseFilePath))
            {
                continue;
            }

            try
            {
                SecurityLicenseVerificationEngine engine = new(
                    cfg,
                    env,
                    trustAnchors: _trustAnchors,
                    logger: _logger);
                string fingerprint = SecurityLicenseFingerprintCalculator.Compute(cfg, env);
                SecurityActivationProof? proof = engine.LoadActivationProof();
                SecurityLicensePayload? payload = engine.LoadPayload(proof);
                SecurityLicenseState state = engine.Verify(payload, proof, fingerprint);
                if (EvaluateState(state))
                {
                    return true;
                }
            }
            catch (Exception ex)
            {
                _logger?.Warn(
                    "[SecurityEnterpriseLicenseGate] Direct SecurityLicenseVerificationEngine fallback failed: {Message}",
                    ex.Message);
            }
        }

        return false;
    }

    private void TryReadHostLicenseConfigs(
        IServiceProvider serviceProvider,
        string typeName,
        List<SecurityLicenseConfigs> destination)
    {
        try
        {
            Type? hostConfigsType = EnterpriseDynamicSpyBridge.ResolveLoadedType(typeName);
            if (hostConfigsType is null)
            {
                return;
            }

            object? hostConfigs = serviceProvider.GetService(hostConfigsType);
            if (hostConfigs is null)
            {
                return;
            }

            SecurityLicenseConfigs mapped = new()
            {
                ActivationProofPath = ReadStringProperty(hostConfigs, "ActivationProofPath"),
                LicenseFilePath = ReadStringProperty(hostConfigs, "LicenseFilePath"),
                PublicKeyPath = ReadStringProperty(hostConfigs, "PublicKeyPath"),
                ProjectSeed = ReadStringProperty(hostConfigs, "ProjectSeed"),
                FingerprintSalt = ReadStringProperty(hostConfigs, "FingerprintSalt")
            };

            string? scopeName = ReadStringProperty(hostConfigs, "FingerprintScope");
            if (!string.IsNullOrWhiteSpace(scopeName)
                && Enum.TryParse(scopeName, ignoreCase: true, out SecurityLicenseFingerprintScope parsedScope))
            {
                mapped.FingerprintScope = parsedScope;
            }

            destination.Add(mapped);
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[SecurityEnterpriseLicenseGate] Could not inspect host '{TypeName}': {Message}",
                typeName,
                ex.Message);
        }
    }

    private static string? ReadStringProperty(object instance, string propertyName) =>
        instance.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance)?.GetValue(instance)?.ToString();

    private static bool EvaluateState(SecurityLicenseState state)
    {
        if (!state.IsValid)
        {
            return false;
        }

        if (state.HasFeature(SecurityRuntimeAuditCapability) || state.HasFeature(LegacyFeatureAlias))
        {
            return true;
        }

        return state.TrustedTier == SecurityLicenseTier.Enterprise || state.Tier == SecurityLicenseTier.Enterprise;
    }

    private bool EvaluateAnyGuard(object effectiveGuard)
    {
        if (effectiveGuard is ISecurityLicenseGuard scannerGuard)
        {
            if (scannerGuard.HasFeature(SecurityRuntimeAuditCapability) || scannerGuard.HasFeature(LegacyFeatureAlias))
            {
                return true;
            }

            if (scannerGuard.Tier == SecurityLicenseTier.Enterprise)
            {
                return scannerGuard.Current.IsValid;
            }

            return false;
        }

        try
        {
            Type guardType = effectiveGuard.GetType();
            MethodInfo? hasFeatureMethod = guardType.GetMethod("HasFeature", [typeof(string)]);
            if (hasFeatureMethod is not null)
            {
                if (hasFeatureMethod.Invoke(effectiveGuard, [SecurityRuntimeAuditCapability]) is true
                    || hasFeatureMethod.Invoke(effectiveGuard, [LegacyFeatureAlias]) is true)
                {
                    return true;
                }
            }

            string? tierName = guardType.GetProperty("Tier")?.GetValue(effectiveGuard)?.ToString();
            if (string.Equals(tierName, nameof(SecurityLicenseTier.Enterprise), StringComparison.OrdinalIgnoreCase))
            {
                object? currentState = guardType.GetProperty("Current")?.GetValue(effectiveGuard);
                if (currentState is null)
                {
                    return true;
                }

                object? isValidObj = currentState.GetType().GetProperty("IsValid")?.GetValue(currentState);
                return isValidObj is not bool isValid || isValid;
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn(
                "[SecurityEnterpriseLicenseGate] Reflective inspection of host license guard '{Type}' failed: {Message}",
                effectiveGuard.GetType().FullName,
                ex.Message);
        }

        return false;
    }

    private static string ReadGuardTierLabel(object guard)
    {
        if (guard is ISecurityLicenseGuard scannerGuard)
        {
            return scannerGuard.Tier.ToString();
        }

        try
        {
            return guard.GetType().GetProperty("Tier")?.GetValue(guard)?.ToString() ?? "Unknown";
        }
        catch (Exception ex)
        {
            return $"Unknown({ex.GetType().Name})";
        }
    }

    [SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Self-contained Enterprise scanner throws SecurityTestingLicenseException without referencing Muonroi.Core.Abstractions.MException (GAP 132-1).")]
    private void ThrowUnlicensed(string tierName)
    {
        string message =
            $"Muonroi.SecurityTesting.Enterprise requires an Enterprise tier license or a Licensed tier entitlement for capability " +
            $"'{SecurityRuntimeAuditCapability}'. Current license tier: '{tierName}'.";

        _logger?.Warn(
            "[SecurityEnterpriseLicenseGate] License check denied for capability {Capability}. Tier={Tier}",
            SecurityRuntimeAuditCapability,
            tierName);

        throw new SecurityTestingLicenseException(message, SecurityRuntimeAuditCapability);
    }
}
