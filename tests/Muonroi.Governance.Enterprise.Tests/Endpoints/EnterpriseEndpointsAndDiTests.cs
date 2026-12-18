using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Muonroi.Governance.Enterprise.ServerValidation;
using Muonroi.Governance.ServerValidation;

namespace Muonroi.Governance.Enterprise.Tests.Endpoints;

public sealed class EnterpriseEndpointsAndDiTests : IDisposable
{
    private readonly string _tempDir;

    public EnterpriseEndpointsAndDiTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "muonroi-gov-ep-di", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    #region MEnterpriseOperationsEndpointExtensions

    [Fact]
    public void MapMEnterpriseOperationsEndpoints_WhenNullEndpoints_ThrowsMArgumentException()
    {
        IEndpointRouteBuilder endpoints = null!;
        Action act = () => endpoints.MapMEnterpriseOperationsEndpoints();
        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public async Task MapMEnterpriseOperationsEndpoints_AllRoutes_ReturnExpectedResponses()
    {
        IMUpgradeCompatibilityService compatService = Substitute.For<IMUpgradeCompatibilityService>();
        IMEnterpriseSloPresetService sloService = Substitute.For<IMEnterpriseSloPresetService>();

        MUpgradeCompatibilityResult expectedCompat = new() { IsCompatible = true, HasWarnings = false, Issues = [] };
        compatService.Evaluate(Arg.Any<MUpgradeCompatibilityRequest>()).Returns(expectedCompat);
        compatService.EvaluateFromFiles(Arg.Any<MUpgradeCompatibilityFileRequest>()).Returns(expectedCompat);
        sloService.GetPresetNames().Returns(["tier-1", "tier-2"]);
        sloService.GetPreset("tier-1").Returns(new MEnterpriseSloPreset { Name = "tier-1" });
        sloService.GetPreset("missing").Returns(_ => throw new MArgumentException("presetName", "Unknown preset"));

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(compatService);
        builder.Services.AddSingleton(sloService);

        await using WebApplication app = builder.Build();
        app.MapMEnterpriseOperationsEndpoints("/ops");
        await app.StartAsync();

        using HttpClient client = app.GetTestClient();

        HttpResponseMessage checkResp = await client.PostAsJsonAsync("/ops/upgrade/compatibility/check", new MUpgradeCompatibilityRequest());
        checkResp.StatusCode.Should().Be(HttpStatusCode.OK);

        HttpResponseMessage checkFilesResp = await client.PostAsJsonAsync("/ops/upgrade/compatibility/check-files", new MUpgradeCompatibilityFileRequest());
        checkFilesResp.StatusCode.Should().Be(HttpStatusCode.OK);

        HttpResponseMessage presetsResp = await client.GetAsync("/ops/slo/presets");
        presetsResp.StatusCode.Should().Be(HttpStatusCode.OK);
        string[]? names = await presetsResp.Content.ReadFromJsonAsync<string[]>();
        names.Should().BeEquivalentTo(["tier-1", "tier-2"]);

        HttpResponseMessage presetOk = await client.GetAsync("/ops/slo/presets/tier-1");
        presetOk.StatusCode.Should().Be(HttpStatusCode.OK);

        HttpResponseMessage presetBad = await client.GetAsync("/ops/slo/presets/missing");
        presetBad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    #endregion

    #region MControlPlaneEndpointExtensions

    [Fact]
    public void MapMEnterpriseControlPlaneEndpoints_WhenNullEndpoints_ThrowsMArgumentException()
    {
        IEndpointRouteBuilder endpoints = null!;
        Action act = () => endpoints.MapMEnterpriseControlPlaneEndpoints();
        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public async Task MapMEnterpriseControlPlaneEndpoints_AllRoutesAndErrorBranches_Work()
    {
        IMEnterpriseControlPlaneService service = Substitute.For<IMEnterpriseControlPlaneService>();

        MControlPlaneLicenseRecord licRecord = new() { LicenseId = "LIC-1", OrganizationName = "Acme" };
        MIssueLicenseResult issueResult = new() { License = licRecord, Payload = new LicensePayload { LicenseId = "LIC-1" } };
        MControlPlanePolicyBundleRecord bundle = new() { BundleId = "BND-1", LicenseId = "LIC-1", Version = 1 };

        service.IssueLicense(Arg.Is<MIssueLicenseRequest>(r => r.OrganizationName == "Acme")).Returns(issueResult);
        service.IssueLicense(Arg.Is<MIssueLicenseRequest>(r => r.OrganizationName == "BAD_MARG"))
            .Returns(_ => throw new MArgumentException("org", "bad m"));
        service.IssueLicense(Arg.Is<MIssueLicenseRequest>(r => r.OrganizationName == "BAD_ARG"))
            .Returns(_ => throw new ArgumentException("bad arg"));
        service.IssueLicense(Arg.Is<MIssueLicenseRequest>(r => r.OrganizationName == "BAD_RANGE"))
            .Returns(_ => throw new ArgumentOutOfRangeException("org"));
        service.IssueLicense(Arg.Is<MIssueLicenseRequest>(r => r.OrganizationName == "BAD_OP"))
            .Returns(_ => throw new InvalidOperationException("bad op"));

        service.RevokeLicense(Arg.Any<MRevokeLicenseRequest>()).Returns(licRecord);
        service.AssignTenants(Arg.Any<MAssignTenantsRequest>()).Returns(licRecord);
        service.GetLicense("LIC-1").Returns(licRecord);
        service.GetLicense("MISSING").Returns((MControlPlaneLicenseRecord?)null);
        service.CreatePolicyDraft(Arg.Any<MCreatePolicyDraftRequest>()).Returns(bundle);
        service.ApprovePolicyBundle(Arg.Any<MApprovePolicyBundleRequest>()).Returns(bundle);
        service.ActivatePolicyBundle(Arg.Any<MActivatePolicyBundleRequest>()).Returns(bundle);
        service.RollbackPolicyBundle(Arg.Any<MRollbackPolicyBundleRequest>()).Returns(bundle);
        service.GetPolicyBundles("LIC-1").Returns([bundle]);
        service.GetActivePolicyBundle("LIC-1").Returns(bundle);
        service.GetActivePolicyBundle("NONE").Returns((MControlPlanePolicyBundleRecord?)null);
        service.GetAuditTrail(Arg.Any<int>()).Returns([new MControlPlaneAuditRecord { AuditId = "A1" }]);

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(service);

        await using WebApplication app = builder.Build();
        app.MapMEnterpriseControlPlaneEndpoints("/cp");
        await app.StartAsync();

        using HttpClient client = app.GetTestClient();

        (await client.PostAsJsonAsync("/cp/licenses/issue", new MIssueLicenseRequest { OrganizationName = "Acme" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/cp/licenses/issue", new MIssueLicenseRequest { OrganizationName = "BAD_MARG" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/cp/licenses/issue", new MIssueLicenseRequest { OrganizationName = "BAD_ARG" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/cp/licenses/issue", new MIssueLicenseRequest { OrganizationName = "BAD_RANGE" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync("/cp/licenses/issue", new MIssueLicenseRequest { OrganizationName = "BAD_OP" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        (await client.PostAsJsonAsync("/cp/licenses/revoke", new MRevokeLicenseRequest { LicenseId = "LIC-1" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/cp/licenses/tenants/assign", new MAssignTenantsRequest { LicenseId = "LIC-1", TenantIds = ["t1"] }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/cp/licenses/LIC-1")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/cp/licenses/MISSING")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await client.PostAsJsonAsync("/cp/policies/draft", new MCreatePolicyDraftRequest { LicenseId = "LIC-1" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/cp/policies/approve", new MApprovePolicyBundleRequest { BundleId = "BND-1" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/cp/policies/activate", new MActivatePolicyBundleRequest { BundleId = "BND-1" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/cp/policies/rollback", new MRollbackPolicyBundleRequest { LicenseId = "LIC-1", TargetVersion = 1 }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        (await client.GetAsync("/cp/policies/LIC-1")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/cp/policies/LIC-1/active")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/cp/policies/NONE/active")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await client.GetAsync("/cp/audit")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/cp/audit?take=25")).StatusCode.Should().Be(HttpStatusCode.OK);
        service.Received(1).GetAuditTrail(100);
        service.Received(1).GetAuditTrail(25);
    }

    #endregion

    #region MComplianceEndpointExtensions

    [Fact]
    public void MapMComplianceEndpoints_WhenNullEndpoints_ThrowsMArgumentException()
    {
        IEndpointRouteBuilder endpoints = null!;
        Action act = () => endpoints.MapMComplianceEndpoints();
        act.Should().Throw<MArgumentException>();
    }

    [Fact]
    public async Task MapMComplianceEndpoints_AllRoutes_ReturnOk()
    {
        IMComplianceExportService exportService = Substitute.For<IMComplianceExportService>();
        IMComplianceEvidencePackService packService = Substitute.For<IMComplianceEvidencePackService>();

        exportService.ExportAsync(Arg.Any<CancellationToken>())
            .Returns(new MComplianceExportRunResult { IsEnabled = true, ExportedCount = 2 });
        exportService.GetExportRecordsAsync(Arg.Any<MComplianceExportQuery>(), Arg.Any<CancellationToken>())
            .Returns([new MComplianceExportRecord { ExportSequence = 1, TenantId = "t1" }]);
        exportService.VerifyAsync(Arg.Any<MComplianceVerificationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new MComplianceVerificationResult { IsValid = true, CheckedCount = 1 });
        exportService.PruneEvidencePacksAsync(Arg.Any<CancellationToken>()).Returns(3);
        packService.GenerateAsync(Arg.Any<MComplianceEvidencePackRequest>(), Arg.Any<CancellationToken>())
            .Returns(new MComplianceEvidencePackResult
            {
                OutputPath = "pack.json",
                Pack = new MComplianceEvidencePackDocument { PackId = "P1" }
            });

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(exportService);
        builder.Services.AddSingleton(packService);

        await using WebApplication app = builder.Build();
        app.MapMComplianceEndpoints("/comp");
        await app.StartAsync();

        using HttpClient client = app.GetTestClient();

        (await client.PostAsync("/comp/export/run", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/comp/export/records?tenantId=t1&source=AuditTrailChain&maxRecords=5"))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/comp/verify?tenantId=t1&source=ControlPlaneAudit"))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/comp/evidence-packs/generate", new MComplianceEvidencePackRequest { TenantId = "t1" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsync("/comp/retention/prune", null)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    #endregion

    #region MControlPlaneServiceCollectionExtensions

    [Fact]
    public void AddMEnterpriseControlPlane_ValidatesNullsAndResolvesServices()
    {
        IMControlPlaneSigner signer = Substitute.For<IMControlPlaneSigner>();

        Action nullServices = () => ((IServiceCollection)null!).AddMEnterpriseControlPlane("reg.json", signer);
        nullServices.Should().Throw<MArgumentException>();

        Action nullSigner = () => new ServiceCollection().AddMEnterpriseControlPlane("reg.json", null!);
        nullSigner.Should().Throw<MArgumentException>();

        ServiceCollection services = new();
        services.AddSingleton<IMJsonSerializeService, MJsonSerializeService>();
        services.AddSingleton(Substitute.For<IMDateTimeService>());
        string regPath = Path.Combine(_tempDir, "cp-registry.json");
        services.AddMEnterpriseControlPlane(regPath, signer);

        using ServiceProvider provider = services.BuildServiceProvider();
        provider.GetRequiredService<IMControlPlaneStore>().Should().BeOfType<MFileControlPlaneStore>();
        provider.GetRequiredService<IMControlPlaneSigner>().Should().BeSameAs(signer);
        provider.GetRequiredService<IMEnterpriseControlPlaneService>().Should().BeOfType<MEnterpriseControlPlaneService>();
    }

    #endregion

    #region EnterpriseGovernanceServiceExtensions

    [Fact]
    public void AddMEnterpriseGovernance_NullGuards_ThrowMArgumentException()
    {
        IConfiguration config = new ConfigurationBuilder().Build();
        Action nullServices = () => ((IServiceCollection)null!).AddMEnterpriseGovernance(config);
        nullServices.Should().Throw<MArgumentException>();

        Action nullConfig = () => new ServiceCollection().AddMEnterpriseGovernance(null!);
        nullConfig.Should().Throw<MArgumentException>();
    }

    [Fact]
    public void AddMEnterpriseGovernance_WithAllOptionalServicesEnabled_RegistersAndResolvesFactories()
    {
        string chainPath = Path.Combine(_tempDir, "chain.jsonl");
        string section = LicenseConfigs.SectionName;
        Dictionary<string, string?> values = new()
        {
            [$"{section}:Mode"] = "Online",
            [$"{section}:EnableServerValidation"] = "true",
            [$"{section}:FallbackToOnlineActivation"] = "true",
            [$"{section}:Online:Endpoint"] = "https://license.example.com",
            [$"{section}:Online:EnableHeartbeat"] = "true",
            [$"{section}:Compliance:Enabled"] = "true",
            [$"{section}:Compliance:EnableBackgroundExport"] = "true",
            [$"{section}:ChainFilePath"] = chainPath,
            [$"{section}:LicenseFilePath"] = Path.Combine(_tempDir, "license.json"),
            [$"{section}:PolicyFilePath"] = Path.Combine(_tempDir, "policy.json")
        };

        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();

        ServiceCollection services = new();
        services.AddSingleton<IMJsonSerializeService, MJsonSerializeService>();
        services.AddSingleton(Substitute.For<IMDateTimeService>());
        services.AddSingleton(Substitute.For<IHttpClientFactory>());
        IHostEnvironment hostEnv = Substitute.For<IHostEnvironment>();
        hostEnv.ContentRootPath.Returns(_tempDir);
        hostEnv.ApplicationName.Returns("EnterpriseTestApp");
        services.AddSingleton(hostEnv);

        services.AddMEnterpriseGovernance(config);

        using ServiceProvider sp = services.BuildServiceProvider();

        sp.GetRequiredService<PolicyEnforcer>().Should().NotBeNull();
        sp.GetRequiredService<ILicenseGuardEnhancer>().Should().BeOfType<EnterpriseLicenseGuardEnhancer>();
        sp.GetRequiredService<IFingerprintChainStore>().Should().BeOfType<FileFingerprintChainStore>();
        sp.GetRequiredService<IFingerprintSigner>().Should().BeOfType<HmacFingerprintSigner>();
        sp.GetRequiredService<ILicenseFingerprintProvider>().Should().BeOfType<FingerprintProvider>();
        sp.GetRequiredService<TpmAnchor>().Should().NotBeNull();
        sp.GetRequiredService<IFailedChainSubmissionStore>().Should().BeOfType<FileFailedChainSubmissionStore>();
        sp.GetRequiredService<IMComplianceExportService>().Should().BeOfType<MComplianceExportService>();
        sp.GetRequiredService<IMComplianceEvidencePackService>().Should().BeOfType<MComplianceEvidencePackService>();
        sp.GetRequiredService<IMUpgradeCompatibilityService>().Should().BeOfType<MUpgradeCompatibilityService>();
        sp.GetRequiredService<IMEnterpriseSloPresetService>().Should().BeOfType<MEnterpriseSloPresetService>();

        IEnumerable<IHostedService> hosted = sp.GetServices<IHostedService>().ToList();
        hosted.Should().Contain(h => h is LicenseActivationHostedService);
        hosted.Should().Contain(h => h is ChainSubmissionHostedService);
        hosted.Should().Contain(h => h is LicenseHeartbeatService);
        hosted.Should().Contain(h => h is MComplianceExportHostedService);
    }

    [Fact]
    public void AddMEnterpriseGovernance_WhenPolicySignatureInvalid_DisablesPolicyEnforcementAndLogsWarning()
    {
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["License:FallbackToOnlineActivation"] = "true",
                ["License:EnableServerValidation"] = "false",
                ["License:Mode"] = "Offline",
                ["License:Compliance:Enabled"] = "false"
            })
            .Build();

        ServiceCollection services = new();
        services.AddSingleton<IMJsonSerializeService, MJsonSerializeService>();
        services.AddSingleton(Substitute.For<IMDateTimeService>());
        IHostEnvironment hostEnv = Substitute.For<IHostEnvironment>();
        hostEnv.ContentRootPath.Returns(_tempDir);
        services.AddSingleton(hostEnv);
        IMLog<PolicyEnforcer> policyLogger = Substitute.For<IMLog<PolicyEnforcer>>();
        services.AddSingleton(policyLogger);

        services.AddMEnterpriseGovernance(config);

        // Replace IPolicyStore so Load() returns an unsigned/invalid policy -> verifier.Verify returns false
        IPolicyStore policyStore = Substitute.For<IPolicyStore>();
        policyStore.Load().Returns(new LicensePolicy { Signature = "INVALID_SIG" });
        services.AddSingleton(policyStore);

        using ServiceProvider sp = services.BuildServiceProvider();
        PolicyEnforcer enforcer = sp.GetRequiredService<PolicyEnforcer>();

        enforcer.IsEnforcementEnabled.Should().BeFalse();
        enforcer.CurrentPolicy.Should().BeNull();
        policyLogger.Received(1).Warn(Arg.Is<string>(s => s.Contains("signature verification failed")));
    }

    [Fact]
    public void AddMEnterpriseGovernance_WithMinimalConfig_DoesNotRegisterOptionalHostedServices()
    {
        IConfiguration config = new ConfigurationBuilder().Build();
        ServiceCollection services = new();
        services.AddSingleton<IMJsonSerializeService, MJsonSerializeService>();
        services.AddSingleton(Substitute.For<IMDateTimeService>());
        services.AddSingleton(Substitute.For<IHttpClientFactory>());
        IHostEnvironment hostEnv = Substitute.For<IHostEnvironment>();
        hostEnv.ContentRootPath.Returns(_tempDir);
        services.AddSingleton(hostEnv);
        services.AddMEnterpriseGovernance(config);

        using ServiceProvider sp = services.BuildServiceProvider();
        List<IHostedService> hosted = sp.GetServices<IHostedService>().ToList();
        hosted.Should().Contain(h => h is LicenseActivationHostedService);
        hosted.Should().NotContain(h => h is LicenseHeartbeatService);
        hosted.Should().NotContain(h => h is MComplianceExportHostedService);
    }
    #endregion
}
