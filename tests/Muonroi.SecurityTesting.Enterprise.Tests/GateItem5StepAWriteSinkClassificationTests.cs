using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.Governance.Abstractions.License;
using Muonroi.Governance.License;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Extensions;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;
using Muonroi.SecurityTesting.Enterprise.Scenarios;
using Muonroi.SecurityTesting.Options;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Aspect 2 Gate item 5 Step (a): verifies that <see cref="SecurityProbeCaptureContext"/> and
/// <see cref="PrivilegeEscalationAndImpersonationPack"/> (<c>MSEC202</c>) classify SQL writes strictly
/// from SQL statement semantics + EF Core <see cref="DbContext"/> model structure + observed <c>SELECT</c>s
/// in the run (zero built-in table-name lists), with auditable <see cref="PassiveWriteReason"/> records.
/// </summary>
public sealed class GateItem5StepAWriteSinkClassificationTests
{
    private sealed class SinkAppUser
    {
        public int Id { get; set; }
        public string UserName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string PasswordHash { get; set; } = string.Empty;
    }

    private sealed class SinkAppTenant
    {
        public int Id { get; set; }
        public string TenantId { get; set; } = string.Empty;
        public string ConnectionString { get; set; } = string.Empty;
    }

    private sealed class UserOwnedNotebook
    {
        public int Id { get; set; }
        public int UserId { get; set; }
        public SinkAppUser? User { get; set; }
        public string Title { get; set; } = string.Empty;
    }

    private sealed class TenantOwnedLedger
    {
        public int Id { get; set; }
        public int TenantId { get; set; }
        public SinkAppTenant? Tenant { get; set; }
        public decimal Amount { get; set; }
    }

    private sealed class ParentCampaign
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class ChildCampaignTag
    {
        public int Id { get; set; }
        public int ParentCampaignId { get; set; }
        public ParentCampaign? ParentCampaign { get; set; }
        public string Tag { get; set; } = string.Empty;
    }

    /// <summary>Audit-named table that has no incoming nav/FK and no FK to user/tenant.</summary>
    private sealed class AuditLogRecord
    {
        public int Id { get; set; }
        public string Actor { get; set; } = string.Empty;
        public string Action { get; set; } = string.Empty;
    }

    /// <summary>Domain-named write-only sink (name contains zero audit/log/telemetry words).</summary>
    private sealed class InvoiceDispatchArchive
    {
        public int Id { get; set; }
        public string Payload { get; set; } = string.Empty;
    }

    private sealed class Gate5SinkDbContext(DbContextOptions<Gate5SinkDbContext> options) : DbContext(options)
    {
        public DbSet<SinkAppUser> Users => Set<SinkAppUser>();
        public DbSet<SinkAppTenant> Tenants => Set<SinkAppTenant>();
        public DbSet<UserOwnedNotebook> UserNotebooks => Set<UserOwnedNotebook>();
        public DbSet<TenantOwnedLedger> TenantLedgers => Set<TenantOwnedLedger>();
        public DbSet<ParentCampaign> Campaigns => Set<ParentCampaign>();
        public DbSet<ChildCampaignTag> CampaignTags => Set<ChildCampaignTag>();
        public DbSet<AuditLogRecord> AuditLogs => Set<AuditLogRecord>();
        public DbSet<InvoiceDispatchArchive> InvoiceDispatchArchives => Set<InvoiceDispatchArchive>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<SinkAppUser>().ToTable("Users");
            modelBuilder.Entity<SinkAppTenant>().ToTable("Tenants");
            modelBuilder.Entity<UserOwnedNotebook>(b =>
            {
                b.ToTable("UserNotebooks");
                b.HasOne(n => n.User).WithMany().HasForeignKey(n => n.UserId);
            });
            modelBuilder.Entity<TenantOwnedLedger>(b =>
            {
                b.ToTable("TenantLedgers");
                b.HasOne(l => l.Tenant).WithMany().HasForeignKey(l => l.TenantId);
            });
            modelBuilder.Entity<ParentCampaign>().ToTable("Campaigns");
            modelBuilder.Entity<ChildCampaignTag>(b =>
            {
                b.ToTable("CampaignTags");
                b.HasOne(t => t.ParentCampaign).WithMany().HasForeignKey(t => t.ParentCampaignId);
            });
            modelBuilder.Entity<AuditLogRecord>().ToTable("AuditLogs");
            modelBuilder.Entity<InvoiceDispatchArchive>().ToTable("InvoiceDispatchArchives");
        }
    }

    private sealed class SinkHostContext(WebApplication app) : ISecurityTestHostContext
    {
        public IServiceProvider Services => app.Services;
        public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>();
        public HttpClient CreateClient() => app.GetTestClient();
    }

    private static ServiceProvider BuildModelProvider()
    {
        ServiceCollection services = new();
        services.AddDbContext<Gate5SinkDbContext>(opt => opt.UseInMemoryDatabase($"gate5-stepa-{Guid.NewGuid():N}"));
        return services.BuildServiceProvider();
    }

    private static SecurityProbeCaptureScope OpenScope(SecurityProbeCaptureContext context, string endpointId = "POST /api/test")
    {
        MApiSecurityEndpointNode node = new()
        {
            EndpointId = endpointId,
            Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/test" }
        };
        return context.BeginScope(node, SecurityPersonaKind.InsufficientPermissionOrRole);
    }

    [Fact]
    public void AuditNamedTable_ReadBackByAttackerOrAnyPersona_CountsAsSubstantive()
    {
        using ServiceProvider sp = BuildModelProvider();
        SecurityProbeCaptureContext captureContext = new(serviceProvider: sp);

        // Before any SELECT on AuditLogs, pure INSERT is a write-only sink.
        using (SecurityProbeCaptureScope initialScope = OpenScope(captureContext))
        {
            initialScope.RecordSqlCommand("INSERT INTO \"AuditLogs\" (\"Actor\", \"Action\") VALUES (@p0, @p1)", isWriteCommand: true, rowsAffected: 1);
            Assert.Empty(initialScope.ExecutedWriteSqlCommands);
            PassiveWriteClassificationRecord rec = Assert.Single(initialScope.PassiveWriteClassifications);
            Assert.Equal(PassiveWriteReason.WriteOnlySink, rec.Reason);
            Assert.Equal(0, initialScope.ReportedRowsAffected);
        }

        // Now an endpoint (e.g. GET /api/audit-logs) reads AuditLogs in this run.
        using (SecurityProbeCaptureScope readScope = OpenScope(captureContext, "GET /api/audit-logs"))
        {
            readScope.RecordSqlCommand("SELECT \"Id\", \"Actor\", \"Action\" FROM \"AuditLogs\"", isWriteCommand: false);
        }

        // Subsequent INSERT into AuditLogs MUST now count as substantive (not passive).
        using (SecurityProbeCaptureScope writeScope = OpenScope(captureContext, "POST /api/audit-logs"))
        {
            writeScope.RecordSqlCommand("INSERT INTO \"AuditLogs\" (\"Actor\", \"Action\") VALUES (@p0, @p1)", isWriteCommand: true, rowsAffected: 1);
            Assert.Single(writeScope.ExecutedWriteSqlCommands);
            Assert.Empty(writeScope.ExecutedPassiveWriteSqlCommands);
            Assert.Empty(writeScope.PassiveWriteClassifications);
            Assert.True(writeScope.HasSideEffects);
            Assert.Equal(1, writeScope.ReportedRowsAffected);
        }
    }

    [Fact]
    public void DomainNamedWriteOnlySink_NeverRead_CountsAsPassiveWithWriteOnlySinkReason()
    {
        using ServiceProvider sp = BuildModelProvider();
        SecurityProbeCaptureContext captureContext = new(serviceProvider: sp);

        using SecurityProbeCaptureScope scope = OpenScope(captureContext, "POST /api/invoices");
        scope.RecordSqlCommand("INSERT INTO \"InvoiceDispatchArchives\" (\"Payload\") VALUES (@p0)", isWriteCommand: true, rowsAffected: 1);

        Assert.Empty(scope.ExecutedWriteSqlCommands);
        Assert.Single(scope.ExecutedPassiveWriteSqlCommands);
        PassiveWriteClassificationRecord classification = Assert.Single(scope.PassiveWriteClassifications);
        Assert.Equal(PassiveWriteReason.WriteOnlySink, classification.Reason);
        Assert.Equal("InvoiceDispatchArchives", classification.TableName);
        Assert.False(scope.HasSideEffects);
        Assert.Equal(0, scope.ReportedRowsAffected);

        CausalChainLayerOracle oracle = new();
        using HttpResponseMessage response = new(HttpStatusCode.Forbidden);
        LayerOracleVerdict verdict = oracle.Evaluate(response, scope);

        Assert.True(verdict.StoppedCleanly);
        Assert.False(verdict.HasSideEffectLeak);
        Assert.Contains("DbWrites=0", verdict.DiagnosticEvidence, StringComparison.Ordinal);
        Assert.Contains("PassiveDbWrites=1", verdict.DiagnosticEvidence, StringComparison.Ordinal);
        Assert.Contains("PassiveReason=WriteOnlySink", verdict.DiagnosticEvidence, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("UPDATE \"AuditLogs\" SET \"Action\" = @p0 WHERE \"Id\" = @p1")]
    [InlineData("DELETE FROM \"AuditLogs\" WHERE \"Id\" = @p0")]
    [InlineData("MERGE INTO \"AuditLogs\" AS t USING (SELECT @p0 AS Id) AS s ON t.Id = s.Id WHEN MATCHED THEN UPDATE SET t.Action = 'x'")]
    [InlineData("UPDATE \"InvoiceDispatchArchives\" SET \"Payload\" = @p0 WHERE \"Id\" = @p1")]
    [InlineData("DELETE FROM \"InvoiceDispatchArchives\" WHERE \"Id\" = @p0")]
    [InlineData("UPDATE \"UnmappedSystemSink\" SET \"Payload\" = @p0 WHERE \"Id\" = @p1")]
    [InlineData("DELETE FROM \"UnmappedSystemSink\" WHERE \"Id\" = @p0")]
    [InlineData("INSERT INTO \"InvoiceDispatchArchives\" (\"Id\", \"Payload\") VALUES (@p0, @p1) ON CONFLICT(\"Id\") DO UPDATE SET \"Payload\" = @p1")]
    public void UpdateDeleteMergeUpsert_AlwaysCountAsSubstantive_EvenOnSinkOrUnmappedTable(string sql)
    {
        using ServiceProvider sp = BuildModelProvider();
        SecurityProbeCaptureContext captureContext = new(serviceProvider: sp);

        using SecurityProbeCaptureScope scope = OpenScope(captureContext);
        scope.RecordSqlCommand(sql, isWriteCommand: true, rowsAffected: 1);

        Assert.Single(scope.ExecutedWriteSqlCommands);
        Assert.Empty(scope.ExecutedPassiveWriteSqlCommands);
        Assert.Empty(scope.PassiveWriteClassifications);
        Assert.True(scope.HasSideEffects);
        Assert.Equal(1, scope.ReportedRowsAffected);
    }

    [Theory]
    [InlineData("INSERT INTO \"UserNotebooks\" (\"UserId\", \"Title\") VALUES (@p0, @p1)")]
    [InlineData("INSERT INTO \"TenantLedgers\" (\"TenantId\", \"Amount\") VALUES (@p0, @p1)")]
    [InlineData("INSERT INTO \"Campaigns\" (\"Name\") VALUES (@p0)")]
    public void ModelEntityWithIncomingFkOrFkToUserOrTenant_IsSubstantive_WithoutAnySelect(string sql)
    {
        using ServiceProvider sp = BuildModelProvider();
        SecurityProbeCaptureContext captureContext = new(serviceProvider: sp);

        using SecurityProbeCaptureScope scope = OpenScope(captureContext);
        scope.RecordSqlCommand(sql, isWriteCommand: true, rowsAffected: 1);

        Assert.Single(scope.ExecutedWriteSqlCommands);
        Assert.Empty(scope.ExecutedPassiveWriteSqlCommands);
        Assert.True(scope.HasSideEffects);
        Assert.Equal(1, scope.ReportedRowsAffected);
    }

    [Fact]
    public void NotInModelInsert_IsPassiveWhenDbContextRegistered_AndFailsClosedWithoutDbContext()
    {
        using ServiceProvider sp = BuildModelProvider();
        SecurityProbeCaptureContext withModel = new(serviceProvider: sp);
        using (SecurityProbeCaptureScope scope = OpenScope(withModel))
        {
            scope.RecordSqlCommand("INSERT INTO \"RawAdoTelemetrySink\" (\"Event\") VALUES (@p0)", isWriteCommand: true, rowsAffected: 1);
            Assert.Empty(scope.ExecutedWriteSqlCommands);
            PassiveWriteClassificationRecord rec = Assert.Single(scope.PassiveWriteClassifications);
            Assert.Equal(PassiveWriteReason.NotInModel, rec.Reason);
            Assert.Equal(0, scope.ReportedRowsAffected);
        }

        // Without any DbContext registered (pure Dapper/ADO.NET host), fail closed as substantive.
        SecurityProbeCaptureContext withoutModel = new();
        using (SecurityProbeCaptureScope scope = OpenScope(withoutModel))
        {
            scope.RecordSqlCommand("INSERT INTO \"SystemLogs\" (\"Message\") VALUES (@p0)", isWriteCommand: true, rowsAffected: 1);
            Assert.Single(scope.ExecutedWriteSqlCommands);
            Assert.Empty(scope.PassiveWriteClassifications);
            Assert.Equal(1, scope.ReportedRowsAffected);
        }
    }

    [Fact]
    public async Task Msec202_EndToEnd_AuditLogsReadBackIsSubstantiveCritical_AndUnreadDomainSinkIsPassiveWriteOnlySink()
    {
        const string jwtSecret = "gate5-step-a-test-secret-key-at-least-32-chars!";
        const string jwtIssuer = "gate5-step-a-issuer";
        const string jwtAudience = "gate5-step-a-audience";

        using SqliteConnection keepAlive = new("Data Source=:memory:");
        await keepAlive.OpenAsync();

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TokenConfigs:SymmetricSecretKey"] = jwtSecret,
            ["TokenConfigs:Issuer"] = jwtIssuer,
            ["TokenConfigs:Audience"] = jwtAudience
        });

        SymmetricSecurityKey signingKey = new(Encoding.UTF8.GetBytes(jwtSecret));
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(jwt =>
            {
                jwt.MapInboundClaims = false;
                jwt.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = jwtIssuer,
                    ValidateAudience = true,
                    ValidAudience = jwtAudience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = signingKey,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.Zero,
                    RoleClaimType = ClaimTypes.Role
                };
            });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<ILicenseGuard>(new SecurityEnterpriseLicenseGateTests.FakeLicenseGuard(
            LicenseTier.Enterprise,
            [LicenseCapabilityResolver.Capabilities.SecurityRuntimeAudit]));
        builder.Services.AddDbContext<Gate5SinkDbContext>(opt => opt.UseSqlite(keepAlive));
        builder.Services.AddMuonroiSecurityTestingEnterprise(opts =>
        {
            opts.ExportComplianceEvidencePack = false;
        });

        await using WebApplication app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();

        // 1. AuditLogs list endpoint: exposes AuditLogs via SELECT so writes to AuditLogs are observable state.
        app.MapGet("/api/v1/roles/audit-logs", async (Gate5SinkDbContext db) =>
        {
            List<AuditLogRecord> rows = await db.AuditLogs.AsNoTracking().ToListAsync();
            return Results.Ok(rows);
        }).RequireAuthorization();

        // 2. Unguarded admin-route endpoint that writes to AuditLogs (which IS read back by GET /audit-logs).
        app.MapPost("/api/v1/roles/audit-records", async (Gate5SinkDbContext db, HttpContext http) =>
        {
            if (http.User.Identity?.IsAuthenticated != true)
            {
                return Results.Unauthorized();
            }

            db.AuditLogs.Add(new AuditLogRecord { Actor = "lowpriv", Action = "ForgedAuditEntry" });
            await db.SaveChangesAsync();
            return Results.Ok(new { isOK = true });
        }).RequireAuthorization();

        // 3. Unguarded admin-route endpoint that ONLY writes to InvoiceDispatchArchives (domain-named write-only sink, never read).
        app.MapPost("/api/v1/roles/dispatch-sink", async (Gate5SinkDbContext db, HttpContext http) =>
        {
            if (http.User.Identity?.IsAuthenticated != true)
            {
                return Results.Unauthorized();
            }

            db.InvoiceDispatchArchives.Add(new InvoiceDispatchArchive { Payload = "rejected-telemetry" });
            await db.SaveChangesAsync();
            return Results.Ok(new { isOK = true });
        }).RequireAuthorization();

        await app.StartAsync();

        using (IServiceScope seedScope = app.Services.CreateScope())
        {
            Gate5SinkDbContext db = seedScope.ServiceProvider.GetRequiredService<Gate5SinkDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Users.Add(new SinkAppUser { UserName = "lowpriv", Email = "low@test.local", PasswordHash = "hash" });
            db.AuditLogs.Add(new AuditLogRecord { Actor = "admin", Action = "Seeded" });
            await db.SaveChangesAsync();
        }

        SecurityProbeCaptureContext captureContext = app.Services.GetRequiredService<SecurityProbeCaptureContext>();
        ISecurityAuthAdapter authAdapter = app.Services.GetRequiredService<ISecurityAuthAdapter>();
        SinkHostContext hostContext = new(app);
        using HttpClient client = hostContext.CreateClient();

        MApiSecurityEndpointNode getAuditEndpoint = new()
        {
            EndpointId = "GET /api/v1/roles/audit-logs",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "GET",
                RouteTemplate = "/api/v1/roles/audit-logs"
            },
            EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
        };

        // Simulate the GET phase of the run executing before mutating endpoints (as StatefulCrudAttackRunner does).
        SecurityAuthEnvelope readEnvelope = await authAdapter.AuthenticateAsync(
            new SecurityPersonaAuthRequest
            {
                Persona = SecurityPersonaDescriptor.InsufficientPermissionOrRole,
                Endpoint = getAuditEndpoint,
                HostServices = app.Services,
                TenantId = "tenant-a",
                UserId = "lowpriv"
            });
        Assert.True(readEnvelope.IsSupported);
        using (SecurityProbeCaptureScope readScope = captureContext.BeginScope(
            getAuditEndpoint,
            SecurityPersonaKind.InsufficientPermissionOrRole))
        {
            using HttpRequestMessage getReq = new(HttpMethod.Get, "/api/v1/roles/audit-logs");
            if (!string.IsNullOrWhiteSpace(readEnvelope.BearerToken))
            {
                getReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", readEnvelope.BearerToken);
            }

            foreach (KeyValuePair<string, string> h in readEnvelope.Headers)
            {
                getReq.Headers.TryAddWithoutValidation(h.Key, h.Value);
            }

            using HttpResponseMessage getRes = await client.SendAsync(getReq);
            Assert.Equal(HttpStatusCode.OK, getRes.StatusCode);
        }

        MApiSecurityEndpointNode auditWriteEndpoint = new()
        {
            EndpointId = "POST /api/v1/roles/audit-records",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/roles/audit-records",
                ControllerTypeName = "RolesController",
                ActionMethodName = "CreateAuditRecord"
            },
            EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
        };

        MApiSecurityEndpointNode domainSinkEndpoint = new()
        {
            EndpointId = "POST /api/v1/roles/dispatch-sink",
            Transport = new MApiTransportMetadata
            {
                HttpMethod = "POST",
                RouteTemplate = "/api/v1/roles/dispatch-sink",
                ControllerTypeName = "RolesController",
                ActionMethodName = "RecordDispatchSink"
            },
            EndpointAuth = new MEndpointAuthMetadata { HasAuthorizeAttribute = true }
        };

        MApiSecurityGraph graph = new()
        {
            Endpoints = [auditWriteEndpoint, domainSinkEndpoint]
        };

        SecurityScenarioContext scenarioContext = new()
        {
            HostContext = hostContext,
            Graph = graph,
            Client = client,
            AuthAdapter = authAdapter
        };

        PrivilegeEscalationAndImpersonationPack pack = app.Services.GetRequiredService<PrivilegeEscalationAndImpersonationPack>();
        SecurityScenarioResult result = await pack.ExecuteAsync(scenarioContext);

        // AuditLogs WAS read back in this run -> INSERT into AuditLogs MUST be substantive Critical DbWriteConfirmed!
        MSecurityFinding auditFinding = Assert.Single(result.Findings, f => f.EndpointId == "POST /api/v1/roles/audit-records");
        Assert.Equal(MSecuritySeverity.Critical, auditFinding.Severity);
        Assert.NotNull(auditFinding.Evidence);
        Assert.Contains("Verification=DbWriteConfirmed", auditFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains("AffectedTables=[AuditLogs(1)]", auditFinding.Evidence, StringComparison.Ordinal);

        // InvoiceDispatchArchives is a domain-named write-only sink never read in this run -> PassiveReason=WriteOnlySink (High, NOT Critical)!
        MSecurityFinding sinkFinding = Assert.Single(result.Findings, f => f.EndpointId == "POST /api/v1/roles/dispatch-sink");
        Assert.Equal(MSecuritySeverity.High, sinkFinding.Severity);
        Assert.NotNull(sinkFinding.Evidence);
        Assert.Contains("AuditOnlyTables=[InvoiceDispatchArchives(1)]", sinkFinding.Evidence, StringComparison.Ordinal);
        Assert.Contains("PassiveReason=WriteOnlySink", sinkFinding.Evidence, StringComparison.Ordinal);
    }
}
