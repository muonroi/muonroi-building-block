namespace Muonroi.Governance.Tests;

[Collection("NonParallel")]
public class LicenseGuardTests
{
    private static LicenseGuard CreateGuard(
        LicenseConfigs? configs = null,
        LicenseState? state = null,
        IFingerprintChainStore? chainStore = null,
        IFingerprintSigner? signer = null,
        LicenseRuntimeStatus? runtimeStatus = null)
    {
        configs ??= new LicenseConfigs { FailMode = LicenseFailMode.Hard };
        state ??= LicenseState.CreateFree();
        chainStore ??= new NoopFingerprintChainStore();
        signer ??= new NoopFingerprintSigner();
        runtimeStatus ??= new LicenseRuntimeStatus();

        return new LicenseGuard(configs, state, chainStore, signer, runtimeStatus);
    }

    [Fact]
    public void Tier_Returns_Free_For_Free_License()
    {
        LicenseGuard guard = CreateGuard();

        guard.Tier.Should().Be(LicenseTier.Free);
    }

    [Fact]
    public void IsFreeMode_Returns_True_For_Free_License()
    {
        LicenseGuard guard = CreateGuard();

        guard.IsFreeMode.Should().BeTrue();
    }

    [Fact]
    public void HasFeature_Returns_True_For_Free_Tier_Features()
    {
        LicenseGuard guard = CreateGuard();

        guard.HasFeature("db.query").Should().BeTrue();
        guard.HasFeature("http.request").Should().BeTrue();
    }

    [Fact]
    public void HasFeature_Returns_False_For_Premium_Features_On_Free_Tier()
    {
        LicenseGuard guard = CreateGuard();

        guard.HasFeature("rule-engine").Should().BeFalse();
        guard.HasFeature("multi-tenant").Should().BeFalse();
    }

    [Fact]
    public void EnsureFeature_Throws_For_Unavailable_Feature()
    {
        LicenseGuard guard = CreateGuard();

        Action act = () => guard.EnsureFeature("rule-engine");

        act.Should().Throw<MInternalException>()
            .WithMessage("*rule-engine*not available*");
    }

    [Fact]
    public void EnsureValid_Throws_When_License_Invalid_And_FailMode_Hard()
    {
        LicenseState invalidState = new() { IsValid = false };
        LicenseGuard guard = CreateGuard(state: invalidState);

        Action act = () => guard.EnsureValid("db.query");

        act.Should().Throw<MInternalException>()
            .WithMessage("*License validation failed*");
    }

    [Fact]
    public void EnsureValid_Does_Not_Throw_When_Invalid_And_FailMode_Soft()
    {
        LicenseConfigs configs = new() { FailMode = LicenseFailMode.Soft };
        LicenseState invalidState = new() { IsValid = false };
        LicenseGuard guard = CreateGuard(configs: configs, state: invalidState);

        Action act = () => guard.EnsureValid("db.query");

        act.Should().NotThrow();
    }

    [Fact]
    public void EnsureValid_Throws_When_Feature_Not_Allowed()
    {
        LicenseState freeState = LicenseState.CreateFree();
        LicenseGuard guard = CreateGuard(state: freeState);

        Action act = () => guard.EnsureValid("rule-engine");

        act.Should().Throw<MInternalException>()
            .WithMessage("*rule-engine*not included*");
    }

    [Fact]
    public void GetChainToken_Returns_Initial_Boot_When_No_Actions_Recorded()
    {
        LicenseGuard guard = CreateGuard();

        string token = guard.GetChainToken();

        token.Should().Be("INITIAL_BOOT");
    }

    [Fact]
    public void Current_Returns_License_State()
    {
        LicenseState state = LicenseState.CreateFree();
        LicenseGuard guard = CreateGuard(state: state);

        guard.Current.Should().BeSameAs(state);
    }

    [Fact]
    public void DecryptSecurely_Uses_ProjectSeed_And_RollingToken()
    {
        LicenseConfigs configs = new() { ProjectSeed = "test-seed" };
        LicenseState state = LicenseState.CreateFree();
        LicenseGuard guard = CreateGuard(configs: configs, state: state);

        string result = guard.DecryptSecurely("test-purpose", "encrypted-data", (key, data) => $"decrypted-{key}-{data}");

        result.Should().StartWith("decrypted-");
        result.Should().Contain("encrypted-data");
    }

    [Fact]
    public void RecordAction_Does_Nothing_When_Chain_Disabled()
    {
        IFingerprintChainStore chainStore = Substitute.For<IFingerprintChainStore>();
        LicenseConfigs configs = new() { EnableChain = false };
        LicenseGuard guard = CreateGuard(configs: configs, chainStore: chainStore);

        guard.RecordAction(new LicenseActionContext
        {
            ActionType = "test",
            Timestamp = DateTimeOffset.UtcNow
        });

        chainStore.DidNotReceive().Append(Arg.Any<FingerprintChainEntry>());
    }

#pragma warning disable CS0618 // Obsolete
    [Fact]
    public void GetFunctionalKey_Returns_Poisoned_Key()
    {
        LicenseGuard guard = CreateGuard();

        string key = guard.GetFunctionalKey("test-purpose");

        key.Should().StartWith("POISONED_");
    }
#pragma warning restore CS0618

    [Fact]
    public void EnsureFeature_Does_Not_Throw_When_Feature_Is_Available()
    {
        LicenseGuard guard = CreateGuard();

        Action act = () => guard.EnsureFeature(FreeTierFeatures.DbQuery);

        act.Should().NotThrow();
    }

    [Fact]
    public void DecryptSecurely_Uses_Default_Seed_When_ProjectSeed_Is_Null()
    {
        LicenseConfigs configs = new() { ProjectSeed = null };
        LicenseGuard guard = CreateGuard(configs: configs);

        string result = guard.DecryptSecurely("purpose", "cipher", (key, data) => $"{key}:{data}");

        result.Should().EndWith(":cipher");
    }

    [Fact]
    public void EnsureValid_On_Enterprise_Tier_Invokes_Enhancer_And_Validates_Chain_Integrity()
    {
        string? prevTenant = TenantContext.CurrentTenantId;
        string uniqueTenant = $"tenant-guard-{Guid.NewGuid():N}";
        TenantContext.CurrentTenantId = uniqueTenant;
        try
        {
            LicenseState entState = new()
            {
                IsValid = true,
                Tier = LicenseTier.Enterprise,
                Features = ["*"]
            };

            // 1. EnableChain = false -> calls enhancer, skips chain store
            ILicenseGuardEnhancer enhancer = Substitute.For<ILicenseGuardEnhancer>();
            IFingerprintChainStore chainStore = Substitute.For<IFingerprintChainStore>();
            LicenseGuard noChainGuard = new(
                new LicenseConfigs { EnableChain = false, FailMode = LicenseFailMode.Hard },
                entState,
                chainStore,
                new NoopFingerprintSigner(),
                new LicenseRuntimeStatus(),
                enhancer);

            noChainGuard.EnsureValid("rule-engine");
            enhancer.Received().OnEnsureValid("rule-engine", entState);
            chainStore.DidNotReceive().GetLastSignature(Arg.Any<string?>());

            // 2. EnableChain = true, initial boot -> passes even if store has signature
            IFingerprintChainStore bootChainStore = Substitute.For<IFingerprintChainStore>();
            bootChainStore.GetLastSignature(uniqueTenant).Returns("SIG-1");
            LicenseGuard chainGuard = new(
                new LicenseConfigs { EnableChain = true, FailMode = LicenseFailMode.Hard },
                entState,
                bootChainStore,
                Substitute.For<IFingerprintSigner>(),
                new LicenseRuntimeStatus(),
                enhancer);
            chainGuard.EnsureValid("rule-engine");

            // 3. RecordAction updates rolling token -> EnsureValid passes when store matches
            IFingerprintSigner signer = Substitute.For<IFingerprintSigner>();
            signer.ComputeSignature("GENESIS", Arg.Any<LicenseActionContext>(), 1).Returns("SIG-1");
            signer.ComputeSignature("SIG-1", Arg.Any<LicenseActionContext>(), 2).Returns("SIG-2");

            IFingerprintChainStore statefulStore = Substitute.For<IFingerprintChainStore>();
            statefulStore.GetLastSignature(uniqueTenant).Returns((string?)null, "SIG-1", "SIG-1", "TAMPERED");
            statefulStore.GetLastSequence(uniqueTenant).Returns(0L, 1L);

            LicenseGuard activeGuard = new(
                new LicenseConfigs { EnableChain = true, FailMode = LicenseFailMode.Hard },
                entState,
                statefulStore,
                signer,
                new LicenseRuntimeStatus(),
                enhancer);

            // First RecordAction (previous == null -> GENESIS, uses TenantContext.CurrentTenantId)
            LicenseActionContext ctx1 = new()
            {
                ActionType = "order.create",
                ActionName = "CreateOrder",
                PayloadHash = "hash-1",
                Timestamp = DateTimeOffset.UtcNow
            };
            activeGuard.RecordAction(ctx1);
            ctx1.TenantId.Should().Be(uniqueTenant);
            activeGuard.GetChainToken().Should().Be("SIG-1");
            statefulStore.Received(1).Append(Arg.Is<FingerprintChainEntry>(e =>
                e.Sequence == 1 && e.PreviousSignature == "GENESIS" && e.Signature == "SIG-1" && e.TenantId == uniqueTenant));
            enhancer.Received(1).OnRecordAction(ctx1, entState);

            // EnsureValid when rollingToken == lastRecorded ("SIG-1") -> passes
            activeGuard.EnsureValid("rule-engine");

            // Second RecordAction with explicit context.TenantId -> uses context.TenantId
            LicenseActionContext ctx2 = new()
            {
                TenantId = uniqueTenant,
                ActionType = "order.update",
                Timestamp = DateTimeOffset.UtcNow
            };
            activeGuard.RecordAction(ctx2);
            activeGuard.GetChainToken().Should().Be("SIG-2");

            // EnsureValid when lastRecorded ("TAMPERED") != rollingToken ("SIG-2") -> FailMode.Hard throws!
            Action tamperedHard = () => activeGuard.EnsureValid("rule-engine");
            tamperedHard.Should().Throw<MInternalException>().WithMessage("*SEC_ERR_02*");

            // Same tampered state with FailMode.Soft -> does NOT throw
            IFingerprintChainStore softStore = Substitute.For<IFingerprintChainStore>();
            softStore.GetLastSignature(uniqueTenant).Returns("TAMPERED");
            LicenseGuard softGuard = new(
                new LicenseConfigs { EnableChain = true, FailMode = LicenseFailMode.Soft },
                entState,
                softStore,
                signer);
            Action tamperedSoft = () => softGuard.EnsureValid("rule-engine");
            tamperedSoft.Should().NotThrow();

            // EnsureValid when lastRecorded == null -> passes
            IFingerprintChainStore nullLastStore = Substitute.For<IFingerprintChainStore>();
            nullLastStore.GetLastSignature(uniqueTenant).Returns((string?)null);
            LicenseGuard nullLastGuard = new(
                new LicenseConfigs { EnableChain = true, FailMode = LicenseFailMode.Hard },
                entState,
                nullLastStore,
                signer);
            nullLastGuard.EnsureValid("rule-engine");
        }
        finally
        {
            TenantContext.CurrentTenantId = prevTenant;
        }
    }

    [Fact]
    public void RecordAction_Handles_Invalid_License_And_Reentrant_Scope()
    {
        string? prevTenant = TenantContext.CurrentTenantId;
        string uniqueTenant = $"tenant-reentrant-{Guid.NewGuid():N}";
        TenantContext.CurrentTenantId = uniqueTenant;
        try
        {
            // Invalid Enterprise license (still has feature via Features=["*"])
            LicenseState invalidEntState = new()
            {
                IsValid = false,
                Tier = LicenseTier.Enterprise,
                Features = ["*"]
            };

            IFingerprintChainStore chainStore = Substitute.For<IFingerprintChainStore>();
            IFingerprintSigner signer = Substitute.For<IFingerprintSigner>();
            signer.ComputeSignature(Arg.Any<string>(), Arg.Any<LicenseActionContext>(), Arg.Any<long>()).Returns("SIG-HOST");

            // Invalid Enterprise license cannot pass EnsureFeature(AuditTrail)
            LicenseGuard invalidGuard = new(
                new LicenseConfigs { EnableChain = true, FailMode = LicenseFailMode.Hard },
                invalidEntState,
                chainStore,
                signer);
            Action actInvalid = () => invalidGuard.RecordAction(new LicenseActionContext
            {
                ActionType = "test",
                Timestamp = DateTimeOffset.UtcNow
            });
            actInvalid.Should().Throw<MInternalException>().WithMessage("*audit-trail*not available*");

            // Valid Enterprise license
            LicenseState validEntState = new()
            {
                IsValid = true,
                Tier = LicenseTier.Enterprise,
                Features = ["*"]
            };

            // Re-entrant LicenseExecutionContext scope returns early without appending
            LicenseGuard validGuard = new(
                new LicenseConfigs { EnableChain = true, FailMode = LicenseFailMode.Soft },
                validEntState,
                chainStore,
                signer);
            using (LicenseExecutionContext.BeginScope())
            {
                validGuard.RecordAction(new LicenseActionContext
                {
                    ActionType = "reentrant",
                    Timestamp = DateTimeOffset.UtcNow
                });
            }

            chainStore.DidNotReceive().Append(Arg.Any<FingerprintChainEntry>());

            // Valid license outside scope with null context.TenantId uses TenantContext.CurrentTenantId + default NoopLicenseGuardEnhancer
            validGuard.RecordAction(new LicenseActionContext
            {
                TenantId = null,
                ActionType = "host-action",
                Timestamp = DateTimeOffset.UtcNow
            });
            chainStore.Received(1).Append(Arg.Is<FingerprintChainEntry>(e => e.TenantId == uniqueTenant));
        }
        finally
        {
            TenantContext.CurrentTenantId = prevTenant;
        }
    }
}
