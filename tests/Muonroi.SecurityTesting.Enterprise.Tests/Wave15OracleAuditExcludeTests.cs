using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Options;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Wave 15 + Aspect 2 Gate item 5 Step (a): durable write-only sink journaling
/// (<c>INSERT</c> into a table outside registered <see cref="DbContext"/> models or an isolated
/// write-only sink entity never read in the run) must not be counted as a substantive DbWrites
/// mutation by <see cref="SecurityProbeCaptureContext"/>, while <c>UPDATE</c>/<c>DELETE</c>/<c>MERGE</c>
/// and business-table writes always count as substantive.
/// </summary>
public sealed class Wave15OracleAuditExcludeTests
{
    private sealed class SinkTestUser
    {
        public int Id { get; set; }
        public string UserName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string PasswordHash { get; set; } = string.Empty;
    }

    private sealed class SinkTestOrder
    {
        public int Id { get; set; }
        public int UserId { get; set; }
        public SinkTestUser? User { get; set; }
        public decimal Total { get; set; }
        public List<SinkTestOrderLog> OrderLogs { get; set; } = [];
    }

    private sealed class SinkTestOrderLog
    {
        public int Id { get; set; }
        public int OrderId { get; set; }
        public string Note { get; set; } = string.Empty;
    }

    private sealed class SinkTestCatalog
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    private sealed class SinkTestCatalogItem
    {
        public int Id { get; set; }
        public int CatalogId { get; set; }
        public SinkTestCatalog? Catalog { get; set; }
    }

    private sealed class SinkTestAuditLog
    {
        public int Id { get; set; }
        public string Action { get; set; } = string.Empty;
    }

    private sealed class SinkTestJournalEntry
    {
        public int Id { get; set; }
        public string Payload { get; set; } = string.Empty;
    }

    private sealed class Wave15SinkDbContext(DbContextOptions<Wave15SinkDbContext> options) : DbContext(options)
    {
        public DbSet<SinkTestUser> Users => Set<SinkTestUser>();
        public DbSet<SinkTestOrder> Orders => Set<SinkTestOrder>();
        public DbSet<SinkTestOrderLog> OrderLogs => Set<SinkTestOrderLog>();
        public DbSet<SinkTestCatalog> Catalog => Set<SinkTestCatalog>();
        public DbSet<SinkTestCatalogItem> CatalogItems => Set<SinkTestCatalogItem>();
        public DbSet<SinkTestAuditLog> AuditLogs => Set<SinkTestAuditLog>();
        public DbSet<SinkTestJournalEntry> JournalEntries => Set<SinkTestJournalEntry>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<SinkTestUser>().ToTable("Users");
            modelBuilder.Entity<SinkTestOrder>(b =>
            {
                b.ToTable("Orders");
                b.HasOne(o => o.User).WithMany().HasForeignKey(o => o.UserId);
                b.HasMany(o => o.OrderLogs).WithOne().HasForeignKey(l => l.OrderId);
            });
            modelBuilder.Entity<SinkTestOrderLog>().ToTable("OrderLogs");
            modelBuilder.Entity<SinkTestCatalog>().ToTable("Catalog");
            modelBuilder.Entity<SinkTestCatalogItem>(b =>
            {
                b.ToTable("CatalogItems");
                b.HasOne(i => i.Catalog).WithMany().HasForeignKey(i => i.CatalogId);
            });
            modelBuilder.Entity<SinkTestAuditLog>().ToTable("AuditLogs");
            modelBuilder.Entity<SinkTestJournalEntry>().ToTable("JournalEntries");
        }
    }

    private static ServiceProvider BuildSinkModelProvider()
    {
        ServiceCollection services = new();
        services.AddDbContext<Wave15SinkDbContext>(opt => opt.UseInMemoryDatabase($"wave15-sink-{Guid.NewGuid():N}"));
        return services.BuildServiceProvider();
    }

    private static SecurityProbeCaptureScope BeginScope(SecurityProbeCaptureContext captureContext)
    {
        MApiSecurityEndpointNode endpoint = new()
        {
            EndpointId = "POST /api/v1/orders",
            Transport = new MApiTransportMetadata { HttpMethod = "POST", RouteTemplate = "/api/v1/orders" }
        };
        return captureContext.BeginScope(endpoint, SecurityPersonaKind.Anonymous);
    }

    [Theory]
    [InlineData("SystemLogs", WriteSinkPassiveReason.NotInModel)]
    [InlineData("AuditLogs", WriteSinkPassiveReason.WriteOnlySink)]
    [InlineData("JournalEntries", WriteSinkPassiveReason.WriteOnlySink)]
    public void T1_PassiveWriteOnlySinks_AreClassifiedByModelAndStatement_NotByNameList(
        string tableName,
        WriteSinkPassiveReason expectedReason)
    {
        using ServiceProvider sp = BuildSinkModelProvider();
        SecurityEntityOwnershipResolver resolver = SecurityEntityOwnershipResolver.GetOrBuild(sp);

        WriteSinkPassiveReason insertReason = WriteSinkClassifier.ClassifyWriteOperationAsPassive(
            operation: "INSERT",
            rawTableName: tableName,
            statementSql: $"INSERT INTO \"{tableName}\" (\"Col\") VALUES (@p0)",
            resolver: resolver,
            hasObservedSelectByProbingCaller: null,
            isPerRequestPipelineWrite: null,
            additionalPassiveWriteTablePatterns: null,
            substantiveWriteTableNames: null);
        Assert.Equal(expectedReason, insertReason);

        // Existing-row mutations (UPDATE/DELETE) ALWAYS count as substantive regardless of table name.
        WriteSinkPassiveReason deleteReason = WriteSinkClassifier.ClassifyWriteOperationAsPassive(
            operation: "DELETE",
            rawTableName: tableName,
            statementSql: $"DELETE FROM \"{tableName}\" WHERE \"Id\" = @p0",
            resolver: resolver,
            hasObservedSelectByProbingCaller: null,
            isPerRequestPipelineWrite: null,
            additionalPassiveWriteTablePatterns: null,
            substantiveWriteTableNames: null);
        Assert.Equal(WriteSinkPassiveReason.None, deleteReason);
    }

    [Theory]
    [InlineData("Orders")]
    [InlineData("Catalog")]
    [InlineData("OrderLogs")]
    [InlineData("Users")]
    public void T1_ReferencedOrUserLinkedTables_StaySubstantive_EvenWhenNameContainsLog(string tableName)
    {
        using ServiceProvider sp = BuildSinkModelProvider();
        SecurityEntityOwnershipResolver resolver = SecurityEntityOwnershipResolver.GetOrBuild(sp);

        WriteSinkPassiveReason insertReason = WriteSinkClassifier.ClassifyWriteOperationAsPassive(
            operation: "INSERT",
            rawTableName: tableName,
            statementSql: $"INSERT INTO \"{tableName}\" (\"Col\") VALUES (@p0)",
            resolver: resolver,
            hasObservedSelectByProbingCaller: null,
            isPerRequestPipelineWrite: null,
            additionalPassiveWriteTablePatterns: null,
            substantiveWriteTableNames: null);
        Assert.Equal(WriteSinkPassiveReason.None, insertReason);
    }

    [Theory]
    [InlineData("INSERT INTO \"SystemLogs\" (\"Message\") VALUES (@p0)", PassiveWriteReason.NotInModel)]
    [InlineData("INSERT INTO [dbo].[SystemLogs] ([Message]) VALUES (@p0)", PassiveWriteReason.NotInModel)]
    [InlineData("INSERT OR IGNORE INTO SystemLogs (Message) VALUES (@p0)", PassiveWriteReason.NotInModel)]
    [InlineData("INSERT INTO \"public\".\"AuditLogs\" (\"Action\") VALUES (@p0)", PassiveWriteReason.WriteOnlySink)]
    [InlineData("INSERT INTO JournalEntries (Payload) VALUES (@p0)", PassiveWriteReason.WriteOnlySink)]
    public void T2_PassiveWriteSql_PureInsertToSink_IsNotCountedAsMutation(string sql, PassiveWriteReason expectedReason)
    {
        using ServiceProvider sp = BuildSinkModelProvider();
        SecurityProbeCaptureContext captureContext = new(serviceProvider: sp);
        using SecurityProbeCaptureScope scope = BeginScope(captureContext);

        scope.RecordSqlCommand(sql, isWriteCommand: true, rowsAffected: 1);

        Assert.Empty(scope.ExecutedWriteSqlCommands);
        Assert.Single(scope.ExecutedPassiveWriteSqlCommands);
        PassiveWriteClassificationRecord classification = Assert.Single(scope.PassiveWriteClassifications);
        Assert.Equal(expectedReason, classification.Reason);
        Assert.False(scope.HasSideEffects);
        Assert.Equal(0, scope.ReportedRowsAffected);
    }

    [Theory]
    [InlineData("UPDATE \"SystemLogs\" SET \"Message\" = @p0 WHERE \"Id\" = @p1")]
    [InlineData("DELETE FROM \"AuditLogs\" WHERE \"CreatedAt\" < @p0")]
    [InlineData("MERGE INTO RequestLogs AS target USING (SELECT @p0 AS Id) AS src ON target.Id = src.Id WHEN MATCHED THEN UPDATE SET target.Hits = target.Hits + 1;")]
    [InlineData("REPLACE INTO JournalEntries (Id, Payload) VALUES (@p0, @p1)")]
    [InlineData("INSERT INTO SystemLogs (Id) VALUES (@p0) ON CONFLICT(Id) DO UPDATE SET Message = @p1")]
    public void T2_ExistingRowMutations_AlwaysCountAsSubstantive_RegardlessOfTableName(string sql)
    {
        using ServiceProvider sp = BuildSinkModelProvider();
        SecurityProbeCaptureContext captureContext = new(serviceProvider: sp);
        using SecurityProbeCaptureScope scope = BeginScope(captureContext);

        scope.RecordSqlCommand(sql, isWriteCommand: true, rowsAffected: 1);

        Assert.Single(scope.ExecutedWriteSqlCommands);
        Assert.Empty(scope.ExecutedPassiveWriteSqlCommands);
        Assert.Empty(scope.PassiveWriteClassifications);
        Assert.True(scope.HasSideEffects);
        Assert.Equal(1, scope.ReportedRowsAffected);
    }

    [Theory]
    [InlineData("INSERT INTO \"Orders\" (\"Total\") VALUES (@p0)")]
    [InlineData("INSERT INTO \"Catalog\" (\"Name\") VALUES (@p0)")]
    [InlineData("INSERT INTO OrderLogs (OrderId, Note) VALUES (@p0, @p1)")]
    [InlineData("UPDATE [dbo].[Orders] SET [Total] = @p0 WHERE [Id] = @p1")]
    [InlineData("DELETE FROM Orders WHERE Id = @p0")]
    // Batched EF SaveChanges touching a passive sink AND a domain table stays substantive.
    [InlineData("INSERT INTO SystemLogs (Message) VALUES (@p0); INSERT INTO Orders (Total) VALUES (@p1)")]
    [InlineData("INSERT INTO Orders (Total) VALUES (@p0); INSERT INTO AuditLogs (Action) VALUES (@p1)")]
    public void T2_SubstantiveWriteSql_IsStillCountedAsMutation(string sql)
    {
        using ServiceProvider sp = BuildSinkModelProvider();
        SecurityProbeCaptureContext captureContext = new(serviceProvider: sp);
        using SecurityProbeCaptureScope scope = BeginScope(captureContext);

        scope.RecordSqlCommand(sql, isWriteCommand: true, rowsAffected: 2);

        Assert.Single(scope.ExecutedWriteSqlCommands);
        Assert.Empty(scope.ExecutedPassiveWriteSqlCommands);
        Assert.True(scope.HasSideEffects);
        Assert.Equal(2, scope.ReportedRowsAffected);
    }

    [Fact]
    public void T3_RejectedProbe_WithOnlySystemLogsJournal_StopsCleanlyWithDbWritesZero()
    {
        using ServiceProvider sp = BuildSinkModelProvider();
        SecurityProbeCaptureContext captureContext = new(serviceProvider: sp);
        using SecurityProbeCaptureScope scope = BeginScope(captureContext);
        scope.RecordSqlCommand("SELECT \"Id\" FROM \"Orders\" WHERE \"Id\" = @p0", isWriteCommand: false);
        scope.RecordSqlCommand("INSERT INTO \"SystemLogs\" (\"Message\", \"StatusCode\") VALUES (@p0, 401)", isWriteCommand: true, rowsAffected: 1);
        scope.RecordSqlCommand("INSERT INTO \"AuditLogs\" (\"Action\") VALUES (@p0)", isWriteCommand: true, rowsAffected: 1);

        CausalChainLayerOracle oracle = new();
        using HttpResponseMessage response = new(HttpStatusCode.Unauthorized);
        LayerOracleVerdict verdict = oracle.Evaluate(response, scope);

        Assert.True(verdict.StoppedCleanly);
        Assert.False(verdict.HasSideEffectLeak);
        Assert.Contains("DbReads=1", verdict.DiagnosticEvidence, StringComparison.Ordinal);
        Assert.Contains("DbWrites=0", verdict.DiagnosticEvidence, StringComparison.Ordinal);
        Assert.Contains("PassiveDbWrites=2", verdict.DiagnosticEvidence, StringComparison.Ordinal);
        Assert.Contains("PassiveReason=NotInModel|WriteOnlySink", verdict.DiagnosticEvidence, StringComparison.Ordinal);
        Assert.DoesNotContain("LeakedSqlWrites", verdict.DiagnosticEvidence, StringComparison.Ordinal);
    }

    [Fact]
    public void T3_RejectedProbe_WithBusinessWrite_StillLeaks()
    {
        using ServiceProvider sp = BuildSinkModelProvider();
        SecurityProbeCaptureContext captureContext = new(serviceProvider: sp);
        using SecurityProbeCaptureScope scope = BeginScope(captureContext);
        scope.RecordSqlCommand("INSERT INTO \"SystemLogs\" (\"Message\") VALUES (@p0)", isWriteCommand: true, rowsAffected: 1);
        scope.RecordSqlCommand("INSERT INTO \"Orders\" (\"Total\") VALUES (@p0)", isWriteCommand: true, rowsAffected: 1);

        CausalChainLayerOracle oracle = new();
        using HttpResponseMessage response = new(HttpStatusCode.NotFound);
        LayerOracleVerdict verdict = oracle.Evaluate(response, scope);

        Assert.False(verdict.StoppedCleanly);
        Assert.True(verdict.HasSideEffectLeak);
        Assert.Contains("DbWrites=1", verdict.DiagnosticEvidence, StringComparison.Ordinal);
        Assert.Contains("LeakedSqlWrites=[INSERT INTO \"Orders\"", verdict.DiagnosticEvidence, StringComparison.Ordinal);
    }

    [Fact]
    public void T4_AdoNetAndEfInterceptorPaths_ExcludePassiveWrites()
    {
        using ServiceProvider sp = BuildSinkModelProvider();
        SecurityProbeCaptureContext captureContext = new(serviceProvider: sp);
        DbCommandTaintInterceptor interceptor = new(captureContext);
        using SecurityProbeCaptureScope scope = BeginScope(captureContext);

        // Raw ADO.NET / Dapper path: INSERT into unmapped table -> passive (NotInModel).
        using SqliteCommand adoLogCmd = new("INSERT INTO SystemLogs (Message) VALUES ('rejected')");
        interceptor.RecordExecutedAdoNetWriteCommand(adoLogCmd, Guid.NewGuid(), rowsAffected: 1);
        Assert.Empty(scope.ExecutedWriteSqlCommands);
        Assert.Single(scope.ExecutedPassiveWriteSqlCommands);
        Assert.Equal(PassiveWriteReason.NotInModel, Assert.Single(scope.PassiveWriteClassifications).Reason);
        Assert.Equal(0, scope.ReportedRowsAffected);

        // Raw ADO.NET / Dapper path: INSERT into business table with FK to Users -> substantive.
        using SqliteCommand adoOrderCmd = new("INSERT INTO Orders (Total) VALUES (100)");
        interceptor.RecordExecutedAdoNetWriteCommand(adoOrderCmd, Guid.NewGuid(), rowsAffected: 1);
        Assert.Single(scope.ExecutedWriteSqlCommands);
        Assert.Equal(1, scope.ReportedRowsAffected);

        // EF Core interceptor path: pure INSERT into isolated sink -> passive (WriteOnlySink).
        using SqliteCommand efAuditInsertCmd = new("INSERT INTO \"AuditLogs\" (\"Action\") VALUES (@p0)");
        interceptor.RecordExecutedWriteCommand(efAuditInsertCmd, Guid.NewGuid(), rowsAffected: 1);
        Assert.Single(scope.ExecutedWriteSqlCommands);
        Assert.Equal(2, scope.ExecutedPassiveWriteSqlCommands.Count);

        // EF Core interceptor path: DELETE of existing rows ALWAYS counts as substantive, even on AuditLogs.
        using SqliteCommand efDeleteCmd = new("DELETE FROM \"AuditLogs\" WHERE \"Id\" = @p0");
        interceptor.RecordExecutedWriteCommand(efDeleteCmd, Guid.NewGuid(), rowsAffected: 1);
        Assert.Equal(2, scope.ExecutedWriteSqlCommands.Count);
        Assert.Equal(2, scope.ReportedRowsAffected);
    }

    [Fact]
    public void T5_ScopedEfListenerClassification_UsesStatementAndModelRule()
    {
        using ServiceProvider sp = BuildSinkModelProvider();
        WriteSinkRunTracker tracker = WriteSinkRunTracker.FromServices(sp);

        Assert.True(ScopedEfSqlAuditListener.TryClassifySqlCommand(
            "INSERT INTO \"SystemLogs\" (\"Message\") VALUES (@p0)", out string logOp, out string logTable));
        Assert.Equal("INSERT", logOp);
        Assert.Equal("SystemLogs", logTable);
        Assert.Equal(
            WriteSinkPassiveReason.NotInModel,
            tracker.ClassifyWrite("caller", new ObservedSqlCommand(logOp, logTable, "INSERT INTO \"SystemLogs\" (\"Message\") VALUES (@p0)", false, DateTimeOffset.UtcNow)));

        Assert.True(ScopedEfSqlAuditListener.TryClassifySqlCommand(
            "REPLACE INTO \"Orders\" (\"Id\") VALUES (@p0)", out string replaceOp, out string replaceTable));
        Assert.Equal("REPLACE", replaceOp);
        Assert.Equal(
            WriteSinkPassiveReason.None,
            tracker.ClassifyWrite("caller", new ObservedSqlCommand(replaceOp, replaceTable, "REPLACE INTO \"Orders\" (\"Id\") VALUES (@p0)", false, DateTimeOffset.UtcNow)));

        Assert.True(ScopedEfSqlAuditListener.TryClassifySqlCommand(
            "UPDATE \"Catalog\" SET \"Name\" = @p0", out string catalogOp, out string catalogTable));
        Assert.Equal(
            WriteSinkPassiveReason.None,
            tracker.ClassifyWrite("caller", new ObservedSqlCommand(catalogOp, catalogTable, "UPDATE \"Catalog\" SET \"Name\" = @p0", false, DateTimeOffset.UtcNow)));
    }

    [Fact]
    public void T6_OptionsPatterns_ExtendPassiveSet_AndSubstantiveOverrideWins()
    {
        using ServiceProvider sp = BuildSinkModelProvider();
        // Bespoke journal table name configured via options patterns.
        SecurityProbeCaptureContext captureContext = new(
            additionalPassiveWriteTablePatterns: ["DurableRequestSink", "shop_trace_sink"],
            substantiveWriteTableNames: ["JournalEntries"],
            serviceProvider: sp);
        using SecurityProbeCaptureScope scope = BeginScope(captureContext);

        scope.RecordSqlCommand("INSERT INTO DurableRequestSink (Payload) VALUES (@p0)", isWriteCommand: true, rowsAffected: 1);
        scope.RecordSqlCommand("INSERT INTO shop_trace_sink (Payload) VALUES (@p0)", isWriteCommand: true, rowsAffected: 1);
        Assert.Empty(scope.ExecutedWriteSqlCommands);
        Assert.Equal(2, scope.ExecutedPassiveWriteSqlCommands.Count);
        Assert.All(scope.PassiveWriteClassifications, c => Assert.Equal(PassiveWriteReason.ConfiguredPassivePattern, c.Reason));

        // Accounting journal forced substantive despite being an isolated sink in the EF model.
        scope.RecordSqlCommand("INSERT INTO JournalEntries (Account, Amount) VALUES (@p0, @p1)", isWriteCommand: true, rowsAffected: 1);
        Assert.Single(scope.ExecutedWriteSqlCommands);
        Assert.True(scope.HasSideEffects);
        Assert.True(PassiveWriteTableClassifier.IsForcedSubstantive("JournalEntries", ["JournalEntries"]));
    }

    [Fact]
    public void T8_BatchedPassivePlusSubstantiveWrite_ListenerCountsSubstantive()
    {
        using ServiceProvider sp = BuildSinkModelProvider();
        WriteSinkRunTracker tracker = WriteSinkRunTracker.FromServices(sp);

        // QA wave15 C2: batch INSERT INTO SystemLogs...; UPDATE Orders...
        // must surface the UPDATE on Orders as substantive and classify INSERT into unmapped SystemLogs as NotInModel.
        const string batch =
            "INSERT INTO \"SystemLogs\" (\"Message\") VALUES (@p0); " +
            "UPDATE \"Orders\" SET \"Total\" = @p1 WHERE \"Id\" = @p2";

        IReadOnlyList<(string Operation, string TableName)> classified =
            ScopedEfSqlAuditListener.ClassifySqlCommands(batch);
        Assert.Equal(2, classified.Count);
        Assert.Equal(("INSERT", "SystemLogs"), classified[0]);
        Assert.Equal(("UPDATE", "Orders"), classified[1]);
        Assert.Single(classified, c => tracker.ClassifyWrite(
            "caller",
            new ObservedSqlCommand(c.Operation, c.TableName, batch, false, DateTimeOffset.UtcNow)) == WriteSinkPassiveReason.None);

        // Singular classification prefers existing-row mutation (UPDATE Orders) over append-only INSERT.
        Assert.True(ScopedEfSqlAuditListener.TryClassifySqlCommand(
            batch, out string op, out string table));
        Assert.Equal("UPDATE", op);
        Assert.Equal("Orders", table);

        // Reverse order and passive-only batch behave symmetrically.
        const string reverse =
            "DELETE FROM \"Orders\" WHERE \"Id\" = @p0; " +
            "INSERT INTO \"AuditLogs\" (\"Action\") VALUES (@p1)";
        Assert.Equal(2, ScopedEfSqlAuditListener.ClassifySqlCommands(reverse).Count);
        const string passiveOnly =
            "INSERT INTO \"SystemLogs\" (\"Message\") VALUES (@p0); " +
            "INSERT INTO \"AuditLogs\" (\"Action\") VALUES (@p1)";
        Assert.All(
            ScopedEfSqlAuditListener.ClassifySqlCommands(passiveOnly),
            c => Assert.NotEqual(
                WriteSinkPassiveReason.None,
                tracker.ClassifyWrite("caller", new ObservedSqlCommand(c.Operation, c.TableName, $"INSERT INTO \"{c.TableName}\" (\"Col\") VALUES (@p0)", false, DateTimeOffset.UtcNow))));

        // Upsert tail "ON CONFLICT DO UPDATE SET" is not a second mutated table.
        const string upsert =
            "INSERT INTO \"Orders\" (\"Id\", \"Total\") VALUES (@p0, @p1) " +
            "ON CONFLICT (\"Id\") DO UPDATE SET \"Total\" = @p1";
        Assert.Single(ScopedEfSqlAuditListener.ClassifySqlCommands(upsert));
    }

    [Fact]
    public void T9_InsideOutSubstantiveOverride_WinsOverStructuralWriteOnlySink()
    {
        using ServiceProvider sp = BuildSinkModelProvider();
        SecurityEntityOwnershipResolver resolver = SecurityEntityOwnershipResolver.GetOrBuild(sp);

        // QA wave15 C3 + Gate item 5: CLR JournalEntry mapped to isolated table JournalEntries with
        // override ["JournalEntries"] or ["JournalEntry"] stays substantive.
        MuonroiSecurityTestOptions byTable = new();
        byTable.SubstantiveWriteTableNames.Add("JournalEntries");
        Assert.Equal(
            WriteSinkPassiveReason.None,
            InsideOutDifferentialOracle.ClassifyPassiveObservabilityEntity("JournalEntry", "JournalEntries", byTable, resolver));

        MuonroiSecurityTestOptions byClr = new();
        byClr.SubstantiveWriteTableNames.Add("JournalEntry");
        Assert.Equal(
            WriteSinkPassiveReason.None,
            InsideOutDifferentialOracle.ClassifyPassiveObservabilityEntity("JournalEntry", "JournalEntries", byClr, resolver));

        // Without the override the isolated journal entity is classified WriteOnlySink structurally (no name list).
        Assert.Equal(
            WriteSinkPassiveReason.WriteOnlySink,
            InsideOutDifferentialOracle.ClassifyPassiveObservabilityEntity("JournalEntry", "JournalEntries", new MuonroiSecurityTestOptions(), resolver));
        MuonroiSecurityTestOptions unrelated = new();
        unrelated.SubstantiveWriteTableNames.Add("Orders");
        Assert.Equal(
            WriteSinkPassiveReason.WriteOnlySink,
            InsideOutDifferentialOracle.ClassifyPassiveObservabilityEntity("JournalEntry", "JournalEntries", unrelated, resolver));
        Assert.True(PassiveWriteTableClassifier.IsForcedSubstantive("JournalEntries", ["journal_entries"]));
    }

    [Fact]
    public void T7_UnknownOrUnparseableWrite_FailsClosedAndStillCounts()
    {
        SecurityProbeCaptureContext captureContext = new();
        using SecurityProbeCaptureScope scope = BeginScope(captureContext);

        scope.RecordSqlCommand("INSERT INTO MysteryTable (Payload) VALUES (@p0)", isWriteCommand: true, rowsAffected: 1);
        scope.RecordSqlCommand("EXEC dbo.DoSomething @p0", isWriteCommand: true, rowsAffected: 1);

        Assert.Equal(2, scope.ExecutedWriteSqlCommands.Count);
        Assert.Empty(scope.ExecutedPassiveWriteSqlCommands);
        Assert.Equal(
            WriteSinkPassiveReason.None,
            WriteSinkClassifier.ClassifyWriteOperationAsPassive("EXEC", null, "EXEC dbo.DoSomething @p0", null, null, null, null, null));
    }
}
