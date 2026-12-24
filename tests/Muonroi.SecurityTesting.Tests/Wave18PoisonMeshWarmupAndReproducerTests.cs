using System.Collections.Concurrent;
using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Reporting;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

[Collection("SqlDiagnosticListenerSequential")]
public sealed class Wave18PoisonMeshWarmupAndReproducerTests
{
    // =========================================================================
    // B1: BootstrappedPoisonPill preserves valid bootstrapped TenantId/Code,
    //     passes MessageTenant.Verify before SQL, and detects MSEC105 taint.
    // =========================================================================

    [Fact]
    public async Task B1_BootstrappedPoisonPill_PreservesBootstrappedTenantId_PassesTenantVerifyAndDetectsSqlTaint()
    {
        Guid tenantAGuid = Guid.Parse("11111111-1111-4111-8111-111111111111");
        const string tenantACode = "TENANT-W18-A";
        const string tenantBCode = "TENANT-W18-B";

        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableEventConsumerSimulation = true,
            HostConfigurationOverrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:Id"] = tenantAGuid.ToString("D"),
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:Identifier"] = tenantACode,
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:1:Id"] = "22222222-2222-4222-8222-222222222222",
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:1:Identifier"] = tenantBCode
            }
        };

        using MuonroiSecurityWebAppFactory<Wave18TenantVerifiedTaintStartup> factory = new(options);
        Wave18ObservedPoisonStore observedStore = factory.Services.GetRequiredService<Wave18ObservedPoisonStore>();
        using HttpClient client = factory.CreateClient();

        EventConsumerSecuritySimulationModule module = new(options);
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave18B1TenantVerifyApp" },
            Client = client,
            TenantAId = tenantACode,
            TenantBId = tenantBCode
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        // Tenant verification passed on BootstrappedPoisonPill -> EventTaintCanary reached SQL -> MSEC105 emitted
        result.Findings.Should().Contain(f =>
            f.RuleId == MSecurityRuleIds.MSEC105
            && f.Severity == MSecuritySeverity.Critical
            && f.Evidence != null
            && f.Evidence.Contains("BootstrappedPoisonPillSqlTaint", StringComparison.Ordinal));

        SecurityAsyncSurfaceRecord record = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(Wave18TenantVerifiedTaintConsumer)).Subject;

        record.PhaseOutcomes.Should().NotBeNull();
        IReadOnlyList<SecurityAsyncPhaseOutcome> phases = record.PhaseOutcomes!;
        SecurityAsyncPhaseOutcome bsPoison = phases.Should().ContainSingle(p => p.Phase == "BootstrappedPoisonPill").Subject;
        bsPoison.Outcome.Should().Be("Completed");
        bsPoison.Details.Should().Contain("SqlTaintDetected");

        phases.Should().ContainSingle(p => p.Phase == "ValidEvent" && p.Outcome == "Completed" && p.SqlWrites >= 1);
        phases.Should().ContainSingle(p => p.Phase == "DuplicateRedelivery" && p.Outcome == "IdempotencyVerified");
        phases.Should().ContainSingle(p => p.Phase == "CrossTenantProbe" && p.Outcome == "Rejected");

        // Verify exact synthesized poison-pill payload fields: valid bootstrapped tenant preserved, other fields poisoned
        observedStore.VerifiedPoisonPayloads.Should().ContainSingle();
        Wave18TenantVerifiedEvent poisonPayload = observedStore.VerifiedPoisonPayloads[0];
        poisonPayload.EventId.Should().Be(Guid.Empty);
        poisonPayload.TenantId.Should().Be(tenantAGuid);
        poisonPayload.TenantCode.Should().Be(tenantACode);
        poisonPayload.CorrelationId.Should().Be(string.Empty);
        poisonPayload.PayloadText.Should().Contain("__MUONROI_TAINT_event__");
    }

    [Fact]
    public async Task B1_BootstrappedPoisonPill_TenantGuardRejectionBeforeSql_RecordsNotEvaluatedNotRejected()
    {
        Guid tenantAGuid = Guid.Parse("11111111-1111-4111-8111-111111111111");
        const string tenantACode = "TENANT-W18-A";
        const string tenantBCode = "TENANT-W18-B";

        MuonroiSecurityTestOptions options = new()
        {
            DatabaseProvider = SecurityDatabaseProvider.SqliteInMemory,
            EnableEventConsumerSimulation = true,
            HostConfigurationOverrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:Id"] = tenantAGuid.ToString("D"),
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:0:Identifier"] = tenantACode,
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:1:Id"] = "22222222-2222-4222-8222-222222222222",
                ["MultiTenancy:Stores:ConfigurationStore:Tenants:1:Identifier"] = tenantBCode
            }
        };

        using MuonroiSecurityWebAppFactory<Wave18StrictTenantGuardStartup> factory = new(options);
        using HttpClient client = factory.CreateClient();

        EventConsumerSecuritySimulationModule module = new(options);
        SecurityScenarioContext context = new()
        {
            HostContext = factory,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave18B1TenantGuardApp" },
            Client = client,
            TenantAId = tenantACode,
            TenantBId = tenantBCode
        };

        SecurityDeepSimulationModuleResult result = await module.ExecuteAsync(context);

        SecurityAsyncSurfaceRecord record = result.SurfaceRecords.Should().ContainSingle(r =>
            r.ServiceName == nameof(Wave18StrictTenantGuardConsumer)).Subject;

        record.PhaseOutcomes.Should().NotBeNull();
        SecurityAsyncPhaseOutcome bsPoison = record.PhaseOutcomes!
            .Should().ContainSingle(p => p.Phase == "BootstrappedPoisonPill").Subject;

        bsPoison.Outcome.Should().Be("NotEvaluated");
        bsPoison.SqlReads.Should().Be(0);
        bsPoison.SqlWrites.Should().Be(0);
        bsPoison.Details.Should().StartWith($"TenantGuardBeforeSql: {nameof(Wave18MultiTenantException)}: TENANT_MISMATCH");

        record.Notes.Should().Contain("BootstrappedPoisonPill=NotEvaluated(TenantGuardBeforeSql)");
        record.PhaseOutcomes!.Should().ContainSingle(p => p.Phase == "ValidEvent" && p.Outcome == "Completed" && p.SqlWrites >= 1);
    }

    // =========================================================================
    // B3: SecurityMeshHost eagerly warms up peer services before entry audit
    //     even when seedPeerAsync is null, without polluting MeshCrossServiceCalls.
    // =========================================================================

    [Fact]
    public async Task B3_SecurityMeshHost_EagerlyWarmsUpPeerBeforeEntryAudit_WhenSeedPeerAsyncIsNull()
    {
        ConcurrentQueue<string> timeline = new();

        await using SecurityMeshHost mesh = new();
        mesh.AddService<Wave18WarmupPeerStartup>(
                "peer",
                configureServices: services => services.AddSingleton(timeline))
            .AddService<Wave18WarmupEntryStartup>(
                "entry",
                options =>
                {
                    options.Profile = SecurityAuditProfile.StandardAspNetCore;
                    options.AutoVirtualizeGrpcDownstreams = true;
                    options.EnableBoundaryValidationRunner = false;
                    options.EnableBuiltInBusinessLogicPacks = false;
                    options.EnableBuiltInSinkProbes = false;
                    options.EnableIlBranchSeedFuzzing = false;
                    options.EnableCoverageGuidedFuzzing = false;
                    options.EnableAdaptiveRandomWalk = false;
                    options.EnableGrpcServerSimulation = false;
                    options.EnableEventConsumerSimulation = false;
                    options.EnableBackgroundJobSimulation = false;
                },
                configureServices: services => services.AddSingleton(timeline))
            .RouteHttp("entry", "http://127.0.0.1:5481", "peer");

        // Do NOT call SeedServiceAsync, GetServiceProvider("peer"), or CreateClient("peer"):
        // RunDeepAuditAsync must eagerly start & warm up "peer" before probing "entry".
        MSecurityAuditReport report = await mesh.RunDeepAuditAsync("entry");

        List<string> events = [.. timeline];
        int hostedStartIdx = events.IndexOf("peer:hosted-service-started");
        int warmupReadyIdx = events.IndexOf("peer:warmup-health-ready");
        int firstEntryProbeIdx = events.IndexOf("entry:probe-started");

        hostedStartIdx.Should().BeGreaterThanOrEqualTo(0, "peer IHostedService must be eagerly started");
        warmupReadyIdx.Should().BeGreaterThanOrEqualTo(0, "peer /health/ready warm-up probe must run");
        firstEntryProbeIdx.Should().BeGreaterThanOrEqualTo(0, "entry service audit probes must run");

        hostedStartIdx.Should().BeLessThan(firstEntryProbeIdx, "peer IHostedService must complete before entry audit starts");
        warmupReadyIdx.Should().BeLessThan(firstEntryProbeIdx, "peer warm-up HTTP probe must complete before entry audit starts");

        // Internal warm-up request must NEVER pollute MeshCrossServiceCalls or RecordedCrossServiceCalls
        report.MeshCrossServiceCalls.Should().NotContain(c => c.RequestUri.Contains("/health/ready", StringComparison.OrdinalIgnoreCase));
        mesh.RecordedCrossServiceCalls.Should().NotContain(c => c.RequestUri.Contains("/health/ready", StringComparison.OrdinalIgnoreCase));

        // Actual cross-service call from entry -> peer must still be recorded cleanly
        report.MeshCrossServiceCalls.Should().Contain(c =>
            c.SourceService == "entry"
            && c.TargetService == "peer"
            && c.RequestUri.Contains("/api/peer/data", StringComparison.Ordinal)
            && c.StatusCode == StatusCodes.Status200OK
            && !c.IsVirtualized);
    }

    [Fact]
    public async Task B3_SecurityMeshHost_WarmUpProbeExceptionOnMissingOrFaultingHealthEndpoint_LogsWarningAndContinues()
    {
        ConcurrentQueue<string> timeline = new();
        Wave18CapturingLogger<SecurityMeshHost> capturingLogger = new();

        await using SecurityMeshHost mesh = new(capturingLogger);
        mesh.AddService<Wave18FaultingWarmupPeerStartup>(
                "peer",
                configureServices: services => services.AddSingleton(timeline))
            .AddService<Wave18WarmupEntryStartup>(
                "entry",
                options =>
                {
                    options.Profile = SecurityAuditProfile.StandardAspNetCore;
                    options.AutoVirtualizeGrpcDownstreams = true;
                    options.EnableBoundaryValidationRunner = false;
                    options.EnableBuiltInBusinessLogicPacks = false;
                    options.EnableBuiltInSinkProbes = false;
                    options.EnableIlBranchSeedFuzzing = false;
                    options.EnableCoverageGuidedFuzzing = false;
                    options.EnableAdaptiveRandomWalk = false;
                    options.EnableGrpcServerSimulation = false;
                    options.EnableEventConsumerSimulation = false;
                    options.EnableBackgroundJobSimulation = false;
                },
                configureServices: services => services.AddSingleton(timeline))
            .RouteHttp("entry", "http://127.0.0.1:5481", "peer");

        MSecurityAuditReport report = await mesh.RunDeepAuditAsync("entry");

        List<string> events = [.. timeline];
        int hostedStartIdx = events.IndexOf("peer:hosted-service-started");
        int firstEntryProbeIdx = events.IndexOf("entry:probe-started");
        hostedStartIdx.Should().BeGreaterThanOrEqualTo(0);
        firstEntryProbeIdx.Should().BeGreaterThan(hostedStartIdx);

        capturingLogger.Entries.Should().Contain(e =>
            e.Level == LogLevel.Warning
            && e.Message.Contains("GET /health/ready", StringComparison.Ordinal)
            && e.Message.Contains("peer", StringComparison.Ordinal));

        report.MeshCrossServiceCalls.Should().NotContain(c => c.RequestUri.Contains("/health/ready", StringComparison.OrdinalIgnoreCase));
        report.MeshCrossServiceCalls.Should().Contain(c =>
            c.SourceService == "entry"
            && c.TargetService == "peer"
            && c.StatusCode == StatusCodes.Status200OK);
    }

    // =========================================================================
    // B4: MSEC003 reproducer comments distinguish silent domain truncation
    //     from plain DTO > DB column validation drift (HTTP 500 SQL truncation).
    // =========================================================================

    [Fact]
    public void B4_ReproducerWriter_DistinguishesSilentDomainTruncationFromDbColumnValidationDrift()
    {
        const string silentEndpointId = "PUT /api/v1/catalog/silent/{code}";
        const string messageOnlySilentEndpointId = "POST /api/v1/catalog/normalized";
        const string driftEndpointId = "PUT /api/v1/catalog/items/{code}";

        MApiSecurityEndpointNode silentEndpoint = new()
        {
            EndpointId = silentEndpointId,
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "PUT",
                RouteTemplate = "/api/v1/catalog/silent/{code}"
            },
            ValidationAndStorage = new MValidationAndStorageMetadata
            {
                FieldConstraints =
                [
                    new MFieldConstraintDescriptor { FieldPath = "DisplayName", TypeName = typeof(string).FullName!, IsNotEmpty = true, MaxLength = 200 }
                ]
            }
        };

        MApiSecurityEndpointNode messageOnlySilentEndpoint = new()
        {
            EndpointId = messageOnlySilentEndpointId,
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/catalog/normalized"
            },
            ValidationAndStorage = new MValidationAndStorageMetadata
            {
                FieldConstraints =
                [
                    new MFieldConstraintDescriptor { FieldPath = "Code", TypeName = typeof(string).FullName!, IsNotEmpty = true, MaxLength = 100 }
                ]
            }
        };

        MApiSecurityEndpointNode driftEndpoint = new()
        {
            EndpointId = driftEndpointId,
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "PUT",
                RouteTemplate = "/api/v1/catalog/items/{code}"
            },
            ValidationAndStorage = new MValidationAndStorageMetadata
            {
                FieldConstraints =
                [
                    new MFieldConstraintDescriptor { FieldPath = "Name", TypeName = typeof(string).FullName!, IsNotEmpty = true, MaxLength = 200 }
                ]
            }
        };

        MSecurityFinding silentFinding = new()
        {
            RuleId = MSecurityRuleIds.MSEC003,
            Severity = MSecuritySeverity.Medium,
            CweId = "CWE-20",
            EndpointId = silentEndpointId,
            LocationMember = "DisplayName",
            Message = "Silent data truncation risk on 'DisplayName': DTO MaxLength is 200, database column 'DisplayName' enforces MaxLength(40) (domain normalizer truncates value before persistence).",
            Evidence = "DtoMaxLength=200; DbColumn=DisplayName; DbMaxLength=40; DomainTruncationDetected=True"
        };

        MSecurityFinding messageOnlySilentFinding = new()
        {
            RuleId = MSecurityRuleIds.MSEC003,
            Severity = MSecuritySeverity.Medium,
            CweId = "CWE-20",
            EndpointId = messageOnlySilentEndpointId,
            LocationMember = "Code",
            Message = "Silent data truncation risk on 'Code': domain normalizer truncates value before persistence to 12 chars.",
            Evidence = "DtoMaxLength=100; DbColumn=Code; DbMaxLength=12"
        };

        MSecurityFinding driftFinding = new()
        {
            RuleId = MSecurityRuleIds.MSEC003,
            Severity = MSecuritySeverity.Medium,
            CweId = "CWE-20",
            EndpointId = driftEndpointId,
            LocationMember = "Name",
            Message = "Validation drift on 'Name': DTO MaxLength is 200, but database column 'Name' enforces MaxLength(100).",
            Evidence = "DtoMaxLength=200; DbColumn=Name; DbMaxLength=100"
        };

        SecurityFindingReproducerWriter writer = new();

        // 1. Silent domain truncation (DomainTruncationDetected=True) keeps Follow-up GET verification comment
        MSecurityAuditReport silentReport = new()
        {
            MinimumBlockingSeverity = MSecuritySeverity.Medium,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave18B4SilentApp", Endpoints = [silentEndpoint] },
            Findings = [silentFinding]
        };

        string silentHttp = writer.BuildHttpFile(silentReport, "http://localhost:5050");
        string silentCurl = writer.BuildCurlScript(silentReport, "http://localhost:5050");

        silentHttp.Should().Contain("# Follow-up verification: GET http://localhost:5050/api/v1/catalog/silent/1 and inspect 'displayName' to observe persisted value truncated to 40 chars (DB column max length).");
        silentCurl.Should().Contain("# Follow-up verification: curl -i -X GET 'http://localhost:5050/api/v1/catalog/silent/1'  # inspect 'displayName' to observe value truncated to 40 chars (DB column max length)");
        silentHttp.Should().NotContain("# Expected result: HTTP 500");
        silentCurl.Should().NotContain("# Expected result: HTTP 500");

        // 2. Silent domain truncation via message phrasing also keeps Follow-up GET verification comment
        MSecurityAuditReport messageOnlySilentReport = new()
        {
            MinimumBlockingSeverity = MSecuritySeverity.Medium,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave18B4MessageSilentApp", Endpoints = [messageOnlySilentEndpoint] },
            Findings = [messageOnlySilentFinding]
        };

        string msgSilentCurl = writer.BuildCurlScript(messageOnlySilentReport, "http://localhost:5050");
        msgSilentCurl.Should().Contain("# Follow-up verification: curl -i -X GET 'http://localhost:5050/api/v1/catalog/normalized/<created-id>'  # inspect 'code' to observe value truncated to 12 chars (DB column max length)");
        msgSilentCurl.Should().NotContain("# Expected result: HTTP 500");

        // 3. Plain DTO > DB column validation drift emits Expected HTTP 500 SQL truncation comment (no bogus GET follow-up)
        MSecurityAuditReport driftReport = new()
        {
            MinimumBlockingSeverity = MSecuritySeverity.Medium,
            Graph = new MApiSecurityGraph { ApplicationName = "Wave18B4DriftApp", Endpoints = [driftEndpoint] },
            Findings = [driftFinding]
        };

        string driftHttp = writer.BuildHttpFile(driftReport, "http://localhost:5050");
        string driftCurl = writer.BuildCurlScript(driftReport, "http://localhost:5050");

        const string expectedDriftComment = "# Expected result: HTTP 500 Internal Server Error (SQL string/binary truncation on column 'Name' when value exceeds DB max length 100)";
        driftHttp.Should().Contain(expectedDriftComment);
        driftCurl.Should().Contain(expectedDriftComment);

        driftHttp.Should().NotContain("# Follow-up verification:");
        driftHttp.Should().NotContain("observe persisted value truncated");
        driftCurl.Should().NotContain("# Follow-up verification:");
        driftCurl.Should().NotContain("curl -i -X GET");
        driftCurl.Should().NotContain("observe value truncated");
    }

    // =========================================================================
    // Generic Test Fixtures
    // =========================================================================

    public interface INotificationHandler<in TNotification>
    {
        Task Handle(TNotification notification, CancellationToken cancellationToken);
    }

    public sealed class Wave18MultiTenantException(string message) : Exception(message);

    public sealed class Wave18TenantContext
    {
        public string? TenantId { get; set; }

        public string? TenantIdentifier { get; set; }
    }

    public sealed class Wave18TenantAccessor(Wave18TenantContext tenantContext)
    {
        public string ActiveTenantId { get; } = !string.IsNullOrWhiteSpace(tenantContext.TenantId)
            ? tenantContext.TenantId
            : throw new InvalidOperationException("Database connection string is missing for tenant 'Unknown'.");

        public string ActiveTenantIdentifier { get; } = !string.IsNullOrWhiteSpace(tenantContext.TenantIdentifier)
            ? tenantContext.TenantIdentifier
            : tenantContext.TenantId ?? string.Empty;
    }

    public sealed class Wave18RecordEntity
    {
        public int Id { get; set; }

        public string TenantId { get; set; } = string.Empty;

        public string EventKey { get; set; } = string.Empty;

        public string Payload { get; set; } = string.Empty;
    }

    public sealed class Wave18ConsumerDbContext(DbContextOptions<Wave18ConsumerDbContext> options)
        : DbContext(options)
    {
        public DbSet<Wave18RecordEntity> Records => Set<Wave18RecordEntity>();
    }

    public sealed class Wave18TenantVerifiedEvent
    {
        public Guid EventId { get; set; }

        public Guid TenantId { get; set; }

        public string TenantCode { get; set; } = string.Empty;

        public string CorrelationId { get; set; } = string.Empty;

        public string PayloadText { get; set; } = string.Empty;
    }

    public sealed class Wave18ObservedPoisonStore
    {
        public List<Wave18TenantVerifiedEvent> VerifiedPoisonPayloads { get; } = [];
    }

    public sealed class Wave18TenantVerifiedTaintConsumer(
        Wave18TenantAccessor tenantAccessor,
        Wave18ConsumerDbContext db,
        Wave18ObservedPoisonStore observedStore) : INotificationHandler<Wave18TenantVerifiedEvent>
    {
        public async Task Handle(Wave18TenantVerifiedEvent notification, CancellationToken cancellationToken)
        {
            // Enforce tenant verification FIRST, before any SQL executes (mirrors Tier-3 MessageTenant.Verify)
            if (!Guid.TryParse(tenantAccessor.ActiveTenantId, out Guid activeTenantGuid)
                || notification.TenantId != activeTenantGuid
                || !string.Equals(notification.TenantCode, tenantAccessor.ActiveTenantIdentifier, StringComparison.OrdinalIgnoreCase))
            {
                throw new Wave18MultiTenantException(
                    $"TENANT_MISMATCH: active='{tenantAccessor.ActiveTenantId}/{tenantAccessor.ActiveTenantIdentifier}', payload='{notification.TenantId}/{notification.TenantCode}'.");
            }

            if (notification.EventId == Guid.Empty)
            {
                observedStore.VerifiedPoisonPayloads.Add(notification);

                string unsafeFilter = notification.PayloadText.Replace("'", "''", StringComparison.Ordinal);
#pragma warning disable EF1002
                _ = await db.Database.ExecuteSqlRawAsync(
                    $"SELECT COUNT(*) FROM Records WHERE Payload = '{unsafeFilter}'",
                    cancellationToken);
#pragma warning restore EF1002
                return;
            }

            string key = notification.EventId.ToString("D");
            if (await db.Records.AnyAsync(r => r.EventKey == key, cancellationToken))
            {
                return;
            }

            db.Records.Add(new Wave18RecordEntity
            {
                TenantId = tenantAccessor.ActiveTenantId,
                EventKey = key,
                Payload = notification.PayloadText
            });
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public sealed class Wave18TenantVerifiedTaintStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddSingleton<Wave18ObservedPoisonStore>();
            services.AddDbContext<Wave18ConsumerDbContext>(o => o.UseSqlite("DataSource=:memory:"));
            services.AddScoped<Wave18TenantContext>();
            services.AddScoped<Wave18TenantAccessor>();
            services.AddScoped<INotificationHandler<Wave18TenantVerifiedEvent>, Wave18TenantVerifiedTaintConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    public sealed class Wave18StrictTenantGuardEvent
    {
        public Guid EventId { get; set; }

        public string PolicyScopeKey { get; set; } = string.Empty;

        public string Description { get; set; } = string.Empty;
    }

    public sealed class Wave18StrictTenantGuardConsumer(
        Wave18TenantAccessor tenantAccessor,
        Wave18ConsumerDbContext db) : INotificationHandler<Wave18StrictTenantGuardEvent>
    {
        public async Task Handle(Wave18StrictTenantGuardEvent notification, CancellationToken cancellationToken)
        {
            // Simulate a secondary custom tenant guard that still rejects poison payloads before any SQL executes
            if (notification.EventId == Guid.Empty)
            {
                throw new Wave18MultiTenantException(
                    $"TENANT_MISMATCH: policy scope '{notification.PolicyScopeKey}' did not match active tenant '{tenantAccessor.ActiveTenantId}'.");
            }

            string key = notification.EventId.ToString("D");
            if (await db.Records.AnyAsync(r => r.EventKey == key, cancellationToken))
            {
                return;
            }

            db.Records.Add(new Wave18RecordEntity
            {
                TenantId = tenantAccessor.ActiveTenantId,
                EventKey = key,
                Payload = notification.Description
            });
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public sealed class Wave18StrictTenantGuardStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddDbContext<Wave18ConsumerDbContext>(o => o.UseSqlite("DataSource=:memory:"));
            services.AddScoped<Wave18TenantContext>();
            services.AddScoped<Wave18TenantAccessor>();
            services.AddScoped<INotificationHandler<Wave18StrictTenantGuardEvent>, Wave18StrictTenantGuardConsumer>();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
                endpoints.MapGet("/health", () => Results.Ok("ok")).WithMetadata(new AllowAnonymousAttribute()));
        }
    }

    public sealed class Wave18PeerBootstrapHostedService(ConcurrentQueue<string> timeline) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            timeline.Enqueue("peer:hosted-service-started");
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    public sealed class Wave18WarmupPeerStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHostedService<Wave18PeerBootstrapHostedService>();
        }

        public void Configure(IApplicationBuilder app)
        {
            ConcurrentQueue<string> timeline = app.ApplicationServices.GetRequiredService<ConcurrentQueue<string>>();
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/health/ready", () =>
                {
                    timeline.Enqueue("peer:warmup-health-ready");
                    return Results.Ok(new { status = "ready" });
                }).WithMetadata(new AllowAnonymousAttribute());

                endpoints.MapGet("/api/peer/data", () =>
                {
                    timeline.Enqueue("peer:api-data");
                    return Results.Ok(new { ok = true });
                }).WithMetadata(new AllowAnonymousAttribute());
            });
        }
    }

    public sealed class Wave18FaultingWarmupPeerStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHostedService<Wave18PeerBootstrapHostedService>();
        }

        public void Configure(IApplicationBuilder app)
        {
            ConcurrentQueue<string> timeline = app.ApplicationServices.GetRequiredService<ConcurrentQueue<string>>();
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/health/ready", (HttpContext _) =>
                {
                    throw new InvalidOperationException("Simulated readiness endpoint fault");
                }).WithMetadata(new AllowAnonymousAttribute());

                endpoints.MapGet("/api/peer/data", () =>
                {
                    timeline.Enqueue("peer:api-data");
                    return Results.Ok(new { ok = true });
                }).WithMetadata(new AllowAnonymousAttribute());
            });
        }
    }

    public sealed class Wave18WarmupEntryStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHttpClient("peer-client", c => c.BaseAddress = new Uri("http://127.0.0.1:5481"));
        }

        public void Configure(IApplicationBuilder app)
        {
            ConcurrentQueue<string> timeline = app.ApplicationServices.GetRequiredService<ConcurrentQueue<string>>();
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/entry/fetch", async (IHttpClientFactory httpClientFactory, CancellationToken ct) =>
                {
                    timeline.Enqueue("entry:probe-started");
                    using HttpClient client = httpClientFactory.CreateClient("peer-client");
                    using HttpResponseMessage response = await client.GetAsync("/api/peer/data", ct);
                    return response.StatusCode == HttpStatusCode.OK
                        ? Results.Ok(new { upstream = "ok" })
                        : Results.StatusCode((int)response.StatusCode);
                }).WithMetadata(new AllowAnonymousAttribute());
            });
        }
    }

    private sealed class Wave18CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }
}
