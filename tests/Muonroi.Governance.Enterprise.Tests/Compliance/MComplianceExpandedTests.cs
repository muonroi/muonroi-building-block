using System.Diagnostics;

namespace Muonroi.Governance.Enterprise.Tests.Compliance;

public sealed class MComplianceExpandedTests : IDisposable
{
    private readonly string _tempDir;

    public MComplianceExpandedTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "muonroi-comp-exp", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    #region MComplianceExportService

    [Fact]
    public async Task ExportService_DisabledControlPlaneErrorsFiltersVerificationAndPruning_Covered()
    {
        IFingerprintChainStore chainStore = Substitute.For<IFingerprintChainStore>();
        IMLog<MComplianceExportService> logger = Substitute.For<IMLog<MComplianceExportService>>();

        // 1. Disabled export & disabled pruning
        LicenseConfigs disabledCfg = new();
        disabledCfg.Compliance.Enabled = false;
        disabledCfg.Compliance.ExportRootPath = _tempDir;
        MComplianceExportService disabledSvc = new(disabledCfg, chainStore, null!, null, logger);
        disabledSvc.IsEnabled.Should().BeFalse();
        (await disabledSvc.ExportAsync()).IsEnabled.Should().BeFalse();
        (await disabledSvc.PruneEvidencePacksAsync()).Should().Be(0);

        // 2. Enabled export with relative root, blank filenames, corrupt checkpoint, failing control-plane store
        string relRoot = Path.Combine(_tempDir, "rel-exp");
        Directory.CreateDirectory(relRoot);
        File.WriteAllText(Path.Combine(relRoot, "compliance-export.checkpoint.json"), "{ bad json");

        LicenseConfigs cfg = new();
        cfg.Compliance.Enabled = true;
        cfg.Compliance.ExportRootPath = "rel-exp";
        cfg.Compliance.ExportFileName = "   ";
        cfg.Compliance.CheckpointFileName = "   ";
        cfg.Compliance.EvidencePackFolderName = "   ";
        cfg.Compliance.EnableAutoPruneEvidencePacks = true;
        cfg.Compliance.EvidencePackRetentionDays = 0; // clamped to 1

        IHostEnvironment env = Substitute.For<IHostEnvironment>();
        env.ContentRootPath.Returns(_tempDir);

        // Empty partitions -> defaults to HostPartition, empty entries
        chainStore.GetTenantPartitions().Returns(["  "]);
        chainStore.GetRecentEntries(Arg.Any<int>(), Arg.Any<long?>(), Arg.Any<string?>()).Returns([]);

        IMControlPlaneStore throwingCp = Substitute.For<IMControlPlaneStore>();
        throwingCp.Load().Returns(_ => throw new IOException("cp read error"));

        MComplianceExportService svc = new(cfg, chainStore, [throwingCp], env, logger);
        MComplianceExportRunResult res0 = await svc.ExportAsync();
        res0.IsEnabled.Should().BeTrue();
        res0.ExportedCount.Should().Be(0);
        logger.Received().Error(Arg.Any<Exception>(), Arg.Any<string>());

        // 3. Export chain entries (with blank ActionType) + control-plane audits (with blank EventType/EntityType/EntityId)
        DateTimeOffset t1 = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
        DateTimeOffset t2 = t1.AddMinutes(5);
        chainStore.GetTenantPartitions().Returns(["t1"]);
        chainStore.GetRecentEntries(Arg.Any<int>(), Arg.Any<long?>(), "t1").Returns(
        [
            new FingerprintChainEntry { Sequence = 1, Timestamp = t1, TenantId = "t1", ActionType = "", ActionName = "a1" },
            new FingerprintChainEntry { Sequence = 2, Timestamp = t2, TenantId = "t1", ActionType = "api.call", ActionName = "a2" }
        ]);

        IMControlPlaneStore cpStore = Substitute.For<IMControlPlaneStore>();
        cpStore.Load().Returns(new MControlPlaneRegistry
        {
            AuditTrail =
            [
                new MControlPlaneAuditRecord { AuditId = "a1", OccurredAt = t1, EventType = "", EntityType = "", EntityId = "" },
                new MControlPlaneAuditRecord { AuditId = "a2", OccurredAt = t2, EventType = "lic.issued", EntityType = "license", EntityId = "L1" }
            ]
        });

        MComplianceExportService svc2 = new(cfg, chainStore, [cpStore], env, logger);
        MComplianceExportRunResult res1 = await svc2.ExportAsync();
        res1.ExportedCount.Should().Be(4);
        res1.ChainEntryCount.Should().Be(2);
        res1.ControlPlaneAuditCount.Should().Be(2);

        // Second run skips already exported records via checkpoint & cursor
        MComplianceExportRunResult res2 = await svc2.ExportAsync();
        res2.ExportedCount.Should().Be(0);

        // Append blank line, corrupt JSON line, and "null" line to ndjson to test parser resilience
        string exportPath = res1.ExportFilePath!;
        File.AppendAllText(exportPath, "\n   \nnot-json\nnull\n");

        // Query filters: StartUtc, EndUtc, TenantId, Source, MaxRecords
        IReadOnlyList<MComplianceExportRecord> filtered = await svc2.GetExportRecordsAsync(new MComplianceExportQuery
        {
            StartUtc = t1.AddMinutes(1),
            EndUtc = t2.AddMinutes(1),
            TenantId = "t1",
            Source = MComplianceExportSource.AuditTrailChain,
            MaxRecords = 1
        });
        filtered.Should().HaveCount(1);

        // Null query guard
        await Assert.ThrowsAsync<MArgumentException>(() => svc2.GetExportRecordsAsync(null!));

        // Verify valid chain
        (await svc2.VerifyAsync()).IsValid.Should().BeTrue();

        // Tamper 1: PreviousHash mismatch (duplicate valid record #1 appended with wrong sequence? First test duplicate sequence!)
        List<string> lines = [.. File.ReadAllLines(exportPath).Where(l => l.TrimStart().StartsWith("{") && !l.Contains("not-json"))];
        string firstLine = lines[0];
        string secondLine = lines[1];

        // Sequence ordering invalid: duplicate firstLine so seq 1 appears twice -> actually OrderBy puts seq 1, 1 -> seq <= prevSeq!
        string seqFile = Path.Combine(_tempDir, "seq-bad");
        Directory.CreateDirectory(seqFile);
        LicenseConfigs seqCfg = new();
        seqCfg.Compliance.Enabled = true;
        seqCfg.Compliance.ExportRootPath = seqFile;
        File.WriteAllLines(Path.Combine(seqFile, "compliance-export.ndjson"), [firstLine, firstLine]);
        MComplianceExportService seqSvc = new(seqCfg, chainStore, [], null, logger);
        MComplianceVerificationResult seqVerify = await seqSvc.VerifyAsync();
        seqVerify.IsValid.Should().BeFalse();
        seqVerify.Error.Should().Contain("sequence ordering");

        // Continuity mismatch: take record 1 and record 3 (skipping record 2)
        string thirdLine = lines[2];
        string contFile = Path.Combine(_tempDir, "cont-bad");
        Directory.CreateDirectory(contFile);
        LicenseConfigs contCfg = new();
        contCfg.Compliance.Enabled = true;
        contCfg.Compliance.ExportRootPath = contFile;
        File.WriteAllLines(Path.Combine(contFile, "compliance-export.ndjson"), [firstLine, thirdLine]);
        MComplianceExportService contSvc = new(contCfg, chainStore, [], null, logger);
        MComplianceVerificationResult contVerify = await contSvc.VerifyAsync();
        contVerify.IsValid.Should().BeFalse();
        contVerify.Error.Should().Contain("continuity mismatch");

        // Verify empty records returns valid with CheckedCount=0
        LicenseConfigs emptyCfg = new();
        emptyCfg.Compliance.Enabled = true;
        emptyCfg.Compliance.ExportRootPath = Path.Combine(_tempDir, "empty-dir");
        MComplianceExportService emptySvc = new(emptyCfg, chainStore, [], null, logger);
        MComplianceVerificationResult emptyVerify = await emptySvc.VerifyAsync();
        emptyVerify.IsValid.Should().BeTrue();
        emptyVerify.CheckedCount.Should().Be(0);
        // Prune when directory doesn't exist -> 0
        emptyCfg.Compliance.EnableAutoPruneEvidencePacks = true;
        (await emptySvc.PruneEvidencePacksAsync()).Should().Be(0);

        // Prune: 1 recent file kept, 1 old file deleted
        string epDir = Path.Combine(relRoot, "evidence-packs");
        Directory.CreateDirectory(epDir);
        string oldPack = Path.Combine(epDir, "evidence-pack-old.json");
        string newPack = Path.Combine(epDir, "evidence-pack-new.json");
        File.WriteAllText(oldPack, "{}");
        File.WriteAllText(newPack, "{}");
        File.SetLastWriteTimeUtc(oldPack, DateTime.UtcNow.AddDays(-5));
        int pruned = await svc2.PruneEvidencePacksAsync();
        pruned.Should().Be(1);
        File.Exists(oldPack).Should().BeFalse();
        File.Exists(newPack).Should().BeTrue();
    }

    #endregion

    #region MComplianceEvidencePackService

    [Fact]
    public async Task EvidencePackService_AllSigningOutputAndVerificationEdgeCases_Covered()
    {
        IMComplianceExportService exportSvc = Substitute.For<IMComplianceExportService>();
        exportSvc.IsEnabled.Returns(false);

        LicenseConfigs cfg = new() { ProjectSeed = "", FingerprintSalt = "SALT-ONLY" };
        cfg.Compliance.Enabled = true;
        cfg.Compliance.ExportRootPath = "ep-rel";
        cfg.Compliance.EvidencePackFolderName = "   ";

        IHostEnvironment env = Substitute.For<IHostEnvironment>();
        env.ContentRootPath.Returns(_tempDir);

        MComplianceEvidencePackService disabledPackSvc = new(cfg, exportSvc, env);
        await Assert.ThrowsAnyAsync<MException>(() => disabledPackSvc.GenerateAsync(new MComplianceEvidencePackRequest()));

        exportSvc.IsEnabled.Returns(true);
        exportSvc.GetExportRecordsAsync(Arg.Any<MComplianceExportQuery>(), Arg.Any<CancellationToken>())
            .Returns([new MComplianceExportRecord { ExportSequence = 1, RecordHash = "H1", EventType = "ev" }]);
        exportSvc.VerifyAsync(Arg.Any<MComplianceVerificationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new MComplianceVerificationResult { IsValid = true, CheckedCount = 1 });

        // 1. Relative output path + IncludeRecords=false + FingerprintSalt fallback
        MComplianceEvidencePackResult relRes = await disabledPackSvc.GenerateAsync(new MComplianceEvidencePackRequest
        {
            IncludeRecords = false,
            OutputPath = "custom-rel.json",
            MaxRecords = 5
        });
        relRes.Pack.Records.Should().BeNull();
        MComplianceEvidencePackVerifyResult relVerify = await disabledPackSvc.VerifyAsync(relRes.OutputPath);
        relVerify.IsTrustworthy.Should().BeTrue();
        relVerify.ContentHashValid.Should().BeNull();

        // 2. Tampered embedded records -> ContentHashValid=false
        string rootedPath = Path.Combine(_tempDir, "tamper-pack.json");
        MComplianceEvidencePackResult fullRes = await disabledPackSvc.GenerateAsync(new MComplianceEvidencePackRequest
        {
            IncludeRecords = true,
            OutputPath = rootedPath
        });
        string json = File.ReadAllText(fullRes.OutputPath).Replace("\"H1\"", "\"H_TAMPERED\"");
        File.WriteAllText(fullRes.OutputPath, json);
        MComplianceEvidencePackVerifyResult tamperVerify = await disabledPackSvc.VerifyAsync(fullRes.OutputPath);
        tamperVerify.SignatureValid.Should().BeTrue();
        tamperVerify.ContentHashValid.Should().BeFalse();
        tamperVerify.IsTrustworthy.Should().BeFalse();

        // 3. Corrupt / null pack JSON
        string nullPackPath = Path.Combine(_tempDir, "null-pack.json");
        File.WriteAllText(nullPackPath, "null");
        (await disabledPackSvc.VerifyAsync(nullPackPath)).SignatureValid.Should().BeFalse();

        // 4. Non-hex HMAC signature -> FormatException caught -> false
        string badHexPath = Path.Combine(_tempDir, "badhex-pack.json");
        File.WriteAllText(badHexPath, JsonSerializer.Serialize(new MComplianceEvidencePackDocument
        {
            PackHash = "ABC",
            SignatureAlgorithm = "HMACSHA256",
            Signature = "NOT-HEX-ZZZ"
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        (await disabledPackSvc.VerifyAsync(badHexPath)).SignatureValid.Should().BeFalse();

        // 5. Blank signature / RSA pack verified without signer -> false
        string rsaNoSignerPath = Path.Combine(_tempDir, "rsa-nosigner.json");
        File.WriteAllText(rsaNoSignerPath, JsonSerializer.Serialize(new MComplianceEvidencePackDocument
        {
            PackHash = "ABC",
            SignatureAlgorithm = "RSA-SHA256",
            Signature = "SIG"
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        (await disabledPackSvc.VerifyAsync(rsaNoSignerPath)).SignatureValid.Should().BeFalse();

        string blankSigPath = Path.Combine(_tempDir, "blank-sig.json");
        File.WriteAllText(blankSigPath, JsonSerializer.Serialize(new MComplianceEvidencePackDocument
        {
            PackHash = "",
            SignatureAlgorithm = "HMACSHA256",
            Signature = ""
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        (await disabledPackSvc.VerifyAsync(blankSigPath)).SignatureValid.Should().BeFalse();

        // 6. Fail-closed when no key material configured (neither ProjectSeed nor FingerprintSalt)
        LicenseConfigs noKeyCfg = new() { ProjectSeed = "", FingerprintSalt = "" };
        noKeyCfg.Compliance.ExportRootPath = _tempDir;
        MComplianceEvidencePackService noKeySvc = new(noKeyCfg, exportSvc, null);
        await Assert.ThrowsAnyAsync<MException>(() => noKeySvc.GenerateAsync(new MComplianceEvidencePackRequest()));
        (await noKeySvc.VerifyAsync(relRes.OutputPath)).SignatureValid.Should().BeFalse();
    }

    #endregion

    #region FileFingerprintChainStore

    [Fact]
    public void FileFingerprintChainStore_AllEdgeAndErrorBranches_Covered()
    {
        using ActivityListener listener = new()
        {
            ShouldListenTo = s => s.Name == AuditTrailRuntimeTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);

        // 1. Blank ChainFilePath -> early returns
        FileFingerprintChainStore blankStore = new(null, new LicenseConfigs { ChainFilePath = "   " }, new MJsonSerializeService());
        blankStore.Append(new FingerprintChainEntry { Sequence = 1 });
        blankStore.GetRecentEntries(10).Should().BeEmpty();
        blankStore.GetLastSignature().Should().Be("GENESIS");
        blankStore.GetLastSequence().Should().Be(0);

        // 2. Empty existing chain file -> EnsureLoaded seeds HostPartition
        string emptyChain = Path.Combine(_tempDir, "empty-chain.jsonl");
        File.WriteAllText(emptyChain, "");
        FileFingerprintChainStore emptyStore = new(null, new LicenseConfigs { ChainFilePath = emptyChain }, new MJsonSerializeService());
        emptyStore.GetTenantPartitions().Should().Contain(AuditTrailTenantPartition.HostPartition);

        // 3. Relative path with null hostEnvironment & valid append/read without tenantId filter
        string relPath = Path.Combine(_tempDir, "sub", "chain.jsonl");
        FileFingerprintChainStore store = new(null, new LicenseConfigs { ChainFilePath = relPath }, new MJsonSerializeService());
        store.Append(new FingerprintChainEntry { Sequence = 1, TenantId = "t1", Signature = null! });
        store.Append(new FingerprintChainEntry { Sequence = 2, TenantId = "t2", Signature = "S2" });
        store.GetRecentEntries(10, afterSequence: 1, tenantId: null).Should().HaveCount(1);

        // 4. Reload from disk with non-increasing sequence + null deserialized line
        File.AppendAllText(relPath, "null\n");
        FileFingerprintChainStore reloaded = new(null, new LicenseConfigs { ChainFilePath = relPath }, new MJsonSerializeService());
        reloaded.GetLastSignature("t1").Should().Be("GENESIS");
        reloaded.GetLastSequence("t2").Should().Be(2);

        // 5. Error paths in Append & GetRecentEntries (serializer throws on read; read-only directory on append)
        IMJsonSerializeService badSer = Substitute.For<IMJsonSerializeService>();
        badSer.Deserialize<FingerprintChainEntry>(Arg.Any<string>()).Returns(_ => throw new InvalidOperationException("bad deser"));
        FileFingerprintChainStore readErrStore = new(null, new LicenseConfigs { ChainFilePath = relPath }, badSer);
        Action readErr = () => readErrStore.GetRecentEntries(5, tenantId: "t1");
        readErr.Should().Throw<InvalidOperationException>();

        // Point ChainFilePath to an existing directory -> File.AppendAllText throws UnauthorizedAccessException
        string dirAsFile = Path.Combine(_tempDir, "dir-as-file");
        Directory.CreateDirectory(dirAsFile);
        FileFingerprintChainStore appendErrStore = new(null, new LicenseConfigs { ChainFilePath = dirAsFile }, new MJsonSerializeService());
        Action appendErr = () => appendErrStore.Append(new FingerprintChainEntry { Sequence = 1 });
        appendErr.Should().Throw<Exception>();
    }

    #endregion
}
