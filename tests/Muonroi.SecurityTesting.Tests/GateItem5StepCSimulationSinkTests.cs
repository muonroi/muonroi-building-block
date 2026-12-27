using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Tests;

/// <summary>
/// Aspect 2 Gate item 5 Step (c): verifies that <see cref="WriteSinkRunTracker"/>,
/// <see cref="ScopedEfSqlAuditListener"/>, and <see cref="InsideOutDifferentialOracle"/>
/// classify writes strictly from statement semantics + EF Core <see cref="DbContext"/> model structure
/// + per-request pipeline observation + caller-scoped read-back (zero built-in table-name lists).
/// </summary>
public sealed class GateItem5StepCSimulationSinkTests
{
    private sealed class SimUser
    {
        public int Id { get; set; }
        public string UserName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string PasswordHash { get; set; } = string.Empty;
    }

    private sealed class SimApiLog
    {
        public int Id { get; set; }
        public string Method { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public int StatusCode { get; set; }
    }

    private sealed class SimAuditLog
    {
        public int Id { get; set; }
        public string Action { get; set; } = string.Empty;
    }

    private sealed class SimDomainSinkArchive
    {
        public int Id { get; set; }
        public string Payload { get; set; } = string.Empty;
    }

    private sealed class SimStandaloneNote
    {
        public int Id { get; set; }
        public string Body { get; set; } = string.Empty;
    }

    private sealed class SimSinkDbContext(DbContextOptions<SimSinkDbContext> options) : DbContext(options)
    {
        public DbSet<SimUser> Users => Set<SimUser>();
        public DbSet<SimApiLog> ApiLogs => Set<SimApiLog>();
        public DbSet<SimAuditLog> AuditLogs => Set<SimAuditLog>();
        public DbSet<SimDomainSinkArchive> BillingDispatchArchives => Set<SimDomainSinkArchive>();
        public DbSet<SimStandaloneNote> StandaloneNotes => Set<SimStandaloneNote>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<SimUser>().ToTable("Users");
            modelBuilder.Entity<SimApiLog>().ToTable("ApiLogs");
            modelBuilder.Entity<SimAuditLog>().ToTable("AuditLogs");
            modelBuilder.Entity<SimDomainSinkArchive>().ToTable("BillingDispatchArchives");
            modelBuilder.Entity<SimStandaloneNote>().ToTable("StandaloneNotes");
        }
    }

    private static ServiceProvider BuildProvider()
    {
        ServiceCollection services = new();
        services.AddDbContext<SimSinkDbContext>(o => o.UseInMemoryDatabase($"gate5-stepc-{Guid.NewGuid():N}"));
        return services.BuildServiceProvider();
    }

    [Fact]
    public void WriteSinkRunTracker_ApiLogsMiddlewareAcrossThreeEndpointsWith401_IsPerRequestPipelineWrite_EvenWhenAdminListsLogs()
    {
        using ServiceProvider sp = BuildProvider();
        WriteSinkRunTracker tracker = WriteSinkRunTracker.FromServices(sp);

        // Admin reads ApiLogs (200 OK).
        _ = tracker.Summarize(
            "GET /api/admin/api-logs",
            callerKey: "Admin",
            succeeded: true,
            refusedBeforeHandler: false,
            commands: [new ObservedSqlCommand("SELECT", "ApiLogs", "SELECT * FROM \"ApiLogs\"", false, DateTimeOffset.UtcNow)]);

        const string middlewareSql = "INSERT INTO \"ApiLogs\" (\"Method\", \"Path\", \"StatusCode\") VALUES (@p0, @p1, @p2)";
        ObservedSqlCommand insertCmd = new("INSERT", "ApiLogs", middlewareSql, false, DateTimeOffset.UtcNow);

        // 3 distinct endpoints emit the same INSERT shape; endpoint 1 was refused with 401.
        _ = tracker.RecordCommandsAndObserve("GET /api/orders", "Anonymous", succeeded: false, refusedBeforeHandler: true, [insertCmd]);
        _ = tracker.RecordCommandsAndObserve("GET /api/invoices", "Admin", succeeded: true, refusedBeforeHandler: false, [insertCmd]);
        bool promoted = tracker.RecordCommandsAndObserve("POST /api/shipments", "Attacker", succeeded: true, refusedBeforeHandler: false, [insertCmd]);

        promoted.Should().BeTrue();

        foreach (string caller in new[] { "Anonymous", "Admin", "Attacker" })
        {
            ScopedSqlCommandSummary summary = tracker.Summarize(
                "GET /api/orders",
                callerKey: caller,
                succeeded: caller != "Anonymous",
                refusedBeforeHandler: caller == "Anonymous",
                commands: [insertCmd]);
            summary.WriteCount.Should().Be(0);
            summary.PassiveWriteCount.Should().Be(1);
            summary.PassiveWriteReasons.Should().Equal([WriteSinkPassiveReason.PerRequestPipelineWrite]);
        }
    }

    [Fact]
    public void WriteSinkRunTracker_DomainInsertReadBackByAttackerIsSubstantive_AdminOnlyReadDoesNotCount_AndUnreadDomainSinkIsWriteOnlySink()
    {
        using ServiceProvider sp = BuildProvider();
        WriteSinkRunTracker tracker = WriteSinkRunTracker.FromServices(sp);

        // Admin reads AuditLogs (200 OK); attacker gets 403 on AuditLogs.
        _ = tracker.RecordCommandsAndObserve(
            "GET /api/admin/audit-logs",
            callerKey: "Admin",
            succeeded: true,
            refusedBeforeHandler: false,
            [new ObservedSqlCommand("SELECT", "AuditLogs", "SELECT * FROM \"AuditLogs\"", false, DateTimeOffset.UtcNow)]);
        _ = tracker.RecordCommandsAndObserve(
            "GET /api/admin/audit-logs",
            callerKey: "Attacker",
            succeeded: false,
            refusedBeforeHandler: true,
            [new ObservedSqlCommand("SELECT", "AuditLogs", "SELECT * FROM \"AuditLogs\"", false, DateTimeOffset.UtcNow)]);

        // Attacker writes AuditLogs on 1 endpoint -> STILL passive WriteOnlySink (admin's read does not count).
        ScopedSqlCommandSummary auditWriteByAttacker = tracker.Summarize(
            "POST /api/action",
            callerKey: "Attacker",
            succeeded: true,
            refusedBeforeHandler: false,
            [new ObservedSqlCommand("INSERT", "AuditLogs", "INSERT INTO \"AuditLogs\" (\"Action\") VALUES (@p0)", false, DateTimeOffset.UtcNow)]);
        auditWriteByAttacker.WriteCount.Should().Be(0);
        auditWriteByAttacker.PassiveWriteCount.Should().Be(1);
        auditWriteByAttacker.PassiveWriteReasons.Should().Equal([WriteSinkPassiveReason.WriteOnlySink]);

        // Attacker reads StandaloneNotes (200 OK), then inserts into StandaloneNotes on 1 endpoint -> substantive!
        _ = tracker.RecordCommandsAndObserve(
            "GET /api/notes",
            callerKey: "Attacker",
            succeeded: true,
            refusedBeforeHandler: false,
            [new ObservedSqlCommand("SELECT", "StandaloneNotes", "SELECT * FROM \"StandaloneNotes\"", false, DateTimeOffset.UtcNow)]);
        ScopedSqlCommandSummary noteWriteByAttacker = tracker.Summarize(
            "POST /api/notes",
            callerKey: "Attacker",
            succeeded: true,
            refusedBeforeHandler: false,
            [new ObservedSqlCommand("INSERT", "StandaloneNotes", "INSERT INTO \"StandaloneNotes\" (\"Body\") VALUES (@p0)", false, DateTimeOffset.UtcNow)]);
        noteWriteByAttacker.WriteCount.Should().Be(1);
        noteWriteByAttacker.WriteTables.Should().Equal(["StandaloneNotes"]);
        noteWriteByAttacker.PassiveWriteCount.Should().Be(0);

        // Domain-named write-only sink (BillingDispatchArchives) never read -> passive WriteOnlySink.
        ScopedSqlCommandSummary domainSinkSummary = tracker.Summarize(
            "POST /api/billing",
            callerKey: "Attacker",
            succeeded: true,
            refusedBeforeHandler: false,
            [new ObservedSqlCommand("INSERT", "BillingDispatchArchives", "INSERT INTO \"BillingDispatchArchives\" (\"Payload\") VALUES (@p0)", false, DateTimeOffset.UtcNow)]);
        domainSinkSummary.WriteCount.Should().Be(0);
        domainSinkSummary.PassiveWriteCount.Should().Be(1);
        domainSinkSummary.PassiveWriteReasons.Should().Equal([WriteSinkPassiveReason.WriteOnlySink]);

        // UPDATE / DELETE on BillingDispatchArchives or AuditLogs ALWAYS count as substantive.
        ScopedSqlCommandSummary deleteSummary = tracker.Summarize(
            "DELETE /api/billing/1",
            callerKey: "Attacker",
            succeeded: true,
            refusedBeforeHandler: false,
            [new ObservedSqlCommand("DELETE", "BillingDispatchArchives", "DELETE FROM \"BillingDispatchArchives\" WHERE \"Id\" = @p0", false, DateTimeOffset.UtcNow)]);
        deleteSummary.WriteCount.Should().Be(1);
        deleteSummary.DeleteCount.Should().Be(1);
        deleteSummary.PassiveWriteCount.Should().Be(0);
    }

    [Fact]
    public void InsideOutDifferentialOracle_ClassifiesEntityStructurally_NotByNameList()
    {
        using ServiceProvider sp = BuildProvider();
        SecurityEntityOwnershipResolver resolver = SecurityEntityOwnershipResolver.GetOrBuild(sp);
        MuonroiSecurityTestOptions options = new();

        // Isolated unread entity (regardless of domain name) -> WriteOnlySink.
        InsideOutDifferentialOracle.ClassifyPassiveObservabilityEntity(
            nameof(SimDomainSinkArchive),
            "BillingDispatchArchives",
            options,
            resolver).Should().Be(WriteSinkPassiveReason.WriteOnlySink);

        // User entity -> always substantive (None).
        InsideOutDifferentialOracle.ClassifyPassiveObservabilityEntity(
            nameof(SimUser),
            "Users",
            options,
            resolver).Should().Be(WriteSinkPassiveReason.None);

        // Explicit SubstantiveWriteTableNames override always wins.
        options.SubstantiveWriteTableNames.Add("BillingDispatchArchives");
        InsideOutDifferentialOracle.ClassifyPassiveObservabilityEntity(
            nameof(SimDomainSinkArchive),
            "BillingDispatchArchives",
            options,
            resolver).Should().Be(WriteSinkPassiveReason.None);
    }
}
