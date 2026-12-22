using System.Net;
using Microsoft.Data.Sqlite;
using Muonroi.Core.Abstractions.SecurityTesting;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Tests;

/// <summary>
/// Wave 15: durable log/audit/telemetry journaling (for example <c>INSERT INTO SystemLogs</c>
/// appended for every request, including correctly rejected 401/403/404 probes) must never be
/// counted as a substantive DbWrites mutation by any oracle, while business-table writes —
/// including names that merely contain the letters "log" — must still count.
/// </summary>
public sealed class Wave15OracleAuditExcludeTests
{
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
    [InlineData("SystemLogs")]
    [InlineData("SystemLog")]
    [InlineData("system_logs")]
    [InlineData("AuditLogs")]
    [InlineData("AuditLog")]
    [InlineData("SystemAuditEntries")]
    [InlineData("SecurityAuditTrail")]
    [InlineData("TenantAuditLogs")]
    [InlineData("RequestLogs")]
    [InlineData("RequestLog")]
    [InlineData("ApiLogs")]
    [InlineData("AccessLogs")]
    [InlineData("HttpLogs")]
    [InlineData("GatewayLogs")]
    [InlineData("LogEntries")]
    [InlineData("JournalEntries")]
    [InlineData("RequestJournal")]
    [InlineData("TelemetryEvents")]
    [InlineData("ObservabilityLogs")]
    [InlineData("MPermissionAuditLogs")]
    [InlineData("ApiRequestLog")]
    [InlineData("Logs")]
    [InlineData("__EFMigrationsHistory")]
    [InlineData("EventOutbox")]
    [InlineData("InboxMessages")]
    public void T1_PassiveLogAuditTelemetryTables_AreClassifiedPassive_Everywhere(string tableName)
    {
        Assert.True(PassiveWriteTableClassifier.IsPassiveTable(tableName), tableName);
        Assert.True(DbCommandTaintInterceptor.IsPassiveAuditOrTelemetryTable(tableName), tableName);
        Assert.True(ScopedEfSqlAuditListener.IsTelemetryOrInfrastructureTable(tableName), tableName);
    }

    [Theory]
    [InlineData("Orders")]
    [InlineData("Catalog")]
    [InlineData("CatalogItems")]
    [InlineData("OrderLogs")]
    [InlineData("OrderLog")]
    [InlineData("BlogPosts")]
    [InlineData("MRolePermissions")]
    [InlineData("Users")]
    [InlineData("LoginAttempts")]
    [InlineData("Workspaces")]
    public void T1_BusinessTables_StaySubstantive_EvenWhenNameContainsLog(string tableName)
    {
        Assert.False(PassiveWriteTableClassifier.IsPassiveTable(tableName), tableName);
        Assert.False(DbCommandTaintInterceptor.IsPassiveAuditOrTelemetryTable(tableName), tableName);
        Assert.False(ScopedEfSqlAuditListener.IsTelemetryOrInfrastructureTable(tableName), tableName);
    }

    [Theory]
    [InlineData("INSERT INTO \"SystemLogs\" (\"Message\") VALUES (@p0)")]
    [InlineData("INSERT INTO [dbo].[SystemLogs] ([Message]) VALUES (@p0)")]
    [InlineData("INSERT INTO \"public\".\"audit_logs\" (\"Action\") VALUES (@p0)")]
    [InlineData("INSERT OR IGNORE INTO SystemLogs (Message) VALUES (@p0)")]
    [InlineData("UPDATE \"SystemLogs\" SET \"Message\" = @p0 WHERE \"Id\" = @p1")]
    [InlineData("DELETE FROM \"AuditLogs\" WHERE \"CreatedAt\" < @p0")]
    [InlineData("MERGE INTO RequestLogs AS target USING (SELECT @p0 AS Id) AS src ON target.Id = src.Id WHEN MATCHED THEN UPDATE SET target.Hits = target.Hits + 1;")]
    [InlineData("REPLACE INTO JournalEntries (Id, Payload) VALUES (@p0, @p1)")]
    [InlineData("INSERT INTO SystemLogs (Id) VALUES (@p0) ON CONFLICT(Id) DO UPDATE SET Message = @p1")]
    public void T2_PassiveWriteSql_EveryVerb_IsNotCountedAsMutation(string sql)
    {
        SecurityProbeCaptureContext captureContext = new();
        using SecurityProbeCaptureScope scope = BeginScope(captureContext);

        scope.RecordSqlCommand(sql, isWriteCommand: true, rowsAffected: 1);

        Assert.Empty(scope.ExecutedWriteSqlCommands);
        Assert.Single(scope.ExecutedPassiveWriteSqlCommands);
        Assert.False(scope.HasSideEffects);
        Assert.Equal(0, scope.ReportedRowsAffected);
        Assert.True(PassiveWriteTableClassifier.IsPassiveWriteSql(sql), sql);
    }

    [Theory]
    [InlineData("INSERT INTO \"Orders\" (\"Total\") VALUES (@p0)")]
    [InlineData("INSERT INTO \"Catalog\" (\"Name\") VALUES (@p0)")]
    [InlineData("INSERT INTO OrderLogs (OrderId, Note) VALUES (@p0, @p1)")]
    [InlineData("UPDATE [dbo].[Orders] SET [Total] = @p0 WHERE [Id] = @p1")]
    [InlineData("DELETE FROM Orders WHERE Id = @p0")]
    // Batched EF SaveChanges touching a journal AND a domain table stays substantive.
    [InlineData("INSERT INTO SystemLogs (Message) VALUES (@p0); INSERT INTO Orders (Total) VALUES (@p1)")]
    [InlineData("INSERT INTO Orders (Total) VALUES (@p0); INSERT INTO AuditLogs (Action) VALUES (@p1)")]
    public void T2_SubstantiveWriteSql_IsStillCountedAsMutation(string sql)
    {
        SecurityProbeCaptureContext captureContext = new();
        using SecurityProbeCaptureScope scope = BeginScope(captureContext);

        scope.RecordSqlCommand(sql, isWriteCommand: true, rowsAffected: 2);

        Assert.Single(scope.ExecutedWriteSqlCommands);
        Assert.Empty(scope.ExecutedPassiveWriteSqlCommands);
        Assert.True(scope.HasSideEffects);
        Assert.Equal(2, scope.ReportedRowsAffected);
        Assert.False(PassiveWriteTableClassifier.IsPassiveWriteSql(sql), sql);
    }

    [Fact]
    public void T3_RejectedProbe_WithOnlySystemLogsJournal_StopsCleanlyWithDbWritesZero()
    {
        SecurityProbeCaptureContext captureContext = new();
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
        Assert.DoesNotContain("LeakedSqlWrites", verdict.DiagnosticEvidence, StringComparison.Ordinal);
    }

    [Fact]
    public void T3_RejectedProbe_WithBusinessWrite_StillLeaks()
    {
        SecurityProbeCaptureContext captureContext = new();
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
        SecurityProbeCaptureContext captureContext = new();
        DbCommandTaintInterceptor interceptor = new(captureContext);
        using SecurityProbeCaptureScope scope = BeginScope(captureContext);

        // Raw ADO.NET / Dapper path (SqlClientDiagnosticListener bridge entry point).
        using SqliteCommand adoLogCmd = new("INSERT INTO SystemLogs (Message) VALUES ('rejected')");
        interceptor.RecordExecutedAdoNetWriteCommand(adoLogCmd, Guid.NewGuid(), rowsAffected: 1);
        Assert.Empty(scope.ExecutedWriteSqlCommands);
        Assert.Single(scope.ExecutedPassiveWriteSqlCommands);
        Assert.Equal(0, scope.ReportedRowsAffected);

        using SqliteCommand adoOrderCmd = new("INSERT INTO Orders (Total) VALUES (100)");
        interceptor.RecordExecutedAdoNetWriteCommand(adoOrderCmd, Guid.NewGuid(), rowsAffected: 1);
        Assert.Single(scope.ExecutedWriteSqlCommands);
        Assert.Equal(1, scope.ReportedRowsAffected);

        // EF Core interceptor path (post-execution recording).
        using SqliteCommand efLogCmd = new("DELETE FROM \"AuditLogs\" WHERE \"Id\" = @p0");
        interceptor.RecordExecutedWriteCommand(efLogCmd, Guid.NewGuid(), rowsAffected: 1);
        Assert.Single(scope.ExecutedWriteSqlCommands);
        Assert.Equal(2, scope.ExecutedPassiveWriteSqlCommands.Count);
    }

    [Fact]
    public void T5_ScopedEfListenerClassification_ExcludesPassiveWritesFromSubstantiveCount()
    {
        Assert.True(ScopedEfSqlAuditListener.TryClassifySqlCommand(
            "INSERT INTO \"SystemLogs\" (\"Message\") VALUES (@p0)", out string logOp, out string logTable));
        Assert.Equal("INSERT", logOp);
        Assert.Equal("SystemLogs", logTable);
        Assert.False(ScopedEfSqlAuditListener.IsSubstantiveWrite(
            new ObservedSqlCommand(logOp, logTable, "sql", false, DateTimeOffset.UtcNow)));

        Assert.True(ScopedEfSqlAuditListener.TryClassifySqlCommand(
            "REPLACE INTO \"Orders\" (\"Id\") VALUES (@p0)", out string replaceOp, out string replaceTable));
        Assert.Equal("REPLACE", replaceOp);
        Assert.True(ScopedEfSqlAuditListener.IsSubstantiveWrite(
            new ObservedSqlCommand(replaceOp, replaceTable, "sql", false, DateTimeOffset.UtcNow)));

        Assert.True(ScopedEfSqlAuditListener.TryClassifySqlCommand(
            "UPDATE \"Catalog\" SET \"Name\" = @p0", out string catalogOp, out string catalogTable));
        Assert.True(ScopedEfSqlAuditListener.IsSubstantiveWrite(
            new ObservedSqlCommand(catalogOp, catalogTable, "sql", false, DateTimeOffset.UtcNow)));
    }

    [Fact]
    public void T6_OptionsPatterns_ExtendPassiveSet_AndSubstantiveOverrideWins()
    {
        // Bespoke journal table name configured via options patterns.
        SecurityProbeCaptureContext captureContext = new(
            additionalPassiveWriteTablePatterns: ["DurableRequestSink", "shop_trace_sink"],
            substantiveWriteTableNames: ["JournalEntries"]);
        using SecurityProbeCaptureScope scope = BeginScope(captureContext);

        scope.RecordSqlCommand("INSERT INTO DurableRequestSink (Payload) VALUES (@p0)", isWriteCommand: true, rowsAffected: 1);
        scope.RecordSqlCommand("INSERT INTO shop_trace_sink (Payload) VALUES (@p0)", isWriteCommand: true, rowsAffected: 1);
        Assert.Empty(scope.ExecutedWriteSqlCommands);
        Assert.Equal(2, scope.ExecutedPassiveWriteSqlCommands.Count);

        // Accounting journal forced substantive despite the built-in journal pattern.
        scope.RecordSqlCommand("INSERT INTO JournalEntries (Account, Amount) VALUES (@p0, @p1)", isWriteCommand: true, rowsAffected: 1);
        Assert.Single(scope.ExecutedWriteSqlCommands);
        Assert.True(scope.HasSideEffects);
        Assert.False(PassiveWriteTableClassifier.IsPassiveTable("JournalEntries", null, ["JournalEntries"]));
        Assert.True(PassiveWriteTableClassifier.IsPassiveTable("JournalEntries"));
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
        Assert.False(PassiveWriteTableClassifier.IsPassiveTable(null));
        Assert.False(PassiveWriteTableClassifier.IsPassiveTable(string.Empty));
        Assert.False(PassiveWriteTableClassifier.IsPassiveWriteSql("EXEC dbo.DoSomething @p0"));
    }
}
