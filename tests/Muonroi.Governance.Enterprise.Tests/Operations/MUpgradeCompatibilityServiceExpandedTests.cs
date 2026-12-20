namespace Muonroi.Governance.Enterprise.Tests.Operations;

public sealed class MUpgradeCompatibilityServiceExpandedTests : IDisposable
{
    private readonly string _tempDir;

    public MUpgradeCompatibilityServiceExpandedTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "muonroi-upgrade-compat", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void Evaluate_NullRequests_ThrowMArgumentException()
    {
        MUpgradeCompatibilityService svc = new();
        Action act1 = () => svc.Evaluate(null!);
        act1.Should().Throw<MArgumentException>();

        Action act2 = () => svc.EvaluateFromFiles(null!);
        act2.Should().Throw<MArgumentException>();
    }

    [Theory]
    [InlineData(null, "1.0.0", true, false, null)]
    [InlineData("1.0.0", "", true, false, null)]
    [InlineData("not-a-ver", "1.0.0", true, true, "UPGRADE.VERSION.INVALID_FORMAT")]
    [InlineData("1.0.0", "1", true, true, "UPGRADE.VERSION.INVALID_FORMAT")]
    [InlineData("1.2.3.4", "2.0.0", true, true, "UPGRADE.VERSION.INVALID_FORMAT")]
    [InlineData("a.2.0", "2.0.0", true, true, "UPGRADE.VERSION.INVALID_FORMAT")]
    [InlineData("1.b.0", "2.0.0", true, true, "UPGRADE.VERSION.INVALID_FORMAT")]
    [InlineData("1.2.x", "2.0.0", true, true, "UPGRADE.VERSION.INVALID_FORMAT")]
    [InlineData("2.1.0", "2.0.9", false, false, "UPGRADE.VERSION.DOWNGRADE")]
    [InlineData("v1.2.0-alpha+001", "v2.0.0-rc1+002", true, true, "UPGRADE.VERSION.MAJOR_JUMP")]
    [InlineData("1.2", "1.3.1", true, false, null)]
    public void Evaluate_PackageVersions_CoversAllSemVerBranches(
        string? baseline,
        string? target,
        bool expectedCompatible,
        bool expectedWarnings,
        string? expectedCode)
    {
        MUpgradeCompatibilityService svc = new();
        MUpgradeCompatibilityResult res = svc.Evaluate(new MUpgradeCompatibilityRequest
        {
            BaselinePackageVersion = baseline,
            TargetPackageVersion = target
        });

        res.IsCompatible.Should().Be(expectedCompatible);
        res.HasWarnings.Should().Be(expectedWarnings);
        if (expectedCode is not null)
        {
            res.Issues.Should().Contain(i => i.Code == expectedCode);
        }
        else
        {
            res.Issues.Should().BeEmpty();
        }
    }

    [Fact]
    public void Evaluate_TreatWarningsAsBlocking_TurnsMajorJumpIntoIncompatible()
    {
        MUpgradeCompatibilityService svc = new();
        MUpgradeCompatibilityResult res = svc.Evaluate(new MUpgradeCompatibilityRequest
        {
            BaselinePackageVersion = "1.0.0",
            TargetPackageVersion = "2.0.0",
            TreatWarningsAsBlocking = true
        });

        res.HasWarnings.Should().BeTrue();
        res.IsCompatible.Should().BeFalse();
    }

    [Fact]
    public void Evaluate_LicenseTransitions_CoversAllBranches()
    {
        MUpgradeCompatibilityService svc = new();

        // Missing target license -> Blocking
        MUpgradeCompatibilityResult missingTarget = svc.Evaluate(new MUpgradeCompatibilityRequest
        {
            BaselineLicense = new LicensePayload { LicenseId = "B" },
            TargetLicense = null
        });
        missingTarget.IsCompatible.Should().BeFalse();
        missingTarget.Issues.Should().ContainSingle(i => i.Code == "UPGRADE.LICENSE.MISSING_TARGET");

        // Null baseline, non-null target -> ok
        MUpgradeCompatibilityResult newLicense = svc.Evaluate(new MUpgradeCompatibilityRequest
        {
            BaselineLicense = null,
            TargetLicense = new LicensePayload { LicenseId = "T" }
        });
        newLicense.IsCompatible.Should().BeTrue();
        newLicense.Issues.Should().BeEmpty();

        // Feature removed, tenant changed (to null and to different), expiry reduced
        DateTimeOffset expBase = DateTimeOffset.UtcNow.AddDays(60);
        MUpgradeCompatibilityResult degraded = svc.Evaluate(new MUpgradeCompatibilityRequest
        {
            BaselineLicense = new LicensePayload
            {
                AllowedFeatures = ["feat.a", "feat.b", "  "],
                TenantId = "tenant-1",
                ExpiresAt = expBase
            },
            TargetLicense = new LicensePayload
            {
                AllowedFeatures = ["feat.a"],
                TenantId = null,
                ExpiresAt = expBase.AddDays(-10)
            }
        });
        degraded.IsCompatible.Should().BeFalse();
        degraded.Issues.Should().Contain(i => i.Code == "UPGRADE.LICENSE.FEATURE_REMOVED");
        degraded.Issues.Should().Contain(i => i.Code == "UPGRADE.LICENSE.TENANT_CHANGED" && i.Message.Contains("<null>"));
        degraded.Issues.Should().Contain(i => i.Code == "UPGRADE.LICENSE.EXPIRY_REDUCED");

        // Wildcard feature in target + same tenant + longer expiry + empty baseline features
        MUpgradeCompatibilityResult wildcard = svc.Evaluate(new MUpgradeCompatibilityRequest
        {
            BaselineLicense = new LicensePayload
            {
                AllowedFeatures = ["feat.a"],
                TenantId = "tenant-1",
                ExpiresAt = expBase
            },
            TargetLicense = new LicensePayload
            {
                AllowedFeatures = ["*"],
                TenantId = "TENANT-1",
                ExpiresAt = expBase.AddDays(30)
            }
        });
        wildcard.IsCompatible.Should().BeTrue();
        wildcard.Issues.Should().BeEmpty();

        // Null/empty feature arrays
        MUpgradeCompatibilityResult emptyFeats = svc.Evaluate(new MUpgradeCompatibilityRequest
        {
            BaselineLicense = new LicensePayload { AllowedFeatures = null! },
            TargetLicense = new LicensePayload { AllowedFeatures = [] }
        });
        emptyFeats.IsCompatible.Should().BeTrue();
    }

    [Fact]
    public void Evaluate_PolicyTransitions_CoversAllBranches()
    {
        MUpgradeCompatibilityService svc = new();

        // Baseline present, target null
        MUpgradeCompatibilityResult missingTarget = svc.Evaluate(new MUpgradeCompatibilityRequest
        {
            BaselinePolicy = new LicensePolicy(),
            TargetPolicy = null
        });
        missingTarget.IsCompatible.Should().BeFalse();
        missingTarget.Issues.Should().ContainSingle(i => i.Code == "UPGRADE.POLICY.MISSING_TARGET");

        // Baseline null, target present
        svc.Evaluate(new MUpgradeCompatibilityRequest
        {
            BaselinePolicy = null,
            TargetPolicy = new LicensePolicy()
        }).IsCompatible.Should().BeTrue();

        // All relaxations, rate reductions, quota removal, usage & concurrency reductions
        LicensePolicy basePolicy = new()
        {
            Enforcement = new PolicyEnforcementRules
            {
                FailMode = LicenseFailMode.Hard,
                EnforceOnDatabase = true,
                EnableAntiTampering = true,
                MaxApiRequestsPerMinute = 100,
                MaxDbOperationsPerMinute = 200
            },
            FeatureQuotas = new Dictionary<string, FeatureQuota>(StringComparer.OrdinalIgnoreCase)
            {
                ["   "] = new FeatureQuota { MaxUsagePerDay = 10 },
                ["removed-feat"] = new FeatureQuota { MaxUsagePerDay = 50 },
                ["reduced-feat"] = new FeatureQuota { MaxUsagePerDay = 100, MaxConcurrentUsage = 20 },
                ["same-feat"] = new FeatureQuota { MaxUsagePerDay = 10, MaxConcurrentUsage = 5 }
            }
        };

        LicensePolicy targetPolicy = new()
        {
            Enforcement = new PolicyEnforcementRules
            {
                FailMode = LicenseFailMode.Soft,
                EnforceOnDatabase = false,
                EnableAntiTampering = false,
                MaxApiRequestsPerMinute = 50,
                MaxDbOperationsPerMinute = 100
            },
            FeatureQuotas = new Dictionary<string, FeatureQuota>(StringComparer.OrdinalIgnoreCase)
            {
                ["reduced-feat"] = new FeatureQuota { MaxUsagePerDay = 50, MaxConcurrentUsage = 10 },
                ["same-feat"] = new FeatureQuota { MaxUsagePerDay = 20, MaxConcurrentUsage = 10 }
            }
        };

        MUpgradeCompatibilityResult res = svc.Evaluate(new MUpgradeCompatibilityRequest
        {
            BaselinePolicy = basePolicy,
            TargetPolicy = targetPolicy
        });

        res.IsCompatible.Should().BeFalse();
        res.HasWarnings.Should().BeTrue();
        string[] codes = [.. res.Issues.Select(i => i.Code)];
        codes.Should().Contain("UPGRADE.POLICY.FAILMODE_RELAXED");
        codes.Should().Contain("UPGRADE.POLICY.DB_ENFORCEMENT_RELAXED");
        codes.Should().Contain("UPGRADE.POLICY.ANTITAMPER_RELAXED");
        codes.Should().Contain("UPGRADE.POLICY.API_RATE_REDUCED");
        codes.Should().Contain("UPGRADE.POLICY.DB_RATE_REDUCED");
        codes.Should().Contain("UPGRADE.POLICY.QUOTA_REMOVED");
        codes.Should().Contain("UPGRADE.POLICY.QUOTA_USAGE_REDUCED");
        codes.Should().Contain("UPGRADE.POLICY.QUOTA_CONCURRENCY_REDUCED");
    }

    [Fact]
    public void Evaluate_ConfigTransitions_CoversAllBranches()
    {
        MUpgradeCompatibilityService svc = new();

        // Missing target config
        MUpgradeCompatibilityResult missingTarget = svc.Evaluate(new MUpgradeCompatibilityRequest
        {
            BaselineConfig = new MUpgradeLicenseConfigSnapshot(),
            TargetConfig = null
        });
        missingTarget.IsCompatible.Should().BeFalse();
        missingTarget.Issues.Should().ContainSingle(i => i.Code == "UPGRADE.CONFIG.MISSING_TARGET");

        // Null baseline, non-null target
        svc.Evaluate(new MUpgradeCompatibilityRequest
        {
            BaselineConfig = null,
            TargetConfig = new MUpgradeLicenseConfigSnapshot()
        }).IsCompatible.Should().BeTrue();

        // All config regressions
        MUpgradeCompatibilityResult regressed = svc.Evaluate(new MUpgradeCompatibilityRequest
        {
            BaselineConfig = new MUpgradeLicenseConfigSnapshot
            {
                Mode = "Online",
                RequireSignedPolicy = true,
                EnableChain = true,
                ComplianceEnabled = true,
                EnterpriseSecureDefaultsEnabled = true,
                EnableServerValidation = true,
                EnforceOnDatabase = true,
                EnforceOnMiddleware = true,
                EnableAntiTampering = true
            },
            TargetConfig = new MUpgradeLicenseConfigSnapshot
            {
                Mode = "Offline",
                RequireSignedPolicy = false,
                EnableChain = false,
                ComplianceEnabled = false,
                EnterpriseSecureDefaultsEnabled = false,
                EnableServerValidation = false,
                EnforceOnDatabase = false,
                EnforceOnMiddleware = false,
                EnableAntiTampering = false
            }
        });

        regressed.IsCompatible.Should().BeFalse();
        string[] codes = [.. regressed.Issues.Select(i => i.Code)];
        codes.Should().Contain("UPGRADE.CONFIG.SIGNED_POLICY_DISABLED");
        codes.Should().Contain("UPGRADE.CONFIG.CHAIN_DISABLED");
        codes.Should().Contain("UPGRADE.CONFIG.COMPLIANCE_DISABLED");
        codes.Should().Contain("UPGRADE.CONFIG.ENTERPRISE_DEFAULTS_DISABLED");
        codes.Should().Contain("UPGRADE.CONFIG.SERVER_VALIDATION_DISABLED");
        codes.Should().Contain("UPGRADE.CONFIG.DB_ENFORCEMENT_DISABLED");
        codes.Should().Contain("UPGRADE.CONFIG.MODE_ONLINE_TO_OFFLINE");
    }

    [Fact]
    public void EvaluateFromFiles_CoversValidMissingCorruptAndAppsettingsEdgeCases()
    {
        IMLog<MUpgradeCompatibilityService> logger = Substitute.For<IMLog<MUpgradeCompatibilityService>>();
        MUpgradeCompatibilityService svc = new(logger);

        string baseLicPath = Path.Combine(_tempDir, "base-lic.json");
        string targetLicPath = Path.Combine(_tempDir, "target-lic.json");
        string corruptPolicyPath = Path.Combine(_tempDir, "corrupt-policy.json");
        string baseAppPath = Path.Combine(_tempDir, "base-app.json");
        string targetAppPath = Path.Combine(_tempDir, "target-app.json");
        string noSectionAppPath = Path.Combine(_tempDir, "nosection-app.json");
        string nullSectionAppPath = Path.Combine(_tempDir, "nullsection-app.json");
        string corruptAppPath = Path.Combine(_tempDir, "corrupt-app.json");

        File.WriteAllText(baseLicPath, JsonSerializer.Serialize(new LicensePayload { AllowedFeatures = ["f1"] }));
        File.WriteAllText(targetLicPath, JsonSerializer.Serialize(new LicensePayload { AllowedFeatures = ["f1"] }));
        File.WriteAllText(corruptPolicyPath, "{ invalid json");
        File.WriteAllText(baseAppPath, """
        {
          "LicenseConfigs": {
            "Mode": 1,
            "RequireSignedPolicy": true,
            "EnableChain": true,
            "EnforceOnDatabase": true,
            "EnforceOnMiddleware": true,
            "EnableServerValidation": true,
            "EnableAntiTampering": true,
            "Compliance": { "Enabled": true },
            "Enterprise": { "EnableSecureDefaults": true }
          }
        }
        """);
        File.WriteAllText(targetAppPath, """
        {
          "LicenseConfigs": {
            "Mode": 0,
            "RequireSignedPolicy": false,
            "EnableChain": false
          }
        }
        """);
        File.WriteAllText(noSectionAppPath, """{ "Other": {} }""");
        File.WriteAllText(nullSectionAppPath, """{ "LicenseConfigs": null }""");
        File.WriteAllText(corruptAppPath, "not-json");

        MUpgradeCompatibilityResult res = svc.EvaluateFromFiles(new MUpgradeCompatibilityFileRequest
        {
            BaselinePackageVersion = "1.0.0",
            TargetPackageVersion = "1.1.0",
            BaselineLicensePath = baseLicPath,
            TargetLicensePath = targetLicPath,
            BaselinePolicyPath = Path.Combine(_tempDir, "does-not-exist.json"),
            TargetPolicyPath = corruptPolicyPath,
            BaselineAppsettingsPath = baseAppPath,
            TargetAppsettingsPath = targetAppPath
        });

        res.IsCompatible.Should().BeFalse();
        res.Issues.Should().Contain(i => i.Code == "UPGRADE.CONFIG.SIGNED_POLICY_DISABLED");
        logger.Received().Warn(Arg.Any<string>(), Arg.Any<object[]>());
        logger.Received().Error(Arg.Any<Exception>(), Arg.Any<string>(), Arg.Any<object[]>());

        // Edge appsettings cases: missing file, no section, null section, corrupt JSON
        svc.EvaluateFromFiles(new MUpgradeCompatibilityFileRequest
        {
            BaselineAppsettingsPath = Path.Combine(_tempDir, "missing-app.json"),
            TargetAppsettingsPath = noSectionAppPath
        }).IsCompatible.Should().BeTrue();

        svc.EvaluateFromFiles(new MUpgradeCompatibilityFileRequest
        {
            BaselineAppsettingsPath = nullSectionAppPath,
            TargetAppsettingsPath = corruptAppPath
        }).IsCompatible.Should().BeTrue();
    }
}
