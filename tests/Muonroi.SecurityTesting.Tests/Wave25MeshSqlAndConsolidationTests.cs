using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Wave 25 OSS verification tests covering:
/// 1. <see cref="SecurityMeshHost"/> per-hop peer SQL telemetry (<see cref="MeshHttpCallRecord.PeerSqlReadCount"/>,
///    <see cref="MeshHttpCallRecord.PeerSqlWriteCount"/>, <see cref="MeshHttpCallRecord.PeerSqlWriteTables"/>),
///    passive infrastructure table exclusion, DI registration of <see cref="SecurityMeshHost"/>, and
///    <see cref="SecurityMeshHost.GetCallsByCorrelationId"/>.
/// 2. <see cref="SecurityAuditOrchestrator.ConsolidateFindings"/> step (1c): merging static <c>MSEC003</c>
///    DTO-vs-DB MaxLength drift with runtime <c>MSEC003</c> <c>AboveDbColumnMaxLength</c> on the same
///    <c>(EndpointId, Field)</c> while preserving distinct fields.
/// 3. <see cref="SecurityAuditOrchestrator.ConsolidateFindings"/> step (1d): merging runtime <c>MSEC003</c>
///    JSON <c>TypeMismatch*</c> <c>NullReferenceException</c> into <c>MSEC111</c> <c>UnboundNullBodyCrash</c>
///    on the same <c>EndpointId</c> while preserving <c>NullRequiredField</c>, <c>OmittedRequiredField</c>,
///    <c>IntMaxPagination</c>, and non-<c>NullReferenceException</c> crashes as separate findings.
/// </summary>
public sealed class Wave25MeshSqlAndConsolidationTests
{
    // =========================================================================
    // 1. SecurityMeshHost Peer SQL Telemetry & Correlation Lookup
    // =========================================================================

    [Fact]
    public async Task MeshHost_CapturesPeerSqlReadsAndBusinessWrites_ExcludesPassiveInfraTables_AndResolvesByCorrelationId()
    {
        using SqliteConnection sharedPeerConnection = new("DataSource=:memory:");
        await sharedPeerConnection.OpenAsync();

        await using SecurityMeshHost mesh = new();
        mesh.AddService<Wave25GatewayStartup>(
                "gateway",
                configureOptions: static o => o.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault)
            .AddService<Wave25LedgerPeerStartup>(
                "ledger-peer",
                configureOptions: static o => o.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
                configureServices: services =>
                {
                    services.AddSingleton(sharedPeerConnection);
                    services.AddDbContext<Wave25LedgerDbContext>((sp, opts) =>
                        opts.UseSqlite(sp.GetRequiredService<SqliteConnection>()));
                })
            .RouteHttp("gateway", "https://ledger.internal", "ledger-peer");

        // Verify SecurityMeshHost is registered in each mesh service's DI container.
        SecurityMeshHost? resolvedFromGateway = mesh.GetServiceProvider("gateway").GetService<SecurityMeshHost>();
        resolvedFromGateway.Should().BeSameAs(mesh);

        // Seed peer SQLite schema and initial business row directly (outside any mesh HTTP hop).
        await mesh.SeedServiceAsync("ledger-peer", static async (sp, ct) =>
        {
            using IServiceScope scope = sp.CreateScope();
            Wave25LedgerDbContext db = scope.ServiceProvider.GetRequiredService<Wave25LedgerDbContext>();
            await db.Database.EnsureCreatedAsync(ct);
            db.Invoices.Add(new Wave25InvoiceEntity { Id = 1, Status = "Draft", Amount = 100m });
            await db.SaveChangesAsync(ct);
        });

        using HttpClient gatewayClient = mesh.CreateClient("gateway");

        // Hop 1: Peer performs SELECT on Invoices + UPDATE on Invoices + INSERT into AuditLogs (passive infra).
        const string corrUpdate = "corr-wave25-update-001";
        using (HttpRequestMessage req1 = new(HttpMethod.Post, "/api/gateway/approve/1"))
        {
            req1.Headers.TryAddWithoutValidation("X-Correlation-Id", corrUpdate);
            using HttpResponseMessage resp1 = await gatewayClient.SendAsync(req1);
            resp1.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        }

        // Hop 2: Peer performs SELECT on Invoices + INSERT into AuditLogs ONLY (no business write).
        const string corrAuditOnly = "corr-wave25-audit-002";
        using (HttpRequestMessage req2 = new(HttpMethod.Get, "/api/gateway/inspect/1"))
        {
            req2.Headers.TryAddWithoutValidation("X-Correlation-Id", corrAuditOnly);
            using HttpResponseMessage resp2 = await gatewayClient.SendAsync(req2);
            resp2.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        }

        // Null / whitespace correlation lookup must return empty safely.
        mesh.GetCallsByCorrelationId(null).Should().BeEmpty();
        mesh.GetCallsByCorrelationId("   ").Should().BeEmpty();
        mesh.GetCallsByCorrelationId("non-existent-id").Should().BeEmpty();

        // Lookup by correlation ID (case-insensitive) for Hop 1.
        IReadOnlyList<MeshHttpCallRecord> updateHops = mesh.GetCallsByCorrelationId(corrUpdate.ToUpperInvariant());
        MeshHttpCallRecord updateHop = updateHops.Should().ContainSingle().Subject;
        updateHop.SourceService.Should().Be("gateway");
        updateHop.TargetService.Should().Be("ledger-peer");
        updateHop.StatusCode.Should().Be(StatusCodes.Status200OK);
        updateHop.PeerSqlReadCount.Should().BeGreaterThanOrEqualTo(1, "peer executed a SELECT on Invoices");
        updateHop.PeerSqlWriteCount.Should().Be(1, "only the UPDATE on Invoices counts; INSERT into AuditLogs must be excluded");
        updateHop.PeerSqlWriteTables.Should().NotBeNull();
        updateHop.PeerSqlWriteTables.Should().Equal(["Invoices"]);

        // Lookup by correlation ID for Hop 2 (SELECT + passive AuditLogs write only).
        IReadOnlyList<MeshHttpCallRecord> auditOnlyHops = mesh.GetCallsByCorrelationId(corrAuditOnly);
        MeshHttpCallRecord auditOnlyHop = auditOnlyHops.Should().ContainSingle().Subject;
        auditOnlyHop.StatusCode.Should().Be(StatusCodes.Status200OK);
        auditOnlyHop.PeerSqlReadCount.Should().BeGreaterThanOrEqualTo(1, "peer executed a SELECT on Invoices");
        auditOnlyHop.PeerSqlWriteCount.Should().Be(0, "passive AuditLogs write must be excluded from substantive peer SQL writes");
        auditOnlyHop.PeerSqlWriteTables.Should().BeNull("PeerSqlWriteTables must be null when no substantive writes occurred");

        // Passive infrastructure classifier unit assertions (schema-qualified & case-insensitive).
        SecurityMeshHost.IsPassiveInfrastructureTable("[dbo].[AuditLogs]").Should().BeTrue();
        SecurityMeshHost.IsPassiveInfrastructureTable("public.__EFMigrationsHistory").Should().BeTrue();
        SecurityMeshHost.IsPassiveInfrastructureTable("cap.published").Should().BeTrue();
        SecurityMeshHost.IsPassiveInfrastructureTable("tcis_bus_messages").Should().BeTrue();
        SecurityMeshHost.IsPassiveInfrastructureTable("dbo.SystemLogs").Should().BeTrue();
        SecurityMeshHost.IsPassiveInfrastructureTable("dbo.OutboxMessages").Should().BeTrue();
        SecurityMeshHost.IsPassiveInfrastructureTable("dbo.Hangfire_Job").Should().BeTrue();
        SecurityMeshHost.IsPassiveInfrastructureTable("dbo.Invoices").Should().BeFalse();
        SecurityMeshHost.IsPassiveInfrastructureTable("Orders").Should().BeFalse();
    }

    [Fact]
    public async Task MeshHost_CapturesPeerSqlReferencedIds_ForEntityGuids_AndSkipsSensitivePasswordAndTokenParameters()
    {
        Guid targetAccountId = Guid.Parse("aaaaaaaa-2601-4601-8601-260100000001");
        Guid secretPasswordGuid = Guid.Parse("bbbbbbbb-2601-4601-8601-260100000002");
        Guid secretTokenGuid = Guid.Parse("cccccccc-2601-4601-8601-260100000003");
        Guid passiveAuditRefId = Guid.Parse("dddddddd-2601-4601-8601-260100000004");

        using SqliteConnection sharedPeerConnection = new("DataSource=:memory:");
        await sharedPeerConnection.OpenAsync();

        await using SecurityMeshHost mesh = new();
        mesh.AddService<Wave26AccountGatewayStartup>(
                "account-gateway",
                configureOptions: static o => o.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault)
            .AddService<Wave26AccountPeerStartup>(
                "account-peer",
                configureOptions: static o => o.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
                configureServices: services =>
                {
                    services.AddSingleton(sharedPeerConnection);
                    services.AddDbContext<Wave26AccountDbContext>((sp, opts) =>
                        opts.UseSqlite(sp.GetRequiredService<SqliteConnection>()));
                })
            .RouteHttp("account-gateway", "https://accounts.internal", "account-peer");

        await mesh.SeedServiceAsync("account-peer", async (sp, ct) =>
        {
            using IServiceScope scope = sp.CreateScope();
            Wave26AccountDbContext db = scope.ServiceProvider.GetRequiredService<Wave26AccountDbContext>();
            await db.Database.EnsureCreatedAsync(ct);
            db.Accounts.Add(new Wave26AccountEntity
            {
                Id = targetAccountId,
                DisplayName = "Disposable A",
                Status = "Active"
            });
            await db.SaveChangesAsync(ct);
        });

        using HttpClient gatewayClient = mesh.CreateClient("account-gateway");
        const string corrId = "corr-wave26-sql-ids-001";
        using (HttpRequestMessage req = new(
            HttpMethod.Post,
            $"/api/account-gateway/touch/{targetAccountId:D}?pwd={secretPasswordGuid:D}&tok={secretTokenGuid:D}&audit={passiveAuditRefId:D}"))
        {
            req.Headers.TryAddWithoutValidation("X-Correlation-Id", corrId);
            using HttpResponseMessage resp = await gatewayClient.SendAsync(req);
            resp.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
        }

        IReadOnlyList<MeshHttpCallRecord> hops = mesh.GetCallsByCorrelationId(corrId);
        MeshHttpCallRecord hop = hops.Should().ContainSingle().Subject;
        hop.PeerSqlReadCount.Should().BeGreaterThanOrEqualTo(1);
        hop.PeerSqlWriteCount.Should().Be(1);
        hop.PeerSqlWriteTables.Should().Equal(["Accounts"]);
        hop.PeerSqlReferencedIds.Should().NotBeNull();
        hop.PeerSqlReferencedIds.Should().Contain(targetAccountId.ToString("D"));
        hop.PeerSqlReferencedIds.Should().NotContain(secretPasswordGuid.ToString("D"), "password parameters must never be extracted");
        hop.PeerSqlReferencedIds.Should().NotContain(secretTokenGuid.ToString("D"), "token parameters must never be extracted");
        hop.PeerSqlReferencedIds.Should().NotContain(passiveAuditRefId.ToString("D"), "passive infrastructure table IDs must be excluded");
    }

    // =========================================================================
    // 2. ConsolidateFindings (1c): Static MSEC003 Drift + Runtime AboveDbColumnMaxLength
    // =========================================================================

    [Fact]
    public void ConsolidateFindings_MergesStaticDtoDbMaxLengthDrift_IntoRuntimeAboveDbColumnMaxLength_ForSameField_AndPreservesOtherFields()
    {
        const string endpointId = "POST /api/v1/customers";

        MSecurityFinding staticNoteDrift = new()
        {
            RuleId = MSecurityRuleIds.MSEC003,
            Severity = MSecuritySeverity.High,
            OwaspApiCategory = "API4:2023",
            OwaspTop10Category = "A10:2025",
            CweId = "CWE-20",
            EndpointId = endpointId,
            LocationType = "CreateCustomerRequest",
            LocationMember = "Note",
            Message = "Validation drift on 'Note': DTO MaxLength is unbounded, but database column 'Note' enforces MaxLength(50).",
            Evidence = "DtoMaxLength=unbounded; DbColumn=Note; DbMaxLength=50",
            IsRuntimeFinding = false
        };

        MSecurityFinding runtimeNoteOverflow = new()
        {
            RuleId = MSecurityRuleIds.MSEC003,
            Severity = MSecuritySeverity.Medium,
            OwaspApiCategory = "API4:2023",
            OwaspTop10Category = "A10:2025",
            CweId = "CWE-20",
            EndpointId = endpointId,
            LocationType = "CustomersController",
            LocationMember = "Note",
            Message = "Boundary mutation 'AboveDbColumnMaxLength' on 'Note' caused HTTP 500 (InternalServerError) at 'POST /api/v1/customers'.",
            Evidence = "ProbeId=msec-p1; Cause=ApplicationUnhandledError; Field=Note; Mutation=AboveDbColumnMaxLength; Payload={\"note\":\"AAAA...\"}; TraceId=trace-note-001; ServerException=DbUpdateException: String or binary data would be truncated",
            IsRuntimeFinding = true
        };

        // Distinct field on the same endpoint (static only): MUST remain separate.
        MSecurityFinding staticCodeDrift = new()
        {
            RuleId = MSecurityRuleIds.MSEC003,
            Severity = MSecuritySeverity.Medium,
            OwaspApiCategory = "API4:2023",
            OwaspTop10Category = "A10:2025",
            CweId = "CWE-20",
            EndpointId = endpointId,
            LocationType = "CreateCustomerRequest",
            LocationMember = "CustomerCode",
            Message = "Validation drift on 'CustomerCode': DTO MaxLength is 100, but database column 'CustomerCode' enforces MaxLength(20).",
            Evidence = "DtoMaxLength=100; DbColumn=CustomerCode; DbMaxLength=20",
            IsRuntimeFinding = false
        };

        // Another distinct field on the same endpoint (runtime only, same DbUpdateException): MUST remain separate.
        MSecurityFinding runtimeAddressOverflow = new()
        {
            RuleId = MSecurityRuleIds.MSEC003,
            Severity = MSecuritySeverity.Medium,
            OwaspApiCategory = "API4:2023",
            OwaspTop10Category = "A10:2025",
            CweId = "CWE-20",
            EndpointId = endpointId,
            LocationType = "CustomersController",
            LocationMember = "Address",
            Message = "Boundary mutation 'AboveDbColumnMaxLength' on 'Address' caused HTTP 500 (InternalServerError) at 'POST /api/v1/customers'.",
            Evidence = "ProbeId=msec-p2; Cause=ApplicationUnhandledError; Field=Address; Mutation=AboveDbColumnMaxLength; Payload={\"address\":\"BBBB...\"}; TraceId=trace-addr-002; ServerException=DbUpdateException: String or binary data would be truncated",
            IsRuntimeFinding = true
        };

        List<MSecurityFinding> findings =
        [
            staticNoteDrift,
            runtimeNoteOverflow,
            staticCodeDrift,
            runtimeAddressOverflow
        ];

        SecurityAuditOrchestrator.ConsolidateFindings(findings);

        // 4 input findings -> 3 surviving findings (Note static+runtime merged into 1; CustomerCode static & Address runtime preserved).
        findings.Should().HaveCount(3);
        findings.Should().NotContain(f => ReferenceEquals(f, staticNoteDrift));

        MSecurityFinding mergedNote = findings.Should().ContainSingle(f =>
            f.LocationMember == "Note").Subject;
        mergedNote.IsRuntimeFinding.Should().BeTrue();
        mergedNote.Severity.Should().Be(MSecuritySeverity.High, "severity must be upgraded to Max(static, runtime)");
        mergedNote.Message.Should().Contain("[Confirmed static DTO/DB drift: DtoMaxLength=unbounded, DbColumn=Note, DbMaxLength=50]");
        mergedNote.Evidence.Should().Contain("ProbeId=msec-p1");
        mergedNote.Evidence.Should().Contain("Payload={\"note\":\"AAAA...\"}");
        mergedNote.Evidence.Should().Contain("TraceId=trace-note-001");
        mergedNote.Evidence.Should().Contain("ServerException=DbUpdateException");
        mergedNote.Evidence.Should().Contain("StaticDriftEvidence=DtoMaxLength=unbounded; DbColumn=Note; DbMaxLength=50; RuntimeConfirmed=True");

        findings.Should().ContainSingle(f => ReferenceEquals(f, staticCodeDrift));
        findings.Should().ContainSingle(f => ReferenceEquals(f, runtimeAddressOverflow));
    }

    // =========================================================================
    // 3. ConsolidateFindings (1d): MSEC003 TypeMismatch* NRE -> MSEC111 UnboundNullBodyCrash
    // =========================================================================

    [Fact]
    public void ConsolidateFindings_MergesTypeMismatchNreIntoMsec111UnboundNullBodyCrash_AndPreservesDistinctRequiredFieldAndNonNreFindings()
    {
        const string endpointId = "POST /api/v1/bookings/confirm";

        MSecurityFinding msec111UnboundNullBody = new()
        {
            RuleId = MSecurityRuleIds.MSEC111,
            Severity = MSecuritySeverity.High,
            OwaspApiCategory = "API8:2023",
            OwaspTop10Category = "A10:2025",
            CweId = "CWE-476",
            EndpointId = endpointId,
            LocationType = "BookingsController",
            LocationMember = "Confirm",
            Message = "Action dereferences unbound null [FromBody] parameter without a null guard.",
            Evidence = "ProbeKind=UnboundNullBodyCrash; ControlNullStatus=500; ServerException=System.NullReferenceException",
            IsRuntimeFinding = true
        };

        // MUST be merged into MSEC111 (same root cause: malformed JSON Guid leaves [FromBody] null).
        MSecurityFinding typeMismatchGuidNre = new()
        {
            RuleId = MSecurityRuleIds.MSEC003,
            Severity = MSecuritySeverity.Medium,
            OwaspApiCategory = "API4:2023",
            OwaspTop10Category = "A10:2025",
            CweId = "CWE-20",
            EndpointId = endpointId,
            LocationType = "BookingsController",
            LocationMember = "BookingId",
            Message = "Boundary mutation 'TypeMismatchGuid' on 'BookingId' caused HTTP 500.",
            Evidence = "ProbeId=msec-tm1; Cause=ApplicationUnhandledError; Field=BookingId; Mutation=TypeMismatchGuid; TraceId=trace-tm-guid-01; ServerException=System.NullReferenceException: Object reference not set to an instance of an object.",
            IsRuntimeFinding = true
        };

        // MUST stay separate: NullRequiredField NRE is a distinct handler bug.
        MSecurityFinding nullRequiredFieldNre = new()
        {
            RuleId = MSecurityRuleIds.MSEC003,
            Severity = MSecuritySeverity.Medium,
            OwaspApiCategory = "API4:2023",
            OwaspTop10Category = "A10:2025",
            CweId = "CWE-20",
            EndpointId = endpointId,
            LocationType = "BookingsController",
            LocationMember = "CustomerEmail",
            Message = "Boundary mutation 'NullRequiredField' on 'CustomerEmail' caused HTTP 500.",
            Evidence = "ProbeId=msec-nrf1; Cause=ApplicationUnhandledError; Field=CustomerEmail; Mutation=NullRequiredField; TraceId=trace-nrf-02; ServerException=NullReferenceException",
            IsRuntimeFinding = true
        };

        // MUST stay separate: OmittedRequiredField NRE is a distinct handler bug.
        MSecurityFinding omittedRequiredFieldNre = new()
        {
            RuleId = MSecurityRuleIds.MSEC003,
            Severity = MSecuritySeverity.Medium,
            OwaspApiCategory = "API4:2023",
            OwaspTop10Category = "A10:2025",
            CweId = "CWE-20",
            EndpointId = endpointId,
            LocationType = "BookingsController",
            LocationMember = "ContactPhone",
            Message = "Boundary mutation 'OmittedRequiredField' on 'ContactPhone' caused HTTP 500.",
            Evidence = "ProbeId=msec-orf1; Cause=ApplicationUnhandledError; Field=ContactPhone; Mutation=OmittedRequiredField; TraceId=trace-orf-03; ServerException=NullReferenceException",
            IsRuntimeFinding = true
        };

        // MUST stay separate: non-NullReferenceException crash on TypeMismatchNumber is a distinct bug.
        MSecurityFinding typeMismatchNonNre = new()
        {
            RuleId = MSecurityRuleIds.MSEC003,
            Severity = MSecuritySeverity.Medium,
            OwaspApiCategory = "API4:2023",
            OwaspTop10Category = "A10:2025",
            CweId = "CWE-20",
            EndpointId = endpointId,
            LocationType = "BookingsController",
            LocationMember = "Quantity",
            Message = "Boundary mutation 'TypeMismatchNumber' on 'Quantity' caused HTTP 500.",
            Evidence = "ProbeId=msec-fmt1; Cause=ApplicationUnhandledError; Field=Quantity; Mutation=TypeMismatchNumber; TraceId=trace-fmt-04; ServerException=FormatException: Input string was not in a correct format.",
            IsRuntimeFinding = true
        };

        List<MSecurityFinding> findings =
        [
            msec111UnboundNullBody,
            typeMismatchGuidNre,
            nullRequiredFieldNre,
            omittedRequiredFieldNre,
            typeMismatchNonNre
        ];

        SecurityAuditOrchestrator.ConsolidateFindings(findings);

        // TypeMismatchGuid NRE merged into MSEC111; all 3 distinct MSEC003 findings remain separate!
        findings.Should().HaveCount(4);
        findings.Should().NotContain(f => ReferenceEquals(f, typeMismatchGuidNre));

        MSecurityFinding survivingMsec111 = findings.Should().ContainSingle(f =>
            f.RuleId == MSecurityRuleIds.MSEC111).Subject;
        survivingMsec111.Evidence.Should().Contain(
            "DeduplicatedBoundaryTrigger=MSEC003(Field=BookingId, Mutation=TypeMismatchGuid, TraceId=trace-tm-guid-01)");

        findings.Should().ContainSingle(f => ReferenceEquals(f, nullRequiredFieldNre));
        findings.Should().ContainSingle(f => ReferenceEquals(f, omittedRequiredFieldNre));
        findings.Should().ContainSingle(f => ReferenceEquals(f, typeMismatchNonNre));
    }

    // =========================================================================
    // Test Fixtures for Peer SQL Telemetry Test
    // =========================================================================

    private sealed class Wave25GatewayStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddHttpClient("ledger", static client =>
            {
                client.BaseAddress = new Uri("https://ledger.internal");
            });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/api/gateway/approve/{id:int}", async (HttpContext ctx, IHttpClientFactory factory, int id) =>
                {
                    using HttpClient client = factory.CreateClient("ledger");
                    using HttpResponseMessage response = await client.PostAsync($"/api/ledger/invoices/{id}/approve", content: null);
                    ctx.Response.StatusCode = (int)response.StatusCode;
                    await ctx.Response.WriteAsync(await response.Content.ReadAsStringAsync());
                });

                endpoints.MapGet("/api/gateway/inspect/{id:int}", async (HttpContext ctx, IHttpClientFactory factory, int id) =>
                {
                    using HttpClient client = factory.CreateClient("ledger");
                    using HttpResponseMessage response = await client.GetAsync($"/api/ledger/invoices/{id}/inspect");
                    ctx.Response.StatusCode = (int)response.StatusCode;
                    await ctx.Response.WriteAsync(await response.Content.ReadAsStringAsync());
                });
            });
        }
    }

    private sealed class Wave25LedgerPeerStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/api/ledger/invoices/{id:int}/approve", async (Wave25LedgerDbContext db, int id) =>
                {
                    Wave25InvoiceEntity? invoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == id);
                    if (invoice is null)
                    {
                        return Results.NotFound();
                    }

                    invoice.Status = "Approved";
                    db.AuditLogs.Add(new Wave25AuditLogEntity { Action = "Approve", Detail = $"Invoice {id}" });
                    await db.SaveChangesAsync();
                    return Results.Ok(new { invoice.Id, invoice.Status });
                });

                endpoints.MapGet("/api/ledger/invoices/{id:int}/inspect", async (Wave25LedgerDbContext db, int id) =>
                {
                    Wave25InvoiceEntity? invoice = await db.Invoices.AsNoTracking().FirstOrDefaultAsync(i => i.Id == id);
                    db.AuditLogs.Add(new Wave25AuditLogEntity { Action = "Inspect", Detail = $"Invoice {id}" });
                    await db.SaveChangesAsync();
                    return invoice is null ? Results.NotFound() : Results.Ok(new { invoice.Id, invoice.Status });
                });
            });
        }
    }

    private sealed class Wave25LedgerDbContext(DbContextOptions<Wave25LedgerDbContext> options) : DbContext(options)
    {
        public DbSet<Wave25InvoiceEntity> Invoices => Set<Wave25InvoiceEntity>();

        public DbSet<Wave25AuditLogEntity> AuditLogs => Set<Wave25AuditLogEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Wave25InvoiceEntity>(static e =>
            {
                e.ToTable("Invoices");
                e.HasKey(static x => x.Id);
            });

            modelBuilder.Entity<Wave25AuditLogEntity>(static e =>
            {
                e.ToTable("AuditLogs");
                e.HasKey(static x => x.Id);
            });
        }
    }

    private sealed class Wave25InvoiceEntity
    {
        public int Id { get; set; }

        public string Status { get; set; } = string.Empty;

        public decimal Amount { get; set; }
    }

    private sealed class Wave25AuditLogEntity
    {
        public int Id { get; set; }

        public string Action { get; set; } = string.Empty;

        public string Detail { get; set; } = string.Empty;
    }

    private sealed class Wave26AccountGatewayStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddHttpClient("accounts", static client =>
            {
                client.BaseAddress = new Uri("https://accounts.internal");
            });
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/api/account-gateway/touch/{id:guid}", async (HttpContext ctx, IHttpClientFactory factory, Guid id) =>
                {
                    using HttpClient client = factory.CreateClient("accounts");
                    string qs = ctx.Request.QueryString.HasValue ? ctx.Request.QueryString.Value : string.Empty;
                    using HttpResponseMessage response = await client.PostAsync($"/api/accounts/{id:D}/touch{qs}", content: null);
                    ctx.Response.StatusCode = (int)response.StatusCode;
                    await ctx.Response.WriteAsync(await response.Content.ReadAsStringAsync());
                });
            });
        }
    }

    private sealed class Wave26AccountPeerStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/api/accounts/{id:guid}/touch", async (HttpContext ctx, Wave26AccountDbContext db, Guid id) =>
                {
                    string pwd = ctx.Request.Query["pwd"].ToString();
                    string tok = ctx.Request.Query["tok"].ToString();
                    string auditRef = ctx.Request.Query["audit"].ToString();

                    Wave26AccountEntity? account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == id);
                    if (account is null)
                    {
                        return Results.NotFound();
                    }

                    // Execute a parameterized SQL update carrying both @userId and sensitive @passwordHash/@resetToken params.
                    await db.Database.ExecuteSqlRawAsync(
                        "UPDATE Accounts SET Status = 'Touched' WHERE Id = @userId AND @passwordHash <> '' AND @resetToken <> ''",
                        new SqliteParameter("@userId", id.ToString("D")),
                        new SqliteParameter("@passwordHash", pwd),
                        new SqliteParameter("@resetToken", tok));

                    // Execute a write against a passive AuditLogs table referencing auditRef (must be excluded from PeerSqlReferencedIds).
                    await db.Database.ExecuteSqlRawAsync(
                        "INSERT INTO AuditLogs (Action, Detail) VALUES ('Touch', @auditEntityId)",
                        new SqliteParameter("@auditEntityId", auditRef));

                    return Results.Ok(new { id });
                });
            });
        }
    }

    private sealed class Wave26AccountDbContext(DbContextOptions<Wave26AccountDbContext> options) : DbContext(options)
    {
        public DbSet<Wave26AccountEntity> Accounts => Set<Wave26AccountEntity>();

        public DbSet<Wave25AuditLogEntity> AuditLogs => Set<Wave25AuditLogEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Wave26AccountEntity>(static e =>
            {
                e.ToTable("Accounts");
                e.HasKey(static x => x.Id);
            });

            modelBuilder.Entity<Wave25AuditLogEntity>(static e =>
            {
                e.ToTable("AuditLogs");
                e.HasKey(static x => x.Id);
            });
        }
    }

    private sealed class Wave26AccountEntity
    {
        public Guid Id { get; set; }

        public string DisplayName { get; set; } = string.Empty;

        public string Status { get; set; } = string.Empty;
    }
}
