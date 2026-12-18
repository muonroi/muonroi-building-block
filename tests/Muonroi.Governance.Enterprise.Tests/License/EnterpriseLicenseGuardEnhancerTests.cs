using System.Diagnostics;
using System.Reflection.Emit;
using Muonroi.Core.Abstractions.Context;
using Muonroi.Tenancy.Core;

namespace Muonroi.Governance.Enterprise.Tests.License;

[Collection("EnvVarSequential")]
public sealed class EnterpriseLicenseGuardEnhancerTests
{
    private static LicenseState CreateEnterpriseState(
        bool valid = true,
        LicenseTier tier = LicenseTier.Enterprise,
        ActivationProof? proof = null) => new()
    {
        IsValid = valid,
        Tier = tier,
        ActivationProof = proof,
        Payload = new LicensePayload
        {
            LicenseId = "LIC-ENT",
            AllowedFeatures = ["api.read", "db.write", FreeTierFeatures.Premium.AuditTrail]
        }
    };

    private static LicenseConfigs CreateProdConfigs(bool antiTamper = true, LicenseFailMode failMode = LicenseFailMode.Hard)
    {
        LicenseConfigs cfg = new()
        {
            EnforcementMode = LicenseEnforcementMode.Production,
            EnableAntiTampering = antiTamper,
            AntiTamperingCheckIntervalSeconds = 0,
            FailMode = failMode,
            EnableHardwareBreakpointDetection = false
        };
        cfg.Enterprise.EnableSecureDefaults = true;
        cfg.Enterprise.AllowPolicyBypassInProduction = false;
        return cfg;
    }

    #region EnterpriseLicenseGuardEnhancer

    [Fact]
    public void OnStartup_NonProductionOrFreeTier_SkipsVerificationAndAntiTamper()
    {
        IAssemblyHashCollector collector = Substitute.For<IAssemblyHashCollector>();
        CodeIntegrityVerifier verifier = new(collector);
        LicenseConfigs configs = new()
        {
            EnforcementMode = LicenseEnforcementMode.Development,
            EnableAntiTampering = true
        };
        AntiTamperDetector detector = new(configs);
        EnterpriseLicenseGuardEnhancer enhancer = new(configs, verifier, detector);

        enhancer.OnStartup(configs, CreateEnterpriseState(tier: LicenseTier.Free));
        enhancer.OnStartup(configs, CreateEnterpriseState(tier: LicenseTier.Enterprise));

        collector.DidNotReceive().Collect();
    }

    [Fact]
    public void OnStartup_ProductionEnterprise_RunsIntegrityAndAntiTamper()
    {
        IAssemblyHashCollector collector = Substitute.For<IAssemblyHashCollector>();
        AssemblyManifestEntry entry = new() { AssemblyName = "App", Version = "1.0", Sha256Hash = "OK" };
        collector.Collect().Returns([entry]);

        CodeIntegrityVerifier verifier = new(collector);
        LicenseConfigs configs = CreateProdConfigs(antiTamper: true, failMode: LicenseFailMode.Hard);
        AntiTamperDetector detector = new(configs);

        ISystemExecutionContextAccessor ctxAccessor = Substitute.For<ISystemExecutionContextAccessor>();
        ctxAccessor.Get().Returns(new SystemExecutionContext("tenant-startup", null, null, "test", null, null, false, null, "test"));

        using ActivityListener listener = new()
        {
            ShouldListenTo = s => s.Name == AntiTamperingRuntimeTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);

        EnterpriseLicenseGuardEnhancer enhancer = new(configs, verifier, detector, null, ctxAccessor);
        LicenseState state = CreateEnterpriseState(proof: new ActivationProof { AllowedAssemblyHashes = [entry] });

        enhancer.OnStartup(configs, state);
        enhancer.OnRecordAction(new LicenseActionContext { ActionType = "api.get" }, state);

        collector.Received(1).Collect();
    }

    [Fact]
    public void OnStartup_ProductionWithMismatchedConfigEnforcementMode_SkipsHardenedCheck()
    {
        IAssemblyHashCollector collector = Substitute.For<IAssemblyHashCollector>();
        CodeIntegrityVerifier verifier = new(collector);
        // Instance configs is Development, startupConfigs passed to OnStartup is Production -> covers line 90 branch
        LicenseConfigs instanceConfigs = new() { EnforcementMode = LicenseEnforcementMode.Development };
        LicenseConfigs startupConfigs = CreateProdConfigs(antiTamper: true, failMode: LicenseFailMode.Soft);
        AntiTamperDetector detector = new(instanceConfigs);

        EnterpriseLicenseGuardEnhancer enhancer = new(instanceConfigs, verifier, detector);
        enhancer.OnStartup(startupConfigs, CreateEnterpriseState());
    }

    [Fact]
    public void OnEnsureValid_FailClosedMatrix_BlocksWhenPolicyMissingInProduction()
    {
        CodeIntegrityVerifier verifier = new(Substitute.For<IAssemblyHashCollector>());
        LicenseConfigs configs = CreateProdConfigs(antiTamper: false);
        AntiTamperDetector detector = new(configs);
        EnterpriseLicenseGuardEnhancer enhancer = new(configs, verifier, detector);

        // Missing policy for protected feature in Production Enterprise -> blocks
        Action act = () => enhancer.OnEnsureValid("api.read", CreateEnterpriseState());
        act.Should().Throw<MException>();

        // Empty feature name -> early return
        enhancer.OnEnsureValid("   ", CreateEnterpriseState());

        // Bypass allowed -> does not throw
        configs.Enterprise.AllowPolicyBypassInProduction = true;
        enhancer.OnEnsureValid("api.read", CreateEnterpriseState());
    }

    [Fact]
    public void OnEnsureValid_WithPolicyEnforcer_EnforcesApiAndDbRateLimitsAndPolicyAntiTampering()
    {
        IMDateTimeService dt = Substitute.For<IMDateTimeService>();
        dt.UtcNow().Returns(new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc));

        LicensePolicy policy = new()
        {
            Enforcement = new PolicyEnforcementRules
            {
                FailMode = LicenseFailMode.Hard,
                EnableAntiTampering = true,
                MaxApiRequestsPerMinute = 1,
                MaxDbOperationsPerMinute = 1
            }
        };
        PolicyEnforcer enforcer = new(policy, dt);

        LicenseConfigs configs = CreateProdConfigs(antiTamper: false);
        configs.AntiTamperingCheckIntervalSeconds = 60;
        CodeIntegrityVerifier verifier = new(Substitute.For<IAssemblyHashCollector>());
        AntiTamperDetector detector = new(configs);

        ISystemExecutionContextAccessor ctxAccessor = Substitute.For<ISystemExecutionContextAccessor>();
        ctxAccessor.Get().Returns(new SystemExecutionContext($"t-interval-{Guid.NewGuid():N}", null, null, "test", null, null, false, null, "test"));

        EnterpriseLicenseGuardEnhancer enhancer = new(configs, verifier, detector, enforcer, ctxAccessor);
        LicenseState state = CreateEnterpriseState();

        // First API call passes (also runs runtime anti-tamper & records timestamp)
        enhancer.OnEnsureValid("api.orders", state);
        // Second API call within interval skips anti-tamper check, hits API rate limit
        Action apiOver = () => enhancer.OnEnsureValid("api.orders", state);
        apiOver.Should().Throw<MException>();

        // First DB call passes
        enhancer.OnEnsureValid("db.insert", state);
        // Second DB call hits DB rate limit
        Action dbOver = () => enhancer.OnEnsureValid("db.insert", state);
        dbOver.Should().Throw<MException>();
    }

    [Fact]
    public void OnEnsureValid_WhenAntiTamperDisabledAndTenantContextUsed_CoversTenantResolutionAndIntervalExpiry()
    {
        LicenseConfigs configs = CreateProdConfigs(antiTamper: true);
        configs.Enterprise.AllowPolicyBypassInProduction = true;
        configs.AntiTamperingCheckIntervalSeconds = 0;

        CodeIntegrityVerifier verifier = new(Substitute.For<IAssemblyHashCollector>());
        AntiTamperDetector detector = new(configs);

        EnterpriseLicenseGuardEnhancer enhancer = new(configs, verifier, detector);
        LicenseState state = CreateEnterpriseState();

        string? prevTenant = TenantContext.CurrentTenantId;
        try
        {
            TenantContext.CurrentTenantId = "ctx-tenant";
            enhancer.OnEnsureValid("other.op", state);

            // Now with interval > 0 and elapsed
            configs.AntiTamperingCheckIntervalSeconds = 1;
            string uniqueTenant = $"exp-tenant-{Guid.NewGuid():N}";
            TenantContext.CurrentTenantId = uniqueTenant;
            enhancer.OnEnsureValid("other.op", state);
            // Second call immediately -> skipped due to interval
            enhancer.OnEnsureValid("other.op", state);

            // Disable anti-tampering -> early return
            configs.EnableAntiTampering = false;
            enhancer.OnEnsureValid("other.op", state);

            // Non-production mode -> early return
            configs.EnforcementMode = LicenseEnforcementMode.Development;
            enhancer.OnEnsureValid("other.op", state);
        }
        finally
        {
            TenantContext.CurrentTenantId = prevTenant;
        }
    }

    [Fact]
    public void OnEnsureValid_WhenTamperingDetected_SoftModeAllowsAndHardModeThrows()
    {
        string? orig = Environment.GetEnvironmentVariable("CORECLR_ENABLE_PROFILING");
        try
        {
            Environment.SetEnvironmentVariable("CORECLR_ENABLE_PROFILING", "1");

            using ActivityListener listener = new()
            {
                ShouldListenTo = s => s.Name == AntiTamperingRuntimeTelemetry.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
            };
            ActivitySource.AddActivityListener(listener);

            CodeIntegrityVerifier verifier = new(Substitute.For<IAssemblyHashCollector>());
            LicenseState state = CreateEnterpriseState();

            // Soft fail mode -> detects tamper, logs telemetry, does NOT throw
            LicenseConfigs softConfigs = CreateProdConfigs(antiTamper: true, failMode: LicenseFailMode.Soft);
            softConfigs.Enterprise.AllowPolicyBypassInProduction = true;
            EnterpriseLicenseGuardEnhancer softEnhancer = new(softConfigs, verifier, new AntiTamperDetector(softConfigs));
            softEnhancer.OnEnsureValid("other.soft", state);

            // Hard fail mode -> detects tamper, throws MInvalidStateException
            LicenseConfigs hardConfigs = CreateProdConfigs(antiTamper: true, failMode: LicenseFailMode.Hard);
            hardConfigs.Enterprise.AllowPolicyBypassInProduction = true;
            EnterpriseLicenseGuardEnhancer hardEnhancer = new(hardConfigs, verifier, new AntiTamperDetector(hardConfigs));
            Action hardAct = () => hardEnhancer.OnEnsureValid("other.hard", state);
            hardAct.Should().Throw<MException>();
        }
        finally
        {
            Environment.SetEnvironmentVariable("CORECLR_ENABLE_PROFILING", orig);
        }
    }

    #endregion

    #region Telemetry, Partition, FingerprintProvider, SecurityProfile

    [Fact]
    public void AntiTamperingTenantPartition_Normalize_HandlesNullWhitespaceAndValue()
    {
        AntiTamperingTenantPartition.Normalize(null).Should().Be(AntiTamperingTenantPartition.HostPartition);
        AntiTamperingTenantPartition.Normalize("   ").Should().Be(AntiTamperingTenantPartition.HostPartition);
        AntiTamperingTenantPartition.Normalize("  tenant-1  ").Should().Be("tenant-1");
    }

    [Fact]
    public void AntiTamperingRuntimeTelemetry_TrackCheck_CoversAllBranches()
    {
        AntiTamperingRuntimeTelemetry.TrackCheck("runtime", "ok", "t1", false, TimeSpan.FromMilliseconds(5));
        AntiTamperingRuntimeTelemetry.TrackCheck("startup", "tamper_detected", null, true, TimeSpan.FromMilliseconds(12));
        AntiTamperingRuntimeTelemetry.TrackCheck("runtime", "error", "t2", false, TimeSpan.FromMilliseconds(3));
    }

    [Fact]
    public void GovernanceTelemetryDescriptor_ExposesExpectedSourcesAndMeters()
    {
        GovernanceTelemetryDescriptor descriptor = new();
        descriptor.ActivitySourceNames.Should().Contain(AntiTamperingRuntimeTelemetry.ActivitySourceName);
        descriptor.ActivitySourceNames.Should().Contain(AuditTrailRuntimeTelemetry.ActivitySourceName);
        descriptor.MeterNames.Should().Contain(AntiTamperingRuntimeTelemetry.ActivitySourceName);
        descriptor.MeterNames.Should().Contain(AuditTrailRuntimeTelemetry.ActivitySourceName);
    }

    [Fact]
    public void FingerprintProvider_GetFingerprint_HandlesConfiguredAndDefaultValues()
    {
        IHostEnvironment env = Substitute.For<IHostEnvironment>();
        env.ApplicationName.Returns("MyApp");
        FingerprintProvider provider1 = new(new LicenseConfigs { ProjectSeed = "SEED", FingerprintSalt = "SALT" }, env);
        string fp1 = provider1.GetFingerprint();
        fp1.Should().HaveLength(64);
        provider1.GetFingerprint().Should().Be(fp1);

        FingerprintProvider provider2 = new(new LicenseConfigs { ProjectSeed = null!, FingerprintSalt = null! }, null);
        string fp2 = provider2.GetFingerprint();
        fp2.Should().HaveLength(64);
        fp2.Should().NotBe(fp1);
    }

    [Fact]
    public void MEnterpriseSecurityProfile_AllMethodsAndBranches_Covered()
    {
        LicenseState ent = CreateEnterpriseState(tier: LicenseTier.Enterprise);
        LicenseState free = CreateEnterpriseState(tier: LicenseTier.Free);

        LicenseConfigs cfg = new()
        {
            EnforcementMode = LicenseEnforcementMode.Production,
            RequireSignedPolicy = false
        };
        cfg.Enterprise.EnableSecureDefaults = true;
        cfg.Enterprise.AllowPolicyBypassInProduction = false;
        cfg.Enterprise.AllowEndpointTrustBypassInProduction = false;
        cfg.Enterprise.RequireCertificatePinningInProduction = true;
        cfg.Enterprise.RequireTrustedEndpointInProduction = true;
        cfg.Enterprise.RequireServerResponseSignatureInProduction = true;
        cfg.Enterprise.TrustedLicenseServerHosts = ["license.muonroi.com", "  alt.muonroi.com  "];
        cfg.Online.EnableCertificatePinning = true;
        cfg.Online.ExpectedCertificateThumbprint = "ABC123";

        // IsSecureDefaultsActive
        MEnterpriseSecurityProfile.IsSecureDefaultsActive(cfg, ent).Should().BeTrue();
        MEnterpriseSecurityProfile.IsSecureDefaultsActive(cfg, free).Should().BeFalse();
        cfg.EnforcementMode = LicenseEnforcementMode.Development;
        MEnterpriseSecurityProfile.IsSecureDefaultsActive(cfg, ent).Should().BeFalse();
        cfg.EnforcementMode = LicenseEnforcementMode.Production;
        cfg.Enterprise.EnableSecureDefaults = false;
        MEnterpriseSecurityProfile.IsSecureDefaultsActive(cfg, ent).Should().BeFalse();
        cfg.Enterprise.EnableSecureDefaults = true;

        // IsSignedPolicyRequired
        MEnterpriseSecurityProfile.IsSignedPolicyRequired(cfg, ent).Should().BeTrue();
        cfg.Enterprise.AllowPolicyBypassInProduction = true;
        MEnterpriseSecurityProfile.IsSignedPolicyRequired(cfg, ent).Should().BeFalse();
        cfg.RequireSignedPolicy = true;
        MEnterpriseSecurityProfile.IsSignedPolicyRequired(cfg, ent).Should().BeTrue();
        cfg.RequireSignedPolicy = false;
        cfg.Enterprise.AllowPolicyBypassInProduction = false;

        // Endpoint trust / pinning / trusted endpoint / response signature
        MEnterpriseSecurityProfile.IsEndpointTrustFailClosed(cfg, ent).Should().BeTrue();
        MEnterpriseSecurityProfile.RequiresCertificatePinning(cfg, ent).Should().BeTrue();
        MEnterpriseSecurityProfile.RequiresTrustedEndpoint(cfg, ent).Should().BeTrue();
        MEnterpriseSecurityProfile.RequiresServerResponseSignature(cfg, ent).Should().BeTrue();

        cfg.Enterprise.AllowEndpointTrustBypassInProduction = true;
        MEnterpriseSecurityProfile.IsEndpointTrustFailClosed(cfg, ent).Should().BeFalse();
        MEnterpriseSecurityProfile.RequiresCertificatePinning(cfg, ent).Should().BeFalse();
        MEnterpriseSecurityProfile.RequiresTrustedEndpoint(cfg, ent).Should().BeFalse();
        MEnterpriseSecurityProfile.RequiresServerResponseSignature(cfg, ent).Should().BeFalse();
        cfg.Enterprise.AllowEndpointTrustBypassInProduction = false;

        cfg.Enterprise.RequireCertificatePinningInProduction = false;
        cfg.Enterprise.RequireTrustedEndpointInProduction = false;
        cfg.Enterprise.RequireServerResponseSignatureInProduction = false;
        MEnterpriseSecurityProfile.RequiresCertificatePinning(cfg, ent).Should().BeFalse();
        MEnterpriseSecurityProfile.RequiresTrustedEndpoint(cfg, ent).Should().BeFalse();
        MEnterpriseSecurityProfile.RequiresServerResponseSignature(cfg, ent).Should().BeFalse();

        // HasPinningMaterial
        MEnterpriseSecurityProfile.HasPinningMaterial(cfg).Should().BeTrue();
        cfg.Online.ExpectedCertificateThumbprint = "";
        cfg.Online.TrustedCertificateThumbprints = ["  ", "DEF456"];
        MEnterpriseSecurityProfile.HasPinningMaterial(cfg).Should().BeTrue();
        cfg.Online.TrustedCertificateThumbprints = ["  "];
        MEnterpriseSecurityProfile.HasPinningMaterial(cfg).Should().BeFalse();
        cfg.Online.TrustedCertificateThumbprints = null!;
        MEnterpriseSecurityProfile.HasPinningMaterial(cfg).Should().BeFalse();
        cfg.Online.EnableCertificatePinning = false;
        MEnterpriseSecurityProfile.HasPinningMaterial(cfg).Should().BeFalse();

        // IsTrustedLicenseServerHost
        MEnterpriseSecurityProfile.IsTrustedLicenseServerHost(cfg, null).Should().BeFalse();
        MEnterpriseSecurityProfile.IsTrustedLicenseServerHost(cfg, "   ").Should().BeFalse();
        MEnterpriseSecurityProfile.IsTrustedLicenseServerHost(cfg, "LICENSE.MUONROI.COM").Should().BeTrue();
        MEnterpriseSecurityProfile.IsTrustedLicenseServerHost(cfg, "alt.muonroi.com").Should().BeTrue();
        MEnterpriseSecurityProfile.IsTrustedLicenseServerHost(cfg, "evil.com").Should().BeFalse();
        cfg.Enterprise.TrustedLicenseServerHosts = [];
        MEnterpriseSecurityProfile.IsTrustedLicenseServerHost(cfg, "license.muonroi.com").Should().BeFalse();
        cfg.Enterprise.TrustedLicenseServerHosts = null!;
        MEnterpriseSecurityProfile.IsTrustedLicenseServerHost(cfg, "license.muonroi.com").Should().BeFalse();
    }

    #endregion

    #region AntiTamperDetector extra branches

    [Fact]
    public void AntiTamperDetector_HardwareBreakpointCheckAndProfilerEnvVars_Covered()
    {
        string? origCor = Environment.GetEnvironmentVariable("COR_ENABLE_PROFILING");
        string? origCoreClr = Environment.GetEnvironmentVariable("CORECLR_ENABLE_PROFILING");
        try
        {
            Environment.SetEnvironmentVariable("COR_ENABLE_PROFILING", "0");
            Environment.SetEnvironmentVariable("CORECLR_ENABLE_PROFILING", "0");

            AntiTamperDetector hwDetector = new(new LicenseConfigs { EnableHardwareBreakpointDetection = true });
            // Exercises CheckHardwareBreakpoints -> CheckHardwareBreakpoints64 on x64 Windows
            _ = hwDetector.DetectTampering();

            Environment.SetEnvironmentVariable("COR_ENABLE_PROFILING", "1");
            hwDetector.DetectTampering().Should().BeTrue();

            Environment.SetEnvironmentVariable("COR_ENABLE_PROFILING", "0");
            Environment.SetEnvironmentVariable("CORECLR_ENABLE_PROFILING", "1");
            hwDetector.DetectTampering().Should().BeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable("COR_ENABLE_PROFILING", origCor);
            Environment.SetEnvironmentVariable("CORECLR_ENABLE_PROFILING", origCoreClr);
        }
    }

    [Fact]
    public void AntiTamperDetector_IsMethodHooked_WithUnpreparedDynamicMethod_CatchesAndReturnsFalse()
    {
        DynamicMethod dm = new("TestDynamic", typeof(void), Type.EmptyTypes);
        // Accessing MethodHandle on an unbaked DynamicMethod throws InvalidOperationException -> hits catch block
        AntiTamperDetector.IsMethodHooked(dm).Should().BeFalse();
    }

    #endregion

    #region PolicyEnforcer extra branches

    [Fact]
    public void PolicyEnforcer_DbRateLimit_FeatureQuota_CounterCleanup_AndProperties_Covered()
    {
        IMDateTimeService dt = Substitute.For<IMDateTimeService>();
        IMLog<PolicyEnforcer> log = Substitute.For<IMLog<PolicyEnforcer>>();

        PolicyEnforcer nullEnforcer = new(null, dt);
        nullEnforcer.CurrentPolicy.Should().BeNull();
        nullEnforcer.IsEnforcementEnabled.Should().BeFalse();
        nullEnforcer.CheckApiRateLimit().Should().BeTrue();
        nullEnforcer.CheckDbRateLimit().Should().BeTrue();
        nullEnforcer.CheckFeatureQuota("any", 999).Should().BeTrue();

        LicensePolicy policy = new()
        {
            Enforcement = new PolicyEnforcementRules
            {
                MaxApiRequestsPerMinute = 0,
                MaxDbOperationsPerMinute = 1
            },
            FeatureQuotas = new Dictionary<string, FeatureQuota>
            {
                ["Limited"] = new FeatureQuota { MaxUsagePerDay = 10 },
                ["Unlimited"] = new FeatureQuota { MaxUsagePerDay = 0 }
            }
        };

        PolicyEnforcer enforcer = new(policy, dt, log);
        enforcer.CurrentPolicy.Should().BeSameAs(policy);
        enforcer.IsEnforcementEnabled.Should().BeTrue();
        enforcer.CheckApiRateLimit().Should().BeTrue();

        // DB rate limit across 7 distinct minutes -> exercises GetCounter > 5 clear branch
        for (int min = 0; min < 7; min++)
        {
            dt.UtcNow().Returns(new DateTime(2026, 6, 1, 10, min, 0, DateTimeKind.Utc));
            enforcer.CheckDbRateLimit().Should().BeTrue();
        }

        // Second call in minute 6 exceeds limit of 1
        enforcer.CheckDbRateLimit().Should().BeFalse();
        log.Received().Warn(Arg.Is<string>(s => s.Contains("DB rate limit exceeded")), Arg.Any<object[]>());

        // Zero DB limit
        policy.Enforcement.MaxDbOperationsPerMinute = 0;
        enforcer.CheckDbRateLimit().Should().BeTrue();

        // Feature quotas: missing, unlimited, under limit, at/over limit with null logger
        enforcer.CheckFeatureQuota("Missing", 50).Should().BeTrue();
        enforcer.CheckFeatureQuota("Unlimited", 500).Should().BeTrue();
        enforcer.CheckFeatureQuota("Limited", 5).Should().BeTrue();

        PolicyEnforcer noLogEnforcer = new(policy, dt, null);
        policy.Enforcement.MaxApiRequestsPerMinute = 1;
        policy.Enforcement.MaxDbOperationsPerMinute = 1;
        noLogEnforcer.CheckApiRateLimit().Should().BeTrue();
        noLogEnforcer.CheckApiRateLimit().Should().BeFalse();
        noLogEnforcer.CheckDbRateLimit().Should().BeTrue();
        noLogEnforcer.CheckDbRateLimit().Should().BeFalse();
        noLogEnforcer.CheckFeatureQuota("Limited", 10).Should().BeFalse();
    }

    #endregion
}
