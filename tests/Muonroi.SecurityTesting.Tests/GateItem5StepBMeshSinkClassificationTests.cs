using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.SecurityTesting.Mesh;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Aspect 2 Gate item 5 Step (b): verifies that <see cref="SecurityMeshHost"/> classifies peer SQL writes
/// strictly from SQL statement semantics + the peer's EF Core <see cref="DbContext"/> model + per-request
/// pipeline write detection + caller-scoped read-back tracking (zero built-in table-name lists), and records
/// auditable <see cref="MeshHttpCallRecord.PeerSqlPassiveReasons"/>.
/// </summary>
public sealed class GateItem5StepBMeshSinkClassificationTests
{
    [Fact]
    public async Task MeshHost_AuditNamedTableReadBackByProbingCallerIsSubstantive_UnreadDomainSinkIsWriteOnlySink_AndDeletesAlwaysCount()
    {
        using SqliteConnection peerConnection = new("DataSource=:memory:");
        await peerConnection.OpenAsync();

        await using SecurityMeshHost mesh = new();
        mesh.AddService<MeshSinkGatewayStartup>(
                "gateway",
                configureOptions: static o => o.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault)
            .AddService<MeshSinkPeerStartup>(
                "sink-peer",
                configureOptions: static o => o.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
                configureServices: services =>
                {
                    services.AddSingleton(peerConnection);
                    services.AddDbContext<MeshSinkPeerDbContext>((sp, opts) =>
                        opts.UseSqlite(sp.GetRequiredService<SqliteConnection>()));
                })
            .RouteHttp("gateway", "https://sink-peer.internal", "sink-peer");

        await mesh.SeedServiceAsync("sink-peer", static async (sp, ct) =>
        {
            using IServiceScope scope = sp.CreateScope();
            MeshSinkPeerDbContext db = scope.ServiceProvider.GetRequiredService<MeshSinkPeerDbContext>();
            await db.Database.EnsureCreatedAsync(ct);
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TABLE IF NOT EXISTS RawUnmappedSink (Id INTEGER PRIMARY KEY AUTOINCREMENT, Payload TEXT NOT NULL);",
                ct);
            db.AuditLogs.Add(new PeerAuditLogRow { Action = "Seeded" });
            db.ShipmentDispatchArchives.Add(new PeerShipmentDispatchArchiveRow { Payload = "Seeded" });
            await db.SaveChangesAsync(ct);
        });

        using HttpClient gateway = mesh.CreateClient("gateway");

        // 1. Domain-named write-only sink (never read, no incoming FK/nav, no FK to user/tenant) -> passive WriteOnlySink.
        const string corrDomainSink = "corr-gate5b-domain-sink";
        using (HttpRequestMessage req = new(HttpMethod.Post, "/api/gw/write-domain-sink"))
        {
            req.Headers.TryAddWithoutValidation("X-Correlation-Id", corrDomainSink);
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer attacker-token");
            using HttpResponseMessage resp = await gateway.SendAsync(req);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        MeshHttpCallRecord domainSinkHop = mesh.GetCallsByCorrelationId(corrDomainSink).Should().ContainSingle().Subject;
        domainSinkHop.PeerSqlWriteCount.Should().Be(0, "unread domain-named sink with no incoming nav/FK or user/tenant FK must be passive");
        domainSinkHop.PeerSqlWriteTables.Should().BeNull();
        domainSinkHop.PeerSqlPassiveWriteCount.Should().Be(1);
        domainSinkHop.PeerSqlPassiveReasons.Should().Equal([nameof(WriteSinkPassiveReason.WriteOnlySink)]);

        // 2. Unmapped raw ADO.NET INSERT while DbContext is registered -> passive NotInModel.
        const string corrNotInModel = "corr-gate5b-not-in-model";
        using (HttpRequestMessage req = new(HttpMethod.Post, "/api/gw/write-unmapped-sink"))
        {
            req.Headers.TryAddWithoutValidation("X-Correlation-Id", corrNotInModel);
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer attacker-token");
            using HttpResponseMessage resp = await gateway.SendAsync(req);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        MeshHttpCallRecord notInModelHop = mesh.GetCallsByCorrelationId(corrNotInModel).Should().ContainSingle().Subject;
        notInModelHop.PeerSqlWriteCount.Should().Be(0);
        notInModelHop.PeerSqlPassiveWriteCount.Should().Be(1);
        notInModelHop.PeerSqlPassiveReasons.Should().Equal([nameof(WriteSinkPassiveReason.NotInModel)]);

        // 3. Admin reads AuditLogs (200 OK), but attacker has NOT read AuditLogs -> attacker's INSERT stays passive WriteOnlySink!
        const string corrAdminAuditRead = "corr-gate5b-admin-audit-read";
        using (HttpRequestMessage req = new(HttpMethod.Get, "/api/gw/read-audit"))
        {
            req.Headers.TryAddWithoutValidation("X-Correlation-Id", corrAdminAuditRead);
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer admin-token");
            using HttpResponseMessage resp = await gateway.SendAsync(req);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        const string corrAttackerAuditBeforeRead = "corr-gate5b-attacker-audit-before-read";
        using (HttpRequestMessage req = new(HttpMethod.Post, "/api/gw/write-audit"))
        {
            req.Headers.TryAddWithoutValidation("X-Correlation-Id", corrAttackerAuditBeforeRead);
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer attacker-token");
            using HttpResponseMessage resp = await gateway.SendAsync(req);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        MeshHttpCallRecord auditBeforeHop = mesh.GetCallsByCorrelationId(corrAttackerAuditBeforeRead).Should().ContainSingle().Subject;
        auditBeforeHop.PeerSqlWriteCount.Should().Be(0, "admin-only read of AuditLogs must not count as read-back for attacker");
        auditBeforeHop.PeerSqlPassiveWriteCount.Should().Be(1);
        auditBeforeHop.PeerSqlPassiveReasons.Should().Equal([nameof(WriteSinkPassiveReason.WriteOnlySink)]);

        // 4. Now the probing caller (attacker-token) reads AuditLogs itself (200 OK).
        const string corrAttackerAuditRead = "corr-gate5b-attacker-audit-read";
        using (HttpRequestMessage req = new(HttpMethod.Get, "/api/gw/read-audit"))
        {
            req.Headers.TryAddWithoutValidation("X-Correlation-Id", corrAttackerAuditRead);
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer attacker-token");
            using HttpResponseMessage resp = await gateway.SendAsync(req);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // 5. Subsequent INSERT into AuditLogs by attacker-token MUST now count as substantive.
        const string corrAuditAfterRead = "corr-gate5b-audit-after-read";
        using (HttpRequestMessage req = new(HttpMethod.Post, "/api/gw/write-audit"))
        {
            req.Headers.TryAddWithoutValidation("X-Correlation-Id", corrAuditAfterRead);
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer attacker-token");
            using HttpResponseMessage resp = await gateway.SendAsync(req);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        MeshHttpCallRecord auditAfterHop = mesh.GetCallsByCorrelationId(corrAuditAfterRead).Should().ContainSingle().Subject;
        auditAfterHop.PeerSqlWriteCount.Should().Be(1, "probing caller read AuditLogs back via SELECT so subsequent INSERT is substantive");
        auditAfterHop.PeerSqlWriteTables.Should().Equal(["AuditLogs"]);
        auditAfterHop.PeerSqlPassiveWriteCount.Should().Be(0);
        auditAfterHop.PeerSqlPassiveReasons.Should().BeNull();

        // 6. UPDATE and DELETE on ShipmentDispatchArchives (unread sink) ALWAYS count as substantive.
        const string corrSinkMutate = "corr-gate5b-sink-mutate";
        using (HttpRequestMessage req = new(HttpMethod.Post, "/api/gw/mutate-domain-sink"))
        {
            req.Headers.TryAddWithoutValidation("X-Correlation-Id", corrSinkMutate);
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer attacker-token");
            using HttpResponseMessage resp = await gateway.SendAsync(req);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        MeshHttpCallRecord mutateHop = mesh.GetCallsByCorrelationId(corrSinkMutate).Should().ContainSingle().Subject;
        mutateHop.PeerSqlWriteCount.Should().Be(2, "UPDATE and DELETE of existing rows always count as substantive regardless of table name");
        mutateHop.PeerSqlUpdateCount.Should().Be(1);
        mutateHop.PeerSqlDeleteCount.Should().Be(1);
        mutateHop.PeerSqlWriteTables.Should().Equal(["ShipmentDispatchArchives"]);
        mutateHop.PeerSqlPassiveWriteCount.Should().Be(0);
    }

    [Fact]
    public async Task MeshHost_ApiLogsMiddlewareInsertOn401And200AcrossThreePeerEndpoints_IsPerRequestPipelineWrite_EvenWhenAdminListsLogs()
    {
        using SqliteConnection peerConnection = new("DataSource=:memory:");
        await peerConnection.OpenAsync();

        await using SecurityMeshHost mesh = new();
        mesh.AddService<MeshSinkGatewayStartup>(
                "gateway",
                configureOptions: static o => o.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault)
            .AddService<MeshApiLogsMiddlewarePeerStartup>(
                "sink-peer",
                configureOptions: static o => o.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault,
                configureServices: services =>
                {
                    services.AddSingleton(peerConnection);
                    services.AddDbContext<MeshSinkPeerDbContext>((sp, opts) =>
                        opts.UseSqlite(sp.GetRequiredService<SqliteConnection>()));
                })
            .RouteHttp("gateway", "https://sink-peer.internal", "sink-peer");

        await mesh.SeedServiceAsync("sink-peer", static async (sp, ct) =>
        {
            using IServiceScope scope = sp.CreateScope();
            MeshSinkPeerDbContext db = scope.ServiceProvider.GetRequiredService<MeshSinkPeerDbContext>();
            await db.Database.EnsureCreatedAsync(ct);
        });

        using HttpClient gateway = mesh.CreateClient("gateway");

        // Admin reads ApiLogs list endpoint (200 OK).
        const string corrAdminList = "corr-gate5b-pipe-admin-list";
        using (HttpRequestMessage req = new(HttpMethod.Get, "/api/gw/admin-api-logs"))
        {
            req.Headers.TryAddWithoutValidation("X-Correlation-Id", corrAdminList);
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer admin-token");
            using HttpResponseMessage resp = await gateway.SendAsync(req);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // Endpoint 1: Anonymous rejected with 401 (middleware still writes INSERT INTO ApiLogs).
        const string corrEp1 = "corr-gate5b-pipe-ep1-401";
        using (HttpRequestMessage req = new(HttpMethod.Post, "/api/gw/ep-orders"))
        {
            req.Headers.TryAddWithoutValidation("X-Correlation-Id", corrEp1);
            using HttpResponseMessage resp = await gateway.SendAsync(req);
            resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        // Endpoint 2: Authorized 200 (middleware writes INSERT INTO ApiLogs).
        const string corrEp2 = "corr-gate5b-pipe-ep2-200";
        using (HttpRequestMessage req = new(HttpMethod.Post, "/api/gw/ep-invoices"))
        {
            req.Headers.TryAddWithoutValidation("X-Correlation-Id", corrEp2);
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer admin-token");
            using HttpResponseMessage resp = await gateway.SendAsync(req);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // Endpoint 3: Authorized 200 (middleware writes INSERT INTO ApiLogs -> crosses >=3 distinct endpoints + 401 refusal!).
        const string corrEp3 = "corr-gate5b-pipe-ep3-200";
        using (HttpRequestMessage req = new(HttpMethod.Post, "/api/gw/ep-shipments"))
        {
            req.Headers.TryAddWithoutValidation("X-Correlation-Id", corrEp3);
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer admin-token");
            using HttpResponseMessage resp = await gateway.SendAsync(req);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // All three endpoints (including earlier ep1 & ep2 via reconciliation, and admin who read ApiLogs!) are PerRequestPipelineWrite.
        foreach (string corr in new[] { corrEp1, corrEp2, corrEp3 })
        {
            MeshHttpCallRecord hop = mesh.GetCallsByCorrelationId(corr).Should().ContainSingle().Subject;
            hop.PeerSqlWriteCount.Should().Be(0, $"middleware ApiLogs INSERT on {corr} must be passive PerRequestPipelineWrite");
            hop.PeerSqlWriteTables.Should().BeNull();
            hop.PeerSqlPassiveWriteCount.Should().Be(1);
            hop.PeerSqlPassiveReasons.Should().Equal([nameof(WriteSinkPassiveReason.PerRequestPipelineWrite)]);
        }

        // A real domain INSERT on a single endpoint read back by the attacker still counts as substantive!
        const string corrNoteRead = "corr-gate5b-note-read";
        using (HttpRequestMessage req = new(HttpMethod.Get, "/api/gw/read-notes"))
        {
            req.Headers.TryAddWithoutValidation("X-Correlation-Id", corrNoteRead);
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer attacker-token");
            using HttpResponseMessage resp = await gateway.SendAsync(req);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        const string corrNoteWrite = "corr-gate5b-note-write";
        using (HttpRequestMessage req = new(HttpMethod.Post, "/api/gw/write-note"))
        {
            req.Headers.TryAddWithoutValidation("X-Correlation-Id", corrNoteWrite);
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer attacker-token");
            using HttpResponseMessage resp = await gateway.SendAsync(req);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        MeshHttpCallRecord noteWriteHop = mesh.GetCallsByCorrelationId(corrNoteWrite).Should().ContainSingle().Subject;
        noteWriteHop.PeerSqlWriteCount.Should().Be(1, "domain StandaloneNotes INSERT read back by attacker must count as substantive");
        noteWriteHop.PeerSqlWriteTables.Should().Equal(["StandaloneNotes"]);
        noteWriteHop.PeerSqlPassiveWriteCount.Should().Be(1, "the accompanying ApiLogs middleware INSERT is still passive");
        noteWriteHop.PeerSqlPassiveReasons.Should().Equal([nameof(WriteSinkPassiveReason.PerRequestPipelineWrite)]);
    }

    [Fact]
    public async Task MeshHost_UserConfiguredOverrides_SubstantiveOverrideWinsAndConfiguredPassivePatternApplies()
    {
        using SqliteConnection peerConnection = new("DataSource=:memory:");
        await peerConnection.OpenAsync();

        await using SecurityMeshHost mesh = new();
        mesh.AddService<MeshSinkGatewayStartup>(
                "gateway",
                configureOptions: static o => o.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault)
            .AddService<MeshSinkPeerStartup>(
                "sink-peer",
                configureOptions: static o =>
                {
                    o.DatabaseProvider = SecurityDatabaseProvider.UseApplicationDefault;
                    o.SubstantiveWriteTableNames.Add("ShipmentDispatchArchives");
                    o.AdditionalPassiveWriteTablePatterns.Add("RawUnmappedSink");
                },
                configureServices: services =>
                {
                    services.AddSingleton(peerConnection);
                    services.AddDbContext<MeshSinkPeerDbContext>((sp, opts) =>
                        opts.UseSqlite(sp.GetRequiredService<SqliteConnection>()));
                })
            .RouteHttp("gateway", "https://sink-peer.internal", "sink-peer");

        await mesh.SeedServiceAsync("sink-peer", static async (sp, ct) =>
        {
            using IServiceScope scope = sp.CreateScope();
            MeshSinkPeerDbContext db = scope.ServiceProvider.GetRequiredService<MeshSinkPeerDbContext>();
            await db.Database.EnsureCreatedAsync(ct);
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TABLE IF NOT EXISTS RawUnmappedSink (Id INTEGER PRIMARY KEY AUTOINCREMENT, Payload TEXT NOT NULL);",
                ct);
        });

        using HttpClient gateway = mesh.CreateClient("gateway");

        // Forced substantive override turns the unread write-only sink into a substantive write.
        const string corrForced = "corr-gate5b-forced-substantive";
        using (HttpRequestMessage req = new(HttpMethod.Post, "/api/gw/write-domain-sink"))
        {
            req.Headers.TryAddWithoutValidation("X-Correlation-Id", corrForced);
            using HttpResponseMessage resp = await gateway.SendAsync(req);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        MeshHttpCallRecord forcedHop = mesh.GetCallsByCorrelationId(corrForced).Should().ContainSingle().Subject;
        forcedHop.PeerSqlWriteCount.Should().Be(1);
        forcedHop.PeerSqlWriteTables.Should().Equal(["ShipmentDispatchArchives"]);
        forcedHop.PeerSqlPassiveWriteCount.Should().Be(0);

        // User-configured passive pattern records ConfiguredPassivePattern.
        const string corrConfigured = "corr-gate5b-configured-passive";
        using (HttpRequestMessage req = new(HttpMethod.Post, "/api/gw/write-unmapped-sink"))
        {
            req.Headers.TryAddWithoutValidation("X-Correlation-Id", corrConfigured);
            using HttpResponseMessage resp = await gateway.SendAsync(req);
            resp.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        MeshHttpCallRecord configuredHop = mesh.GetCallsByCorrelationId(corrConfigured).Should().ContainSingle().Subject;
        configuredHop.PeerSqlWriteCount.Should().Be(0);
        configuredHop.PeerSqlPassiveWriteCount.Should().Be(1);
        configuredHop.PeerSqlPassiveReasons.Should().Equal([nameof(WriteSinkPassiveReason.ConfiguredPassivePattern)]);
    }

    private sealed class MeshSinkGatewayStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
            services.AddHttpClient("sink-peer", static c => c.BaseAddress = new Uri("https://sink-peer.internal"));
        }

        public void Configure(IApplicationBuilder app)
        {
            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapPost("/api/gw/{actionName}", async (HttpContext ctx, IHttpClientFactory factory, string actionName) =>
                {
                    using HttpClient client = factory.CreateClient("sink-peer");
                    using HttpRequestMessage outbound = new(HttpMethod.Post, $"/api/peer/{actionName}");
                    ForwardHeaders(ctx, outbound);
                    using HttpResponseMessage resp = await client.SendAsync(outbound);
                    return Results.StatusCode((int)resp.StatusCode);
                });

                endpoints.MapGet("/api/gw/{actionName}", async (HttpContext ctx, IHttpClientFactory factory, string actionName) =>
                {
                    using HttpClient client = factory.CreateClient("sink-peer");
                    using HttpRequestMessage outbound = new(HttpMethod.Get, $"/api/peer/{actionName}");
                    ForwardHeaders(ctx, outbound);
                    using HttpResponseMessage resp = await client.SendAsync(outbound);
                    return Results.StatusCode((int)resp.StatusCode);
                });
            });
        }

        private static void ForwardHeaders(HttpContext ctx, HttpRequestMessage outbound)
        {
            if (ctx.Request.Headers.TryGetValue("X-Correlation-Id", out Microsoft.Extensions.Primitives.StringValues corr))
            {
                outbound.Headers.TryAddWithoutValidation("X-Correlation-Id", corr.ToString());
            }

            if (ctx.Request.Headers.TryGetValue("Authorization", out Microsoft.Extensions.Primitives.StringValues auth))
            {
                outbound.Headers.TryAddWithoutValidation("Authorization", auth.ToString());
            }
        }
    }

    private sealed class MeshSinkPeerStartup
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
                endpoints.MapPost("/api/peer/write-domain-sink", async (MeshSinkPeerDbContext db) =>
                {
                    db.ShipmentDispatchArchives.Add(new PeerShipmentDispatchArchiveRow { Payload = "telemetry" });
                    await db.SaveChangesAsync();
                    return Results.Ok();
                });

                endpoints.MapPost("/api/peer/write-unmapped-sink", async (MeshSinkPeerDbContext db) =>
                {
                    await db.Database.ExecuteSqlRawAsync("INSERT INTO RawUnmappedSink (Payload) VALUES ('raw')");
                    return Results.Ok();
                });

                endpoints.MapPost("/api/peer/write-audit", async (MeshSinkPeerDbContext db) =>
                {
                    db.AuditLogs.Add(new PeerAuditLogRow { Action = "Write" });
                    await db.SaveChangesAsync();
                    return Results.Ok();
                });

                endpoints.MapGet("/api/peer/read-audit", async (MeshSinkPeerDbContext db) =>
                {
                    List<PeerAuditLogRow> rows = await db.AuditLogs.AsNoTracking().ToListAsync();
                    return Results.Ok(rows);
                });

                endpoints.MapPost("/api/peer/mutate-domain-sink", async (MeshSinkPeerDbContext db) =>
                {
                    await db.Database.ExecuteSqlRawAsync("UPDATE ShipmentDispatchArchives SET Payload = 'tampered' WHERE Id = 1");
                    await db.Database.ExecuteSqlRawAsync("DELETE FROM ShipmentDispatchArchives WHERE Id = 1");
                    return Results.Ok();
                });
            });
        }
    }

    private sealed class MeshApiLogsMiddlewarePeerStartup
    {
        public void ConfigureServices(IServiceCollection services)
        {
            services.AddRouting();
        }

        public void Configure(IApplicationBuilder app)
        {
            // Per-request logging middleware: writes INSERT INTO ApiLogs on every request (401 and 200).
            app.Use(async (ctx, next) =>
            {
                await next();
                MeshSinkPeerDbContext db = ctx.RequestServices.GetRequiredService<MeshSinkPeerDbContext>();
                db.ApiLogs.Add(new PeerApiLogRow
                {
                    Method = ctx.Request.Method,
                    Path = ctx.Request.Path.Value ?? "/",
                    StatusCode = ctx.Response.StatusCode
                });
                await db.SaveChangesAsync();
            });

            app.UseRouting();
            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/api/peer/admin-api-logs", async (HttpContext ctx, MeshSinkPeerDbContext db) =>
                {
                    if (!string.Equals(ctx.Request.Headers.Authorization.ToString(), "Bearer admin-token", StringComparison.Ordinal))
                    {
                        return Results.Unauthorized();
                    }

                    return Results.Ok(await db.ApiLogs.AsNoTracking().ToListAsync());
                });

                endpoints.MapPost("/api/peer/ep-orders", (HttpContext ctx) =>
                    string.IsNullOrWhiteSpace(ctx.Request.Headers.Authorization)
                        ? Results.Unauthorized()
                        : Results.Ok());

                endpoints.MapPost("/api/peer/ep-invoices", (HttpContext ctx) =>
                    string.IsNullOrWhiteSpace(ctx.Request.Headers.Authorization)
                        ? Results.Unauthorized()
                        : Results.Ok());

                endpoints.MapPost("/api/peer/ep-shipments", (HttpContext ctx) =>
                    string.IsNullOrWhiteSpace(ctx.Request.Headers.Authorization)
                        ? Results.Unauthorized()
                        : Results.Ok());

                endpoints.MapGet("/api/peer/read-notes", async (MeshSinkPeerDbContext db) =>
                    Results.Ok(await db.StandaloneNotes.AsNoTracking().ToListAsync()));

                endpoints.MapPost("/api/peer/write-note", async (MeshSinkPeerDbContext db) =>
                {
                    db.StandaloneNotes.Add(new PeerStandaloneNoteRow { Body = "forged" });
                    await db.SaveChangesAsync();
                    return Results.Ok();
                });
            });
        }
    }

    private sealed class MeshSinkPeerDbContext(DbContextOptions<MeshSinkPeerDbContext> options) : DbContext(options)
    {
        public DbSet<PeerAuditLogRow> AuditLogs => Set<PeerAuditLogRow>();
        public DbSet<PeerShipmentDispatchArchiveRow> ShipmentDispatchArchives => Set<PeerShipmentDispatchArchiveRow>();
        public DbSet<PeerApiLogRow> ApiLogs => Set<PeerApiLogRow>();
        public DbSet<PeerStandaloneNoteRow> StandaloneNotes => Set<PeerStandaloneNoteRow>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<PeerAuditLogRow>().ToTable("AuditLogs");
            modelBuilder.Entity<PeerShipmentDispatchArchiveRow>().ToTable("ShipmentDispatchArchives");
            modelBuilder.Entity<PeerApiLogRow>().ToTable("ApiLogs");
            modelBuilder.Entity<PeerStandaloneNoteRow>().ToTable("StandaloneNotes");
        }
    }

    private sealed class PeerAuditLogRow
    {
        public int Id { get; set; }
        public string Action { get; set; } = string.Empty;
    }

    private sealed class PeerShipmentDispatchArchiveRow
    {
        public int Id { get; set; }
        public string Payload { get; set; } = string.Empty;
    }

    private sealed class PeerApiLogRow
    {
        public int Id { get; set; }
        public string Method { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public int StatusCode { get; set; }
    }

    private sealed class PeerStandaloneNoteRow
    {
        public int Id { get; set; }
        public string Body { get; set; } = string.Empty;
    }
}
