using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Muonroi.Core.Abstractions.Diagnostics;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Governance.Abstractions.License;
using Muonroi.Governance.Compliance;
using Muonroi.Governance.License;
using Muonroi.Logging.Abstractions;
using Muonroi.Messaging.Abstractions.Contracts;
using Muonroi.Messaging.Abstractions.Events;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Compliance;
using Muonroi.SecurityTesting.Enterprise.Execution;
using Muonroi.SecurityTesting.Enterprise.Extensions;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.License;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Sandbox;
using NSubstitute;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

public sealed class ComplianceExtensionsAndGateExtendedTests
{
    [Fact]
    public async Task EvidenceExporter_CoversAuxiliaryFailureRelativePathsLicenseConfigAndAllVerificationFailures()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"muonroi-sec-ext-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            // 1. Auxiliary IMComplianceExportService throws -> caught & logged; relative EvidenceOutputDirectory + HostEnvironment
            IMComplianceExportService failingAux = Substitute.For<IMComplianceExportService>();
            failingAux.IsEnabled.Returns(true);
            failingAux.ExportAsync(Arg.Any<CancellationToken>())
                .Returns<Task<MComplianceExportRunResult>>(_ => throw new InvalidOperationException("aux failed"));

            IHostEnvironment hostEnv = Substitute.For<IHostEnvironment>();
            hostEnv.ContentRootPath.Returns(tempRoot);

            IMLog<SecurityComplianceEvidenceExporter> logger = Substitute.For<IMLog<SecurityComplianceEvidenceExporter>>();

            SecurityComplianceEvidenceExporter relExporter = new(
                options: Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions
                {
                    EvidenceOutputDirectory = "rel-evidence"
                }),
                licenseConfigs: null,
                complianceExportService: failingAux,
                hostEnvironment: hostEnv,
                logger: logger);

            MApiSecurityGraph blankNameGraph = new() { ApplicationName = "   " };
            List<MSecurityFinding> findings =
            [
                new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC101,
                    Severity = MSecuritySeverity.Critical,
                    EndpointId = "GET /a",
                    Message = "Broken auth"
                }
            ];

            SecurityComplianceExportResult relResult = await relExporter.ExportAsync(blankNameGraph, findings, 2, 1);
            Assert.Equal("MuonroiApplication", relResult.Pack.ApplicationName);
            Assert.StartsWith(Path.Combine(tempRoot, "rel-evidence"), relResult.EvidencePackFilePath, StringComparison.OrdinalIgnoreCase);

            // 2. Null options + LicenseConfigs with relative ExportRootPath and custom folder
            LicenseConfigs relLicenseCfg = new()
            {
                Compliance = new MComplianceConfigs
                {
                    ExportRootPath = "custom-compliance-root",
                    EvidencePackFolderName = "  my-packs  "
                }
            };
            SecurityComplianceEvidenceExporter licRelExporter = new(
                options: null,
                licenseConfigs: relLicenseCfg,
                complianceExportService: null,
                hostEnvironment: hostEnv);

            SecurityComplianceExportResult licRelRes = await licRelExporter.ExportAsync(blankNameGraph, [], 0, 0);
            Assert.Contains("custom-compliance-root", licRelRes.EvidencePackFilePath, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("my-packs", licRelRes.EvidencePackFilePath, StringComparison.OrdinalIgnoreCase);

            // 3. LicenseConfigs with rooted ExportRootPath and blank EvidencePackFolderName
            LicenseConfigs rootedLicenseCfg = new()
            {
                Compliance = new MComplianceConfigs
                {
                    ExportRootPath = Path.Combine(tempRoot, "rooted-comp"),
                    EvidencePackFolderName = "   "
                }
            };
            SecurityComplianceEvidenceExporter licRootedExporter = new(
                options: Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions { EvidenceOutputDirectory = null }),
                licenseConfigs: rootedLicenseCfg,
                complianceExportService: null,
                hostEnvironment: null);

            SecurityComplianceExportResult licRootedRes = await licRootedExporter.ExportAsync(blankNameGraph, [], 0, 0);
            Assert.Contains("evidence-packs", licRootedRes.EvidencePackFilePath, StringComparison.OrdinalIgnoreCase);

            // 4. Null LicenseConfigs + null EvidenceOutputDirectory + null HostEnvironment -> default fallback paths under temp or BaseDirectory
            // Use hostEnv pointing to tempRoot with empty ExportRootPath to keep disk clean
            LicenseConfigs emptyRootCfg = new()
            {
                Compliance = new MComplianceConfigs
                {
                    ExportRootPath = "",
                    EvidencePackFolderName = ""
                }
            };
            SecurityComplianceEvidenceExporter defaultRelExporter = new(
                options: Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions { EvidenceOutputDirectory = "" }),
                licenseConfigs: emptyRootCfg,
                hostEnvironment: hostEnv);
            SecurityComplianceExportResult defRes = await defaultRelExporter.ExportAsync(blankNameGraph, [], 0, 0);
            Assert.True(File.Exists(defRes.EvidencePackFilePath));

            // 5. VerifyEvidencePack failure branches
            // 5a. Non-existent file
            Assert.False(SecurityComplianceEvidenceExporter.VerifyEvidencePack(Path.Combine(tempRoot, "missing.json"), out string? missingErr));
            Assert.Contains("does not exist", missingErr, StringComparison.OrdinalIgnoreCase);

            // 5b. Malformed JSON
            string badJsonPath = Path.Combine(tempRoot, "bad.json");
            await File.WriteAllTextAsync(badJsonPath, "{not valid json", Encoding.UTF8);
            Assert.False(SecurityComplianceEvidenceExporter.VerifyEvidencePack(badJsonPath, out string? badJsonErr));
            Assert.Contains("malformed", badJsonErr, StringComparison.OrdinalIgnoreCase);

            // 5c. JSON null
            string nullJsonPath = Path.Combine(tempRoot, "null.json");
            await File.WriteAllTextAsync(nullJsonPath, "null", Encoding.UTF8);
            Assert.False(SecurityComplianceEvidenceExporter.VerifyEvidencePack(nullJsonPath, out string? nullErr));
            Assert.Contains("null", nullErr, StringComparison.OrdinalIgnoreCase);

            // 5d. Sequence discontinuity
            SecurityComplianceEvidencePack seqPack = ClonePack(relResult.Pack);
            seqPack.Records[0].Sequence = 99;
            string seqPath = await WritePackAsync(tempRoot, "seq.json", seqPack);
            Assert.False(SecurityComplianceEvidenceExporter.VerifyEvidencePack(seqPath, out string? seqErr));
            Assert.Contains("Sequence discontinuity", seqErr, StringComparison.OrdinalIgnoreCase);

            // 5e. PreviousHash mismatch
            SecurityComplianceEvidencePack prevPack = ClonePack(relResult.Pack);
            prevPack.Records[0].PreviousHash = "WRONG_PREV";
            string prevPath = await WritePackAsync(tempRoot, "prev.json", prevPack);
            Assert.False(SecurityComplianceEvidenceExporter.VerifyEvidencePack(prevPath, out string? prevErr));
            Assert.Contains("PreviousHash mismatch", prevErr, StringComparison.OrdinalIgnoreCase);

            // 5f. RecordHash mismatch
            SecurityComplianceEvidencePack recPack = ClonePack(relResult.Pack);
            recPack.Records[0].RecordHash = "WRONG_RECORD_HASH";
            string recPath = await WritePackAsync(tempRoot, "rec.json", recPack);
            Assert.False(SecurityComplianceEvidenceExporter.VerifyEvidencePack(recPath, out string? recErr));
            Assert.Contains("RecordHash mismatch", recErr, StringComparison.OrdinalIgnoreCase);

            // 5g. ChainHeadHash mismatch
            SecurityComplianceEvidencePack headPack = ClonePack(relResult.Pack);
            headPack.ChainHeadHash = "WRONG_HEAD";
            string headPath = await WritePackAsync(tempRoot, "head.json", headPack);
            Assert.False(SecurityComplianceEvidenceExporter.VerifyEvidencePack(headPath, out string? headErr));
            Assert.Contains("ChainHeadHash", headErr, StringComparison.OrdinalIgnoreCase);

            // 5h. Root PackSha256 mismatch
            SecurityComplianceEvidencePack rootPack = ClonePack(relResult.Pack);
            rootPack.PackSha256 = "WRONG_ROOT_SHA";
            string rootPath = await WritePackAsync(tempRoot, "root.json", rootPack);
            Assert.False(SecurityComplianceEvidenceExporter.VerifyEvidencePack(rootPath, out string? rootErr));
            Assert.Contains("PackSha256", rootErr, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void ServiceCollectionExtensions_WrapsPreRegisteredSpiesOutboxTraceStoreAndDbContextOptions()
    {
        ServiceCollection services = new();

        // Register OSS sandbox filters/routers to verify removal
        services.AddSingleton<IHttpMessageHandlerBuilderFilter, SandboxHttpMessageHandlerBuilderFilter>();
        Muonroi.SecurityTesting.Extensions.Muonroi.MuonroiSecurityHostCustomizer ossCustomizer = new();
        ossCustomizer.ConfigureTestServices(services, new Dictionary<string, object?>());

        // Pre-register IInterceptedLogWriter as ImplementationInstance
        IInterceptedLogWriter customLogWriter = Substitute.For<IInterceptedLogWriter>();
        services.AddSingleton(customLogWriter);

        // Pre-register ITraceSessionStore as ImplementationInstance
        ITraceSessionStore customTraceStore1 = Substitute.For<ITraceSessionStore>();
        services.AddSingleton(customTraceStore1);

        // Pre-register Singleton IEventOutboxStore as ImplementationInstance
        IEventOutboxStore customOutbox = Substitute.For<IEventOutboxStore>();
        services.AddSingleton(customOutbox);

        // Pre-register DbContextOptions<ExtTestDbContext> as ImplementationInstance (no CoreOptionsExtension)
        DbContextOptions<ExtTestDbContext> rawDbOpts = new DbContextOptionsBuilder<ExtTestDbContext>().Options;
        services.AddSingleton(rawDbOpts);
        services.AddScoped<ExtTestDbContext>();

        // First call
        services.AddMuonroiSecurityTestingEnterprise();

        // Register another ITraceSessionStore & IInterceptedLogWriter AFTER first call, then re-invoke to test reconciliation removal
        ITraceSessionStore customTraceStore2 = Substitute.For<ITraceSessionStore>();
        services.AddSingleton(customTraceStore2);
        services.AddSingleton<IInterceptedLogWriter, DummyLogWriter>();

        services.AddMuonroiSecurityTestingEnterprise(o => o.TenantAId = "tenant-a");

        using ServiceProvider sp = services.BuildServiceProvider();

        // Sandbox filters replaced by SsrfHttpMessageHandlerBuilderFilter
        IEnumerable<IHttpMessageHandlerBuilderFilter> filters = sp.GetServices<IHttpMessageHandlerBuilderFilter>();
        Assert.DoesNotContain(filters, f => f is SandboxHttpMessageHandlerBuilderFilter);
        Assert.Contains(filters, f => f is SsrfHttpMessageHandlerBuilderFilter);

        // TraceStore wrapped in EnterpriseDynamicSpyBridge TraceSessionStoreDispatchProxy with customTraceStore2 as inner
        Assert.True(EnterpriseDynamicSpyBridge.IsTraceSessionStoreProxy(sp.GetRequiredService<ITraceSessionStore>()));
        SensitiveLeakTraceStoreSpy traceSpy = sp.GetRequiredService<SensitiveLeakTraceStoreSpy>();
        Assert.Same(customTraceStore2, traceSpy.InnerStore);

        // Outbox wrapped in EnterpriseDynamicSpyBridge EventOutboxDispatchProxy
        Assert.True(EnterpriseDynamicSpyBridge.IsEventOutboxProxy(sp.GetRequiredService<IEventOutboxStore>()));

        // LogWriter wrapped in EnterpriseDynamicSpyBridge InterceptedLogWriterDispatchProxy
        Assert.True(EnterpriseDynamicSpyBridge.IsInterceptedLogWriterProxy(sp.GetRequiredService<IInterceptedLogWriter>()));
        Assert.NotNull(sp.GetRequiredService<SensitiveLeakLogSpy>());

        // DbContextOptions decorated with DbCommandTaintInterceptor
        DbContextOptions<ExtTestDbContext> decoratedOpts = sp.GetRequiredService<DbContextOptions<ExtTestDbContext>>();
        Assert.NotNull(decoratedOpts);

        // Scoped IEventOutboxStore is NOT wrapped as singleton
        ServiceCollection scopedOutboxServices = new();
        scopedOutboxServices.AddScoped<IEventOutboxStore>(_ => Substitute.For<IEventOutboxStore>());
        scopedOutboxServices.AddMuonroiSecurityTestingEnterprise();
        using ServiceProvider scopedSp = scopedOutboxServices.BuildServiceProvider();
        using IServiceScope scope = scopedSp.CreateScope();
        Assert.False(EnterpriseDynamicSpyBridge.IsEventOutboxProxy(scope.ServiceProvider.GetRequiredService<IEventOutboxStore>()));
    }

    [Fact]
    public void LicenseGate_CoversNullCurrentEnterpriseStateAndLoggerWarning()
    {
        ILicenseGuard nullStateEnterprise = Substitute.For<ILicenseGuard>();
        nullStateEnterprise.Tier.Returns(LicenseTier.Enterprise);
        nullStateEnterprise.HasFeature(Arg.Any<string>()).Returns(false);
        nullStateEnterprise.Current.Returns((LicenseState)null!);

        IMLog<SecurityEnterpriseLicenseGate> logger = Substitute.For<IMLog<SecurityEnterpriseLicenseGate>>();
        SecurityEnterpriseLicenseGate gate = new(nullStateEnterprise, logger);
        Assert.True(gate.IsLicensed());

        // EnsureLicensed with logger when unlicensed
        SecurityEnterpriseLicenseGate unlicensedGate = new(licenseGuard: null, logger: logger);
        Assert.Throws<SecurityTestingLicenseException>(() => unlicensedGate.EnsureLicensed());
    }

    [Fact]
    public async Task EnterpriseSecuritySuitePlugin_DefaultOptionsAndLogger_ExecutesCleanly()
    {
        SecurityEnterpriseLicenseGateTests.FakeLicenseGuard validGuard =
            new(LicenseTier.Enterprise, features: [], state: new LicenseState { Tier = LicenseTier.Enterprise, IsValid = true });

        SecurityEnterpriseLicenseGate gate = new(validGuard);
        SecurityProbeCaptureContext captureCtx = new();
        DbCommandTaintInterceptor dbInterceptor = new(captureCtx);
        SsrfHttpSpyStore ssrfStore = new(captureCtx);
        SensitiveLeakLogSpy leakSpy = new(null, captureCtx);
        InMemoryMessageRouterSpy msgSpy = new(captureCtx, leakSpy);
        InMemoryBackgroundJobSpy jobSpy = new(captureCtx, leakSpy);
        CausalChainLayerOracle oracle = new();
        PersonaTokenMinter minter = new();

        StatefulCrudAttackRunner runner = new(
            minter, captureCtx, dbInterceptor, ssrfStore, leakSpy, msgSpy, jobSpy, oracle, options: null, logger: null);

        string tempDir = Path.Combine(Path.GetTempPath(), $"muonroi-plugin-def-{Guid.NewGuid():N}");
        try
        {
            SecurityComplianceEvidenceExporter exporter = new(
                Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions { EvidenceOutputDirectory = tempDir }));
            IMLog<EnterpriseSecuritySuitePlugin> logger = Substitute.For<IMLog<EnterpriseSecuritySuitePlugin>>();

            // options: null covers null-coalescing branch on line 44
            EnterpriseSecuritySuitePlugin plugin = new(gate, runner, exporter, dbInterceptor, options: null, logger: logger);

            using ServiceProvider sp = new ServiceCollection().BuildServiceProvider();
            StubHostContext hostCtx = new(sp);
            MApiSecurityGraph graph = new() { ApplicationName = "PluginDefaultOpts" };

            MSecurityEnterpriseRunResult res = await plugin.ExecuteEnterpriseAuditAsync(hostCtx, graph);
            Assert.NotNull(res.EvidencePackFilePath);
            Assert.True(File.Exists(res.EvidencePackFilePath));
            if (File.Exists(res.EvidencePackFilePath))
            {
                File.Delete(res.EvidencePackFilePath);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static SecurityComplianceEvidencePack ClonePack(SecurityComplianceEvidencePack source)
    {
        string json = JsonSerializer.Serialize(source);
        return JsonSerializer.Deserialize<SecurityComplianceEvidencePack>(json)!;
    }

    private static async Task<string> WritePackAsync(string dir, string name, SecurityComplianceEvidencePack pack)
    {
        string path = Path.Combine(dir, name);
        JsonSerializerOptions opts = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(pack, opts), Encoding.UTF8);
        return path;
    }

    private sealed class DummyLogWriter : IInterceptedLogWriter
    {
        public void Write(string categoryName, Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.ILogger logger, string messageTemplate, params object?[] properties)
        {
        }

        public void Write(string categoryName, Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.ILogger logger, Exception exception, string messageTemplate, params object?[] properties)
        {
        }
    }

    private sealed class ExtTestDbContext(DbContextOptions<ExtTestDbContext> options) : DbContext(options);

    private sealed class StubHostContext(IServiceProvider services) : ISecurityTestHostContext
    {
        public IServiceProvider Services { get; } = services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>();
        public HttpClient CreateClient() => new();
    }
}
