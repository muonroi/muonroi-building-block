namespace Muonroi.Governance.Enterprise.Tests.ControlPlane;

public sealed class EnterpriseControlPlaneServiceExpandedTests : IDisposable
{
    private readonly string _tempDir;
    private readonly MRsaControlPlaneSigner _signer;
    private readonly MFileControlPlaneStore _store;
    private readonly IMDateTimeService _dateTime;
    private readonly MEnterpriseControlPlaneService _service;

    public EnterpriseControlPlaneServiceExpandedTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "muonroi-cp-exp", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _signer = MRsaControlPlaneSigner.CreateEphemeral("cp-test-key");
        _store = new MFileControlPlaneStore(Path.Combine(_tempDir, "registry.json"), new MJsonSerializeService());
        _dateTime = Substitute.For<IMDateTimeService>();
        _dateTime.UtcNow().Returns(new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc));
        _service = new MEnterpriseControlPlaneService(_store, _signer, _dateTime, new MJsonSerializeService());
    }

    public void Dispose()
    {
        _signer.Dispose();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void Ctor_AndMethodGuards_ThrowOnNullOrInvalidInputs()
    {
        Action nullStore = () => _ = new MEnterpriseControlPlaneService(null!, _signer, _dateTime, new MJsonSerializeService());
        nullStore.Should().Throw<MArgumentException>();

        Action nullSigner = () => _ = new MEnterpriseControlPlaneService(_store, null!, _dateTime, new MJsonSerializeService());
        nullSigner.Should().Throw<MArgumentException>();

        Action nullIssue = () => _service.IssueLicense(null!);
        nullIssue.Should().Throw<MArgumentException>();
        Action blankOrg = () => _service.IssueLicense(new MIssueLicenseRequest { OrganizationName = "  " });
        blankOrg.Should().Throw<MException>();

        Action nullRevoke = () => _service.RevokeLicense(null!);
        nullRevoke.Should().Throw<MArgumentException>();
        Action blankRevoke = () => _service.RevokeLicense(new MRevokeLicenseRequest { LicenseId = "" });
        blankRevoke.Should().Throw<MException>();
        Action missingRevoke = () => _service.RevokeLicense(new MRevokeLicenseRequest { LicenseId = "NO-SUCH" });
        missingRevoke.Should().Throw<MException>();

        Action nullAssign = () => _service.AssignTenants(null!);
        nullAssign.Should().Throw<MArgumentException>();
        Action blankAssign = () => _service.AssignTenants(new MAssignTenantsRequest { LicenseId = "" });
        blankAssign.Should().Throw<MException>();
        Action missingAssign = () => _service.AssignTenants(new MAssignTenantsRequest { LicenseId = "NO-SUCH" });
        missingAssign.Should().Throw<MException>();

        Action nullDraft = () => _service.CreatePolicyDraft(null!);
        nullDraft.Should().Throw<MArgumentException>();
        Action blankDraft = () => _service.CreatePolicyDraft(new MCreatePolicyDraftRequest { LicenseId = "" });
        blankDraft.Should().Throw<MException>();
        Action missingDraft = () => _service.CreatePolicyDraft(new MCreatePolicyDraftRequest { LicenseId = "NO-SUCH" });
        missingDraft.Should().Throw<MException>();

        Action nullApprove = () => _service.ApprovePolicyBundle(null!);
        nullApprove.Should().Throw<MArgumentException>();
        Action blankApprove = () => _service.ApprovePolicyBundle(new MApprovePolicyBundleRequest { BundleId = "" });
        blankApprove.Should().Throw<MException>();
        Action missingApprove = () => _service.ApprovePolicyBundle(new MApprovePolicyBundleRequest { BundleId = "NO-SUCH" });
        missingApprove.Should().Throw<MException>();

        Action nullActivate = () => _service.ActivatePolicyBundle(null!);
        nullActivate.Should().Throw<MArgumentException>();
        Action blankActivate = () => _service.ActivatePolicyBundle(new MActivatePolicyBundleRequest { BundleId = "" });
        blankActivate.Should().Throw<MException>();
        Action missingActivate = () => _service.ActivatePolicyBundle(new MActivatePolicyBundleRequest { BundleId = "NO-SUCH" });
        missingActivate.Should().Throw<MException>();

        Action nullRollback = () => _service.RollbackPolicyBundle(null!);
        nullRollback.Should().Throw<MArgumentException>();
        Action blankRollback = () => _service.RollbackPolicyBundle(new MRollbackPolicyBundleRequest { LicenseId = "", TargetVersion = 1 });
        blankRollback.Should().Throw<MException>();
        Action zeroVersion = () => _service.RollbackPolicyBundle(new MRollbackPolicyBundleRequest { LicenseId = "LIC", TargetVersion = 0 });
        zeroVersion.Should().Throw<MException>();
        Action missingLicRollback = () => _service.RollbackPolicyBundle(new MRollbackPolicyBundleRequest { LicenseId = "NO-SUCH", TargetVersion = 1 });
        missingLicRollback.Should().Throw<MException>();
    }

    [Fact]
    public void IssueRevokeAssignAndQuery_CoversAllTiersAndEdgeCases()
    {
        // All 3 tiers with default entitlements & null/whitespace actors/tenants
        MIssueLicenseResult freeLic = _service.IssueLicense(new MIssueLicenseRequest
        {
            OrganizationName = "  FreeOrg  ",
            Tier = LicenseTier.Free,
            TenantAssignments = null,
            AllowedFeatures = null,
            RequestedBy = null
        });
        freeLic.License.LicenseKey.Should().StartWith("FREE-");
        freeLic.License.IssuedBy.Should().Be("control-plane");

        MIssueLicenseResult licensedLic = _service.IssueLicense(new MIssueLicenseRequest
        {
            OrganizationName = "LicOrg",
            Tier = LicenseTier.Licensed,
            TenantAssignments = ["t2", " ", "t1", "T1"],
            ProjectId = " proj-1 ",
            Fingerprint = " fp ",
            HardwareId = " hw ",
            ServerNonce = " sn ",
            RequestedBy = " admin "
        });
        licensedLic.License.LicenseKey.Should().StartWith("LIC-");
        licensedLic.License.TenantAssignments.Should().Equal("t1", "t2");

        MIssueLicenseResult entLic = _service.IssueLicense(new MIssueLicenseRequest
        {
            OrganizationName = "EntOrg",
            Tier = LicenseTier.Enterprise,
            AllowedFeatures = ["feat.a", "FEAT.A", " "],
            NotBefore = DateTimeOffset.UtcNow.AddDays(-1),
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(30)
        });
        entLic.License.LicenseKey.Should().StartWith("ENT-");
        entLic.License.AllowedFeatures.Should().Equal("feat.a");

        // AssignTenants including when Payload is null in store
        MControlPlaneLicenseRecord updated = _service.AssignTenants(new MAssignTenantsRequest
        {
            LicenseId = entLic.License.LicenseId,
            TenantIds = ["t-new"],
            RequestedBy = "ops"
        });
        updated.TenantAssignments.Should().Equal("t-new");
        updated.Payload.TenantId.Should().Be("t-new");

        // Revoke once with default reason, revoke again (idempotent branch)
        MControlPlaneLicenseRecord rev1 = _service.RevokeLicense(new MRevokeLicenseRequest
        {
            LicenseId = freeLic.License.LicenseId,
            Reason = null
        });
        rev1.Status.Should().Be(MManagedLicenseStatus.Revoked);
        rev1.RevokedReason.Should().Contain("control-plane operator");
        int revBefore = rev1.Revision;

        MControlPlaneLicenseRecord rev2 = _service.RevokeLicense(new MRevokeLicenseRequest
        {
            LicenseId = freeLic.License.LicenseId,
            Reason = "second attempt"
        });
        rev2.Revision.Should().Be(revBefore);

        // Creating draft on revoked license throws
        Action draftRevoked = () => _service.CreatePolicyDraft(new MCreatePolicyDraftRequest
        {
            LicenseId = freeLic.License.LicenseId
        });
        draftRevoked.Should().Throw<MException>();

        // Queries with blank and valid ids
        _service.GetLicense("").Should().BeNull();
        _service.GetLicense(entLic.License.LicenseId).Should().NotBeNull();
        _service.GetPolicyBundles("  ").Should().BeEmpty();
        _service.GetActivePolicyBundle("  ").Should().BeNull();
        _service.GetAuditTrail(0).Should().NotBeEmpty();
        _service.GetAuditTrail(2).Should().HaveCount(2);
    }

    [Fact]
    public void PolicyBundleLifecycleAndRollbackEdgeCases_Covered()
    {
        MIssueLicenseResult lic = _service.IssueLicense(new MIssueLicenseRequest
        {
            OrganizationName = "PolicyOrg",
            Tier = LicenseTier.Enterprise
        });
        string licId = lic.License.LicenseId;

        // Rollback when no active bundle exists throws
        Action noActiveRollback = () => _service.RollbackPolicyBundle(new MRollbackPolicyBundleRequest
        {
            LicenseId = licId,
            TargetVersion = 1
        });
        noActiveRollback.Should().Throw<MException>();

        // Create v1 with whitespace & valid feature quotas
        MControlPlanePolicyBundleRecord v1 = _service.CreatePolicyDraft(new MCreatePolicyDraftRequest
        {
            LicenseId = licId,
            Enforcement = new PolicyEnforcementRules { MaxApiRequestsPerMinute = 100 },
            FeatureQuotas = new Dictionary<string, FeatureQuota>
            {
                ["   "] = new FeatureQuota { MaxUsagePerDay = 1 },
                ["  ai.chat  "] = new FeatureQuota { MaxUsagePerDay = 50, MaxConcurrentUsage = 5 }
            }
        });

        // Cannot activate Draft directly
        Action activateDraft = () => _service.ActivatePolicyBundle(new MActivatePolicyBundleRequest { BundleId = v1.BundleId });
        activateDraft.Should().Throw<MException>();

        // Approve v1, approving again throws
        _service.ApprovePolicyBundle(new MApprovePolicyBundleRequest { BundleId = v1.BundleId });
        Action approveAgain = () => _service.ApprovePolicyBundle(new MApprovePolicyBundleRequest { BundleId = v1.BundleId });
        approveAgain.Should().Throw<MException>();

        // Clear signature in store before activating to cover re-sign branch in ActivatePolicyBundle
        MControlPlaneRegistry reg = _store.Load();
        reg.PolicyBundles.First(b => b.BundleId == v1.BundleId).Policy.Signature = "";
        _store.Save(reg);

        MControlPlanePolicyBundleRecord v1Active = _service.ActivatePolicyBundle(new MActivatePolicyBundleRequest { BundleId = v1.BundleId });
        v1Active.Status.Should().Be(MPolicyBundleStatus.Activated);
        v1Active.Policy.Signature.Should().NotBeNullOrWhiteSpace();

        // Re-activating already active bundle succeeds
        _service.ActivatePolicyBundle(new MActivatePolicyBundleRequest { BundleId = v1.BundleId }).Status.Should().Be(MPolicyBundleStatus.Activated);

        // Rolling back to current active version returns currentActive early
        MControlPlanePolicyBundleRecord sameRollback = _service.RollbackPolicyBundle(new MRollbackPolicyBundleRequest
        {
            LicenseId = licId,
            TargetVersion = 1
        });
        sameRollback.BundleId.Should().Be(v1.BundleId);

        // Rolling back to nonexistent version throws
        Action missingVer = () => _service.RollbackPolicyBundle(new MRollbackPolicyBundleRequest
        {
            LicenseId = licId,
            TargetVersion = 99
        });
        missingVer.Should().Throw<MException>();

        // Create v2 draft (null FeatureQuotas branch) -> cannot rollback to draft
        MControlPlanePolicyBundleRecord v2Draft = _service.CreatePolicyDraft(new MCreatePolicyDraftRequest
        {
            LicenseId = licId,
            FeatureQuotas = null!
        });
        Action rollbackToDraft = () => _service.RollbackPolicyBundle(new MRollbackPolicyBundleRequest
        {
            LicenseId = licId,
            TargetVersion = 2
        });
        rollbackToDraft.Should().Throw<MException>();

        // Approve & activate v2 (supersedes v1)
        _service.ApprovePolicyBundle(new MApprovePolicyBundleRequest { BundleId = v2Draft.BundleId });
        _service.ActivatePolicyBundle(new MActivatePolicyBundleRequest { BundleId = v2Draft.BundleId });

        // Clear v1 signature in store to hit re-sign branch in RollbackPolicyBundle
        reg = _store.Load();
        reg.PolicyBundles.First(b => b.BundleId == v1.BundleId).Policy.Signature = "";
        _store.Save(reg);

        MControlPlanePolicyBundleRecord rolledBackToV1 = _service.RollbackPolicyBundle(new MRollbackPolicyBundleRequest
        {
            LicenseId = licId,
            TargetVersion = 1,
            Reason = null
        });
        rolledBackToV1.Version.Should().Be(1);
        rolledBackToV1.Policy.Signature.Should().NotBeNullOrWhiteSpace();

        // Verify signature methods (null, empty signature, valid, invalid)
        _service.VerifyLicenseSignature(null!).Should().BeFalse();
        _service.VerifyLicenseSignature(new LicensePayload { Signature = "" }).Should().BeFalse();
        _service.VerifyLicenseSignature(lic.Payload).Should().BeTrue();

        _service.VerifyPolicyBundleSignature(null!).Should().BeFalse();
        _service.VerifyPolicyBundleSignature(new MControlPlanePolicyBundleRecord { Policy = null! }).Should().BeFalse();
        _service.VerifyPolicyBundleSignature(new MControlPlanePolicyBundleRecord { Policy = new LicensePolicy { Signature = "" } }).Should().BeFalse();
        _service.VerifyPolicyBundleSignature(rolledBackToV1).Should().BeTrue();

        _service.VerifyAuditRecordSignature(null!).Should().BeFalse();
        _service.VerifyAuditRecordSignature(new MControlPlaneAuditRecord { Signature = "" }).Should().BeFalse();
        MControlPlaneAuditRecord audit = _service.GetAuditTrail(1).Single();
        _service.VerifyAuditRecordSignature(audit).Should().BeTrue();
    }
}
