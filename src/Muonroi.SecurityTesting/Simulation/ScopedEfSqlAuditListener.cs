// Public only as cross-package internal contract ([EditorBrowsable(Never)]).
#pragma warning disable CS1591
using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Muonroi.SecurityTesting.Internal;
using Muonroi.SecurityTesting.Sandbox;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Captured SQL read/write command observed in-process via EF Core and ADO.NET/SqlClient
/// <see cref="DiagnosticListener"/> sources without requiring provider-specific package references.
/// </summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed record ObservedSqlCommand(
    string Operation,
    string TableName,
    string CommandText,
    bool HasTenantPredicate,
    DateTimeOffset ObservedAtUtc,
    IReadOnlyList<string>? ReferencedIdValues = null,
    long WriteSequenceNumber = 0,
    IReadOnlyList<string>? UpdatedColumns = null,
    bool HasTenantInsert = false,
    IReadOnlyList<string>? WhereParameterValues = null,
    IReadOnlyList<string>? InsertParameterValues = null,
    int? RowsReadCount = null,
    SqlStatementEvidenceRecord? Statement = null);

/// <summary>
/// Aggregated SQL read/write telemetry computed from captured <see cref="ObservedSqlCommand"/> entries,
/// separating <c>INSERT</c>, <c>UPDATE</c>, and <c>DELETE</c>/<c>MERGE</c> counts as well as per-statement
/// <see cref="SqlStatementEvidenceRecord"/> entries for <see cref="SqlStatementProofOracle"/>.
/// </summary>
internal sealed record ScopedSqlCommandSummary(
    int ReadCount,
    int WriteCount,
    int InsertCount,
    int UpdateCount,
    int DeleteCount,
    IReadOnlyList<string>? WriteTables,
    IReadOnlyList<string>? ReferencedIds,
    IReadOnlyList<string>? MutationReferencedIds,
    IReadOnlyList<string>? InsertReferencedIds,
    IReadOnlyList<PeerSqlWriteEventRecord>? WriteEvents = null,
    IReadOnlyList<string>? ReadTables = null,
    IReadOnlyList<SqlStatementEvidenceRecord>? Statements = null,
    int PassiveWriteCount = 0,
    IReadOnlyList<WriteSinkPassiveReason>? PassiveWriteReasons = null);

/// <summary>
/// Thread-safe, AsyncLocal-scoped EF Core and ADO.NET (<c>SqlClientDiagnosticListener</c>)
/// <see cref="DiagnosticListener"/> observer used by deep simulation modules to verify database reads,
/// mutations, idempotency, SQL taint, and multi-tenant <c>WHERE TenantId</c> scoping across EF Core and Dapper.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public sealed class ScopedEfSqlAuditListener : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private const string EfCoreListenerName = "Microsoft.EntityFrameworkCore";
    private static readonly string EfCoreCommandExecutingEvent = RelationalEventId.CommandExecuting.Name ?? "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting";
    private static readonly string EfCoreCommandExecutedEvent = RelationalEventId.CommandExecuted.Name ?? "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuted";
    private static readonly string EfCoreCommandErrorEvent = RelationalEventId.CommandError.Name ?? "Microsoft.EntityFrameworkCore.Database.Command.CommandError";
    private static readonly string EfCoreDataReaderDisposingEvent = RelationalEventId.DataReaderDisposing.Name ?? "Microsoft.EntityFrameworkCore.Database.Command.DataReaderDisposing";
    private static readonly string EfCoreSaveChangesStartingEvent = CoreEventId.SaveChangesStarting.Name ?? "Microsoft.EntityFrameworkCore.Update.SaveChangesStarting";
    private static readonly string EfCoreSaveChangesCompletedEvent = CoreEventId.SaveChangesCompleted.Name ?? "Microsoft.EntityFrameworkCore.Update.SaveChangesCompleted";
    private static readonly string EfCoreSaveChangesFailedEvent = CoreEventId.SaveChangesFailed.Name ?? "Microsoft.EntityFrameworkCore.Update.SaveChangesFailed";
    private static readonly string EfCoreTransactionCommittedEvent = RelationalEventId.TransactionCommitted.Name ?? "Microsoft.EntityFrameworkCore.Database.Transaction.TransactionCommitted";
    private static readonly string EfCoreTransactionRolledBackEvent = RelationalEventId.TransactionRolledBack.Name ?? "Microsoft.EntityFrameworkCore.Database.Transaction.TransactionRolledBack";
    private static readonly string EfCoreTransactionDisposedEvent = RelationalEventId.TransactionDisposed.Name ?? "Microsoft.EntityFrameworkCore.Database.Transaction.TransactionDisposed";
    private const string SqlClientListenerName = "SqlClientDiagnosticListener";
    private const string MicrosoftSqlClientWriteCommandBeforeEvent = "Microsoft.Data.SqlClient.WriteCommandBefore";
    private const string SystemSqlClientWriteCommandBeforeEvent = "System.Data.SqlClient.WriteCommandBefore";
    private const string MicrosoftSqlClientWriteCommandAfterEvent = "Microsoft.Data.SqlClient.WriteCommandAfter";
    private const string SystemSqlClientWriteCommandAfterEvent = "System.Data.SqlClient.WriteCommandAfter";
    private const string MicrosoftSqlClientWriteCommandErrorEvent = "Microsoft.Data.SqlClient.WriteCommandError";
    private const string SystemSqlClientWriteCommandErrorEvent = "System.Data.SqlClient.WriteCommandError";
    private const int MaxReferencedIdsPerCommand = 16;
    private static readonly TimeSpan EfCoreDedupWindow = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan PendingEfRetentionWindow = TimeSpan.FromSeconds(5);

    private static readonly string[] SensitiveSqlParameterNameTokens =
    [
        "password",
        "secret",
        "token",
        "hash",
        "salt",
        "key",
        "credential"
    ];

    private static readonly Regex InlineGuidRegex = new(
        @"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b",
        RegexOptions.Compiled);

    private static readonly Regex InlineCompactGuidRegex = new(
        @"'(?<guid>[0-9a-fA-F]{32})'",
        RegexOptions.Compiled);

    private static readonly Regex LeadingNoiseRegex = new(
        @"^(?:\s*(?:--[^\r\n]*|/\*[\s\S]*?\*/|SET\s+[^;]+;|DECLARE\s+[^;]+;)\s*)+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CteNameRegex = new(
        @"^\s*WITH\s+[""`\[\]]?([A-Za-z0-9_\-]+)[""`\[\]]?\s*(?:\([^)]*\))?\s+AS\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex InsertTableRegex = new(
        @"\bINSERT\s+(?:OR\s+\w+\s+)?INTO\s+(?:[""`\[\]]?[A-Za-z0-9_\-]+[""`\[\]]?\.)?[""`\[\]]?([A-Za-z0-9_\-]+)[""`\[\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UpdateTableRegex = new(
        @"\bUPDATE\s+(?:TOP\s*\([^)]*\)\s+)?(?:[""`\[\]]?[A-Za-z0-9_\-]+[""`\[\]]?\.)?[""`\[\]]?([A-Za-z0-9_\-]+)[""`\[\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DeleteTableRegex = new(
        @"\bDELETE\s+(?:TOP\s*\([^)]*\)\s+)?FROM\s+(?:[""`\[\]]?[A-Za-z0-9_\-]+[""`\[\]]?\.)?[""`\[\]]?([A-Za-z0-9_\-]+)[""`\[\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ReplaceTableRegex = new(
        @"\bREPLACE\s+INTO\s+(?:[""`\[\]]?[A-Za-z0-9_\-]+[""`\[\]]?\.)?[""`\[\]]?([A-Za-z0-9_\-]+)[""`\[\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MergeTableRegex = new(
        @"\bMERGE\s+(?:TOP\s*\([^)]*\)\s+)?(?:INTO\s+)?(?:[""`\[\]]?[A-Za-z0-9_\-]+[""`\[\]]?\.)?[""`\[\]]?([A-Za-z0-9_\-]+)[""`\[\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex FromTableRegex = new(
        @"\bFROM\s+(?:[""`\[\]]?[A-Za-z0-9_\-]+[""`\[\]]?\.)?[""`\[\]]?([A-Za-z0-9_\-]+)[""`\[\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex JoinTableRegex = new(
        @"\bJOIN\s+(?:[""`\[\]]?[A-Za-z0-9_\-]+[""`\[\]]?\.)?[""`\[\]]?([A-Za-z0-9_\-]+)[""`\[\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static long s_globalWriteSequence;
    private static readonly AsyncLocal<int> s_suppressionDepth = new();

    /// <summary>
    /// Gets a value indicating whether scanner-internal database maintenance SQL (for example persona
    /// snapshot restoration) is currently executing on this async flow and must be excluded from audit listeners.
    /// </summary>
    public static bool IsSuppressed => s_suppressionDepth.Value > 0;

    /// <summary>
    /// Temporarily suppresses SQL capture on the current async flow while scanner infrastructure
    /// restores snapshotted persona rows, preventing restore statements from polluting probe evidence.
    /// </summary>
    public static IDisposable BeginSuppression()
    {
        s_suppressionDepth.Value++;
        return new SuppressionScope();
    }

    private sealed class SuppressionScope : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                s_suppressionDepth.Value = Math.Max(0, s_suppressionDepth.Value - 1);
            }
        }
    }

    private readonly AsyncLocal<CaptureBufferState?> _activeBuffer = new();
    private readonly ConcurrentBag<IDisposable> _subscriptions = [];
    private readonly IDisposable _allListenersSubscription;
    private readonly Func<DbCommand, DbContext?, bool>? _hostScopeFilter;
    private CaptureBufferState? _fallbackActiveBuffer;
    private readonly ConcurrentDictionary<string, CaptureBufferState> _activeBuffersByTraceId = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, CaptureBufferState> _claimedCommandIds = new();
    private readonly ConditionalWeakTable<DbCommand, CaptureBufferState> _claimedDbCommands = new();
    private int _disposed;

    public ScopedEfSqlAuditListener(Func<DbCommand, DbContext?, bool>? hostScopeFilter = null)
    {
        _hostScopeFilter = hostScopeFilter;
        _allListenersSubscription = DiagnosticListener.AllListeners.Subscribe(this);
    }

    /// <summary>
    /// Creates a host-scoped <see cref="ScopedEfSqlAuditListener"/> whose off-flow fallback capture
    /// accepts only SQL executed on connections or <see cref="DbContext"/> types registered on
    /// <paramref name="hostServices"/> (never SQL from other concurrent test hosts).
    /// </summary>
    internal static ScopedEfSqlAuditListener ForHost(IServiceProvider? hostServices)
    {
        if (hostServices is null)
        {
            return new ScopedEfSqlAuditListener();
        }

        HashSet<string> knownDbKeys = new(StringComparer.OrdinalIgnoreCase);
        HashSet<DbConnection> knownConnections = new(ReferenceEqualityComparer.Instance);
        HashSet<Type> knownDbContextTypes = [];
        try
        {
            using IServiceScope scope = hostServices.CreateScope();
            RegisteredHostServiceCatalog? catalog = hostServices.GetService<RegisteredHostServiceCatalog>();
            if (catalog is { DbContextTypes.Count: > 0 })
            {
                foreach (Type ctxType in catalog.DbContextTypes)
                {
                    knownDbContextTypes.Add(ctxType);
                    if (scope.ServiceProvider.GetService(ctxType) is DbContext db)
                    {
                        DbConnection conn = db.Database.GetDbConnection();
                        knownConnections.Add(conn);
                        string? dbKey = ComputeConnectionDatabaseIsolationKey(conn);
                        if (!string.IsNullOrWhiteSpace(dbKey))
                        {
                            knownDbKeys.Add(dbKey);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[ScopedEfSqlAuditListener] Could not inspect host DbContext keys for host-scoped listener: {Message}",
                ex.Message);
        }

        if (knownDbKeys.Count == 0 && knownConnections.Count == 0 && knownDbContextTypes.Count == 0)
        {
            return new ScopedEfSqlAuditListener();
        }

        return new ScopedEfSqlAuditListener((cmd, ctx) =>
        {
            if (cmd.Connection is not null && knownConnections.Contains(cmd.Connection))
            {
                return true;
            }

            if (knownDbKeys.Count > 0)
            {
                string? key = ComputeConnectionDatabaseIsolationKey(cmd.Connection);
                if (!string.IsNullOrWhiteSpace(key) && knownDbKeys.Contains(key))
                {
                    return true;
                }
            }

            if (ctx is not null && knownDbContextTypes.Contains(ctx.GetType()))
            {
                return true;
            }

            return false;
        });
    }

    public IDisposable BeginCapture(out List<ObservedSqlCommand> buffer, bool allowFallbackAcrossThreads = false)
    {
        buffer = [];
        CaptureBufferState? previous = _activeBuffer.Value;
        CaptureBufferState? previousFallback = Volatile.Read(ref _fallbackActiveBuffer);
        string? captureTraceId = Activity.Current is { TraceId: var tid } && tid != default
            ? tid.ToString()
            : null;
        CaptureBufferState next = new(buffer, captureTraceId);
        _activeBuffer.Value = next;
        if (!string.IsNullOrWhiteSpace(captureTraceId))
        {
            _activeBuffersByTraceId[captureTraceId] = next;
        }

        if (allowFallbackAcrossThreads)
        {
            Volatile.Write(ref _fallbackActiveBuffer, next);
        }

        return new CaptureScope(this, previous, previousFallback, next, allowFallbackAcrossThreads, captureTraceId);
    }

    public void OnNext(DiagnosticListener value)
    {
        if (string.Equals(value.Name, EfCoreListenerName, StringComparison.Ordinal)
            || string.Equals(value.Name, SqlClientListenerName, StringComparison.Ordinal))
        {
            IDisposable sub = value.Subscribe(this);
            _subscriptions.Add(sub);
        }
    }

    public void OnNext(KeyValuePair<string, object?> value)
    {
        if (IsSuppressed)
        {
            return;
        }

        CaptureBufferState? ambientState = _activeBuffer.Value;
        string? currentTraceId = Activity.Current is { TraceId: var currentTid } && currentTid != default
            ? currentTid.ToString()
            : null;
        CaptureBufferState? traceMatchedState = null;
        if (!string.IsNullOrWhiteSpace(currentTraceId))
        {
            _activeBuffersByTraceId.TryGetValue(currentTraceId, out traceMatchedState);
        }

        // GAP 135-1(a): Strict single-capture ownership.
        // 1. An exact active W3C Activity TraceId match ALWAYS identifies the unique owning capture.
        // 2. If the ambient AsyncLocal capture is trace-bound (has CaptureTraceId), NEVER attribute SQL
        //    executing with a missing or different Activity.Current.TraceId to it — drop the statement.
        // 3. Off-flow fallback ONLY applies to non-trace-bound captures (never bleeds into trace-bound probes).
        CaptureBufferState? state;
        bool isOffFlowFallback = false;
        if (traceMatchedState is not null)
        {
            state = traceMatchedState;
        }
        else if (ambientState is not null)
        {
            if (!string.IsNullOrWhiteSpace(ambientState.CaptureTraceId)
                && !string.Equals(ambientState.CaptureTraceId, currentTraceId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            state = ambientState;
        }
        else
        {
            CaptureBufferState? fallback = Volatile.Read(ref _fallbackActiveBuffer);
            if (fallback is null || !string.IsNullOrWhiteSpace(fallback.CaptureTraceId))
            {
                return;
            }

            state = fallback;
            isOffFlowFallback = true;
        }

        if (value.Value is null)
        {
            return;
        }

        // Aspect 1 Point 4: Never blindly capture arbitrary process-wide SQL when off-flow.
        // Post-execution lifecycle events self-filter to commands/contexts already tracked by 'state'.
        // Pre-execution events require either a matching W3C Activity TraceId or an explicit hostScopeFilter.
        if (string.Equals(value.Key, EfCoreCommandExecutedEvent, StringComparison.Ordinal))
        {
            TryHandleEfCoreCommandExecuted(state, value.Value);
            return;
        }

        if (string.Equals(value.Key, EfCoreDataReaderDisposingEvent, StringComparison.Ordinal))
        {
            TryHandleEfCoreDataReaderDisposing(state, value.Value);
            return;
        }

        if (string.Equals(value.Key, EfCoreCommandErrorEvent, StringComparison.Ordinal))
        {
            TryHandleEfCoreCommandError(state, value.Value);
            return;
        }

        if (string.Equals(value.Key, EfCoreSaveChangesStartingEvent, StringComparison.Ordinal))
        {
            TryHandleEfCoreSaveChangesStarting(state, value.Value);
            return;
        }

        if (string.Equals(value.Key, EfCoreSaveChangesCompletedEvent, StringComparison.Ordinal))
        {
            TryHandleEfCoreSaveChangesCompleted(state, value.Value);
            return;
        }

        if (string.Equals(value.Key, EfCoreSaveChangesFailedEvent, StringComparison.Ordinal))
        {
            TryHandleEfCoreSaveChangesFailed(state, value.Value);
            return;
        }

        if (string.Equals(value.Key, EfCoreTransactionCommittedEvent, StringComparison.Ordinal))
        {
            TryHandleEfCoreTransactionCommitted(state, value.Value);
            return;
        }

        if (string.Equals(value.Key, EfCoreTransactionRolledBackEvent, StringComparison.Ordinal))
        {
            TryHandleEfCoreTransactionRolledBack(state, value.Value);
            return;
        }

        if (string.Equals(value.Key, EfCoreTransactionDisposedEvent, StringComparison.Ordinal))
        {
            TryHandleEfCoreTransactionDisposed(state, value.Value);
            return;
        }

        if (string.Equals(value.Key, MicrosoftSqlClientWriteCommandAfterEvent, StringComparison.Ordinal)
            || string.Equals(value.Key, SystemSqlClientWriteCommandAfterEvent, StringComparison.Ordinal))
        {
            TryHandleSqlClientCommandAfter(state, value.Value);
            return;
        }

        if (string.Equals(value.Key, MicrosoftSqlClientWriteCommandErrorEvent, StringComparison.Ordinal)
            || string.Equals(value.Key, SystemSqlClientWriteCommandErrorEvent, StringComparison.Ordinal))
        {
            TryHandleSqlClientCommandError(state, value.Value);
            return;
        }

        bool isEfCoreEvent = string.Equals(value.Key, EfCoreCommandExecutingEvent, StringComparison.Ordinal);
        bool isSqlClientEvent = !isEfCoreEvent
            && (string.Equals(value.Key, MicrosoftSqlClientWriteCommandBeforeEvent, StringComparison.Ordinal)
                || string.Equals(value.Key, SystemSqlClientWriteCommandBeforeEvent, StringComparison.Ordinal));

        if (!isEfCoreEvent && !isSqlClientEvent)
        {
            return;
        }

        DbCommand? dbCommand = value.Value is CommandEventData efCmdData
            ? efCmdData.Command
            : value.Value.GetType().GetProperty("Command", BindingFlags.Public | BindingFlags.Instance)?.GetValue(value.Value) as DbCommand;
        if (dbCommand is null)
        {
            return;
        }

        DbContext? efContext = value.Value is CommandEventData ctxEv ? ctxEv.Context : null;
        bool isProbeAttributed = !isOffFlowFallback;
        if (isOffFlowFallback)
        {
            if (!TryClassifyOffFlowCommand(state, dbCommand, efContext, out isProbeAttributed))
            {
                return;
            }
        }

        string sql = dbCommand.CommandText ?? string.Empty;
        if (string.IsNullOrWhiteSpace(sql))
        {
            return;
        }

        IReadOnlyList<SqlStatementSqlParser.ParsedBatchStatement> parsedStatements =
            SqlStatementSqlParser.ParseBatchStatements(sql);
        if (parsedStatements.Count == 0)
        {
            return;
        }

        Guid efCommandId = value.Value is CommandEventData cmdEv ? cmdEv.CommandId : Guid.Empty;
        bool isFromSaveChanges = value.Value is CommandEventData cmdSrcEv && cmdSrcEv.CommandSource == CommandSource.SaveChanges;
        Guid sqlClientOpId = isSqlClientEvent
            && value.Value.GetType().GetProperty("OperationId", BindingFlags.Public | BindingFlags.Instance)?.GetValue(value.Value) is Guid opId
                ? opId
                : Guid.Empty;

        // GAP 135-1(a): Guarantee one physical SQL command execution can be attributed to AT MOST ONE capture.
        Guid claimKey = efCommandId != Guid.Empty ? efCommandId : sqlClientOpId;
        if (claimKey != Guid.Empty)
        {
            if (_claimedCommandIds.Count > 4096)
            {
                _claimedCommandIds.Clear();
            }

            CaptureBufferState claimedOwner = _claimedCommandIds.GetOrAdd(claimKey, state);
            if (!ReferenceEquals(claimedOwner, state))
            {
                return;
            }
        }
        else if (isEfCoreEvent)
        {
            CaptureBufferState claimedCmdOwner = _claimedDbCommands.GetValue(dbCommand, _ => state);
            if (!ReferenceEquals(claimedCmdOwner, state))
            {
                return;
            }
        }
        string? dbIsolationKey = ComputeConnectionDatabaseIsolationKey(dbCommand.Connection);
        DateTimeOffset observedAtUtc = DateTimeOffset.UtcNow;

        lock (state.Commands)
        {
            List<int> trackedIndices = [];
            List<SqlStatementSqlParser.ParsedBatchStatement> trackedParsed = [];

            for (int idx = 0; idx < parsedStatements.Count; idx++)
            {
                SqlStatementSqlParser.ParsedBatchStatement parsed = parsedStatements[idx];
                string operation = parsed.Operation;
                string tableName = parsed.TableName;

                if (isEfCoreEvent)
                {
                    state.RecordEfCoreCommand(dbCommand, operation, tableName, sql, observedAtUtc);
                }
                else if (state.TryConsumeMatchingEfCoreCommand(dbCommand, operation, tableName, sql, observedAtUtc))
                {
                    // Avoid double-counting when EF Core executes over Microsoft.Data.SqlClient / System.Data.SqlClient.
                    continue;
                }

                SqlStatementEvidenceRecord stmtRecord = SqlStatementSqlParser.BuildStatementRecord(
                    parsed,
                    dbCommand,
                    observedAtUtc,
                    databaseIsolationKey: dbIsolationKey,
                    rowsReturned: null,
                    rowsAffected: null,
                    filterParamsByStatement: parsedStatements.Count > 1,
                    isProbeAttributed: isProbeAttributed);

                long writeSequence = IsWriteOperation(operation)
                    ? Interlocked.Increment(ref s_globalWriteSequence)
                    : 0;

                int addedIndex = state.Commands.Count;
                state.Commands.Add(new ObservedSqlCommand(
                    operation,
                    tableName,
                    parsed.StatementSql,
                    stmtRecord.HasTenantPredicate,
                    observedAtUtc,
                    stmtRecord.ReferencedIds.Count > 0 ? stmtRecord.ReferencedIds : null,
                    writeSequence,
                    stmtRecord.MutatedColumns,
                    stmtRecord.HasTenantInsert,
                    stmtRecord.WhereParameterValues,
                    stmtRecord.InsertParameterValues,
                    RowsReadCount: null,
                    Statement: stmtRecord));

                trackedIndices.Add(addedIndex);
                trackedParsed.Add(parsed);
            }

            if (trackedIndices.Count > 0)
            {
                if (isEfCoreEvent)
                {
                    state.TrackEfCoreCommand(efCommandId, dbCommand, efContext, isFromSaveChanges, trackedIndices, trackedParsed);
                }
                else if (isSqlClientEvent)
                {
                    state.TrackSqlClientCommand(sqlClientOpId, dbCommand, trackedIndices, trackedParsed);
                }
            }
        }
    }

    private static string? ComputeConnectionDatabaseIsolationKey(DbConnection? connection)
    {
        if (connection is null)
        {
            return null;
        }

        try
        {
            string dataSource = connection.DataSource ?? string.Empty;
            string database = connection.Database ?? string.Empty;
            // In-memory SQLite connections share DataSource=":memory:" across independent hosts in the same
            // process; never use ":memory:|main" as a cross-host string isolation key (use object reference / DbContext type).
            if (dataSource.Contains(":memory:", StringComparison.OrdinalIgnoreCase)
                || (connection.ConnectionString?.Contains("mode=memory", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(dataSource))
            {
                return $"{dataSource}|{database}";
            }

            return !string.IsNullOrWhiteSpace(database) ? $"|{database}" : null;
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[ScopedEfSqlAuditListener] Could not read connection database isolation key: {Message}",
                ex.Message);
            return null;
        }
    }

    private bool TryClassifyOffFlowCommand(
        CaptureBufferState state,
        DbCommand dbCommand,
        DbContext? efContext,
        out bool isProbeAttributed)
    {
        isProbeAttributed = false;
        if (!string.IsNullOrWhiteSpace(state.CaptureTraceId))
        {
            string? currentTraceId = Activity.Current is { TraceId: var tid } && tid != default
                ? tid.ToString()
                : null;
            if (!string.IsNullOrWhiteSpace(currentTraceId)
                && string.Equals(currentTraceId, state.CaptureTraceId, StringComparison.OrdinalIgnoreCase))
            {
                isProbeAttributed = true;
                return true;
            }
        }

        // Host filter decides what is recorded for observability, NEVER probe proof (IsProbeAttributed = false).
        if (_hostScopeFilter is not null)
        {
            try
            {
                return _hostScopeFilter(dbCommand, efContext);
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[ScopedEfSqlAuditListener] Host scope filter threw while checking off-flow SQL command: {Message}",
                    ex.Message);
                return false;
            }
        }

        return false;
    }

    private static void TryHandleEfCoreCommandExecuted(CaptureBufferState state, object eventPayload)
    {
        try
        {
            DbCommand? dbCommand;
            Guid commandId;
            object? result;
            if (eventPayload is CommandExecutedEventData executed)
            {
                dbCommand = executed.Command;
                commandId = executed.CommandId;
                result = executed.Result;
            }
            else
            {
                Type payloadType = eventPayload.GetType();
                dbCommand = payloadType.GetProperty("Command", BindingFlags.Public | BindingFlags.Instance)?.GetValue(eventPayload) as DbCommand;
                commandId = payloadType.GetProperty("CommandId", BindingFlags.Public | BindingFlags.Instance)?.GetValue(eventPayload) is Guid id ? id : Guid.Empty;
                result = payloadType.GetProperty("Result", BindingFlags.Public | BindingFlags.Instance)?.GetValue(eventPayload);
            }

            if (dbCommand is null)
            {
                return;
            }

            lock (state.Commands)
            {
                if (result is int nonQueryRows)
                {
                    state.ApplyEfCoreNonQueryResult(commandId, dbCommand, nonQueryRows);
                }
                else if (result is DbDataReader dataReader)
                {
                    // Read-only metadata inspection only — NEVER wrap or advance DbDataReader (safe for NpgsqlModificationCommandBatch).
                    bool hasRows = dataReader.HasRows;
                    int recordsAffected = -1;
                    try
                    {
                        recordsAffected = dataReader.RecordsAffected;
                    }
                    catch (Exception ex)
                    {
                        NullLogger.Instance.LogDebug(
                            ex,
                            "[ScopedEfSqlAuditListener] Could not read DbDataReader.RecordsAffected at CommandExecuted: {Message}",
                            ex.Message);
                    }

                    state.ApplyEfCoreReaderExecuted(commandId, dbCommand, hasRows, recordsAffected);
                }
            }
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[ScopedEfSqlAuditListener] Could not inspect CommandExecuted payload: {Message}",
                ex.Message);
        }
    }

    private static void TryHandleEfCoreDataReaderDisposing(CaptureBufferState state, object eventPayload)
    {
        try
        {
            DbCommand? dbCommand;
            Guid commandId;
            int readCount;
            DbDataReader? reader = null;
            if (eventPayload is DataReaderDisposingEventData disposing)
            {
                dbCommand = disposing.Command;
                commandId = disposing.CommandId;
                readCount = disposing.ReadCount;
                reader = disposing.DataReader;
            }
            else
            {
                Type payloadType = eventPayload.GetType();
                dbCommand = payloadType.GetProperty("Command", BindingFlags.Public | BindingFlags.Instance)?.GetValue(eventPayload) as DbCommand;
                commandId = payloadType.GetProperty("CommandId", BindingFlags.Public | BindingFlags.Instance)?.GetValue(eventPayload) is Guid id ? id : Guid.Empty;
                if (payloadType.GetProperty("ReadCount", BindingFlags.Public | BindingFlags.Instance)?.GetValue(eventPayload) is not int rc)
                {
                    return;
                }

                readCount = rc;
                reader = payloadType.GetProperty("DataReader", BindingFlags.Public | BindingFlags.Instance)?.GetValue(eventPayload) as DbDataReader;
            }

            if (dbCommand is null)
            {
                return;
            }

            int recordsAffected = -1;
            if (reader is not null)
            {
                try
                {
                    recordsAffected = reader.RecordsAffected;
                }
                catch (Exception ex)
                {
                    NullLogger.Instance.LogDebug(
                        ex,
                        "[ScopedEfSqlAuditListener] Could not read DbDataReader.RecordsAffected at DataReaderDisposing: {Message}",
                        ex.Message);
                }
            }

            lock (state.Commands)
            {
                state.ApplyEfCoreDataReaderDisposing(commandId, dbCommand, readCount, recordsAffected);
            }
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[ScopedEfSqlAuditListener] Could not read DataReaderDisposing ReadCount: {Message}",
                ex.Message);
        }
    }

    private static void TryHandleEfCoreCommandError(CaptureBufferState state, object eventPayload)
    {
        try
        {
            DbCommand? dbCommand;
            Guid commandId;
            if (eventPayload is CommandErrorEventData errorData)
            {
                dbCommand = errorData.Command;
                commandId = errorData.CommandId;
            }
            else
            {
                Type payloadType = eventPayload.GetType();
                dbCommand = payloadType.GetProperty("Command", BindingFlags.Public | BindingFlags.Instance)?.GetValue(eventPayload) as DbCommand;
                commandId = payloadType.GetProperty("CommandId", BindingFlags.Public | BindingFlags.Instance)?.GetValue(eventPayload) is Guid id ? id : Guid.Empty;
            }

            if (dbCommand is null)
            {
                return;
            }

            lock (state.Commands)
            {
                state.ApplyEfCoreCommandError(commandId, dbCommand);
            }
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[ScopedEfSqlAuditListener] Could not inspect CommandError payload: {Message}",
                ex.Message);
        }
    }

    private static void TryHandleEfCoreSaveChangesStarting(CaptureBufferState state, object eventPayload)
    {
        if (eventPayload is not DbContextEventData ctxData || ctxData.Context is null)
        {
            return;
        }

        try
        {
            Dictionary<(string Table, string Op), int> trackedCounts = [];
            foreach (Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry in ctxData.Context.ChangeTracker.Entries())
            {
                string? op = entry.State switch
                {
                    EntityState.Added => "INSERT",
                    EntityState.Modified => "UPDATE",
                    EntityState.Deleted => "DELETE",
                    _ => null
                };
                if (op is null)
                {
                    continue;
                }

                string? rawTable = entry.Metadata.GetTableName();
                string table = SqlStatementSqlParser.NormalizeTableName(rawTable);
                if (string.IsNullOrWhiteSpace(table))
                {
                    continue;
                }

                (string, string) key = (table.ToUpperInvariant(), op);
                trackedCounts[key] = trackedCounts.TryGetValue(key, out int existing) ? existing + 1 : 1;
            }

            lock (state.Commands)
            {
                state.RecordSaveChangesStarting(ctxData.Context, trackedCounts);
            }
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[ScopedEfSqlAuditListener] Could not inspect SaveChangesStarting ChangeTracker: {Message}",
                ex.Message);
        }
    }

    private static void TryHandleEfCoreSaveChangesCompleted(CaptureBufferState state, object eventPayload)
    {
        if (eventPayload is not SaveChangesCompletedEventData completed || completed.Context is null)
        {
            return;
        }

        lock (state.Commands)
        {
            state.ApplySaveChangesCompleted(completed.Context, completed.EntitiesSavedCount);
        }
    }

    private static void TryHandleEfCoreSaveChangesFailed(CaptureBufferState state, object eventPayload)
    {
        if (eventPayload is not DbContextEventData failed || failed.Context is null)
        {
            return;
        }

        lock (state.Commands)
        {
            state.ApplySaveChangesFailed(failed.Context);
        }
    }

    private static void TryHandleEfCoreTransactionCommitted(CaptureBufferState state, object eventPayload)
    {
        if (eventPayload is not TransactionEventData txData)
        {
            return;
        }

        lock (state.Commands)
        {
            state.ApplyTransactionCommitted(txData.Transaction, txData.Context);
        }
    }

    private static void TryHandleEfCoreTransactionRolledBack(CaptureBufferState state, object eventPayload)
    {
        if (eventPayload is not TransactionEventData txData)
        {
            return;
        }

        lock (state.Commands)
        {
            state.ApplyTransactionRolledBack(txData.Transaction, txData.Context, onlyIfUncommitted: false);
        }
    }

    private static void TryHandleEfCoreTransactionDisposed(CaptureBufferState state, object eventPayload)
    {
        if (eventPayload is not TransactionEventData txData)
        {
            return;
        }

        lock (state.Commands)
        {
            state.ApplyTransactionRolledBack(txData.Transaction, txData.Context, onlyIfUncommitted: true);
        }
    }

    private static void TryHandleSqlClientCommandAfter(CaptureBufferState state, object eventPayload)
    {
        try
        {
            Type payloadType = eventPayload.GetType();
            DbCommand? cmd = payloadType.GetProperty("Command", BindingFlags.Public | BindingFlags.Instance)?.GetValue(eventPayload) as DbCommand;
            Guid opId = payloadType.GetProperty("OperationId", BindingFlags.Public | BindingFlags.Instance)?.GetValue(eventPayload) is Guid parsedId
                ? parsedId
                : Guid.Empty;
            int? rowsAffected = (payloadType.GetProperty("RowsAffected", BindingFlags.Public | BindingFlags.Instance)
                ?? payloadType.GetProperty("RecordsAffected", BindingFlags.Public | BindingFlags.Instance))
                ?.GetValue(eventPayload) is int affected
                    ? affected
                    : null;

            lock (state.Commands)
            {
                state.ApplySqlClientCommandAfter(opId, cmd, rowsAffected);
            }
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[ScopedEfSqlAuditListener] Could not inspect SqlClient WriteCommandAfter payload: {Message}",
                ex.Message);
        }
    }

    private static void TryHandleSqlClientCommandError(CaptureBufferState state, object eventPayload)
    {
        try
        {
            Type payloadType = eventPayload.GetType();
            DbCommand? cmd = payloadType.GetProperty("Command", BindingFlags.Public | BindingFlags.Instance)?.GetValue(eventPayload) as DbCommand;
            Guid opId = payloadType.GetProperty("OperationId", BindingFlags.Public | BindingFlags.Instance)?.GetValue(eventPayload) is Guid parsedId
                ? parsedId
                : Guid.Empty;

            lock (state.Commands)
            {
                state.ApplySqlClientCommandError(opId, cmd);
            }
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[ScopedEfSqlAuditListener] Could not inspect SqlClient WriteCommandError payload: {Message}",
                ex.Message);
        }
    }

    internal static bool IsWriteOperation(string operation)
    {
        return string.Equals(operation, "INSERT", StringComparison.OrdinalIgnoreCase)
            || string.Equals(operation, "UPDATE", StringComparison.OrdinalIgnoreCase)
            || string.Equals(operation, "DELETE", StringComparison.OrdinalIgnoreCase)
            || string.Equals(operation, "MERGE", StringComparison.OrdinalIgnoreCase)
            || string.Equals(operation, "REPLACE", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsInsertOperation(string operation)
    {
        return string.Equals(operation, "INSERT", StringComparison.OrdinalIgnoreCase)
            || string.Equals(operation, "REPLACE", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsUpdateOperation(string operation)
    {
        return string.Equals(operation, "UPDATE", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsDeleteOrMergeOperation(string operation)
    {
        return string.Equals(operation, "DELETE", StringComparison.OrdinalIgnoreCase)
            || string.Equals(operation, "MERGE", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsMutationOperation(string operation)
    {
        return IsUpdateOperation(operation) || IsDeleteOrMergeOperation(operation);
    }

    /// <summary>
    /// Summarizes a list of captured <see cref="ObservedSqlCommand"/> entries into read/write/insert/update/delete
    /// counts, distinct mutated tables, all non-infrastructure referenced IDs, and separated
    /// <see cref="ScopedSqlCommandSummary.MutationReferencedIds"/> (<c>UPDATE</c>/<c>DELETE</c>/<c>MERGE</c>) and
    /// <see cref="ScopedSqlCommandSummary.InsertReferencedIds"/> (<c>INSERT</c>/<c>REPLACE</c>).
    /// </summary>
    /// <summary>
    /// Summarizes captured SQL commands using statement-and-model write-only sink classification
    /// (Aspect 2 Gate item 5: zero built-in table-name lists). <c>SELECT</c> reads are always recorded;
    /// write commands are classified per statement via <paramref name="classifyWriteAsPassive"/> and
    /// passive writes record their <see cref="WriteSinkPassiveReason"/> in
    /// <see cref="ScopedSqlCommandSummary.PassiveWriteReasons"/>.
    /// </summary>
    internal static ScopedSqlCommandSummary SummarizeCommands(
        IReadOnlyList<ObservedSqlCommand> commands,
        Func<ObservedSqlCommand, WriteSinkPassiveReason> classifyWriteAsPassive,
        int maxReferencedIds = 64)
    {
        ArgumentNullException.ThrowIfNull(classifyWriteAsPassive);

        if (commands.Count == 0)
        {
            return new ScopedSqlCommandSummary(
                ReadCount: 0,
                WriteCount: 0,
                InsertCount: 0,
                UpdateCount: 0,
                DeleteCount: 0,
                WriteTables: null,
                ReferencedIds: null,
                MutationReferencedIds: null,
                InsertReferencedIds: null,
                PassiveWriteCount: 0,
                PassiveWriteReasons: null);
        }

        int readCount = 0;
        int writeCount = 0;
        int insertCount = 0;
        int updateCount = 0;
        int deleteCount = 0;
        int passiveWriteCount = 0;
        HashSet<WriteSinkPassiveReason> passiveReasons = [];
        List<string> readTables = [];
        HashSet<string> seenReadTables = new(StringComparer.OrdinalIgnoreCase);
        List<string> writeTables = [];
        HashSet<string> seenWriteTables = new(StringComparer.OrdinalIgnoreCase);
        List<string> referencedIds = [];
        HashSet<string> seenReferencedIds = new(StringComparer.OrdinalIgnoreCase);
        List<string> mutationReferencedIds = [];
        HashSet<string> seenMutationReferencedIds = new(StringComparer.OrdinalIgnoreCase);
        List<string> insertReferencedIds = [];
        HashSet<string> seenInsertReferencedIds = new(StringComparer.OrdinalIgnoreCase);
        List<PeerSqlWriteEventRecord> writeEvents = [];
        List<SqlStatementEvidenceRecord> statements = [];

        foreach (ObservedSqlCommand cmd in commands)
        {
            if (cmd.Statement is not null)
            {
                statements.Add(cmd.Statement);
            }

            bool isSelect = string.Equals(cmd.Operation, "SELECT", StringComparison.OrdinalIgnoreCase);
            bool isWrite = IsWriteOperation(cmd.Operation);
            bool isInsert = IsInsertOperation(cmd.Operation);
            bool isUpdate = IsUpdateOperation(cmd.Operation);
            bool isDeleteOrMerge = IsDeleteOrMergeOperation(cmd.Operation);

            if (isSelect)
            {
                readCount++;

                if (!string.IsNullOrWhiteSpace(cmd.TableName) && seenReadTables.Add(cmd.TableName))
                {
                    readTables.Add(cmd.TableName);
                }

                if (!string.IsNullOrWhiteSpace(cmd.CommandText))
                {
                    foreach (string extraReadTable in ExtractReadTablesFromSelectSql(cmd.CommandText))
                    {
                        if (seenReadTables.Add(extraReadTable))
                        {
                            readTables.Add(extraReadTable);
                        }
                    }
                }

                if (cmd.ReferencedIdValues is { Count: > 0 })
                {
                    foreach (string idVal in cmd.ReferencedIdValues)
                    {
                        if (!string.IsNullOrWhiteSpace(idVal)
                            && referencedIds.Count < maxReferencedIds
                            && seenReferencedIds.Add(idVal))
                        {
                            referencedIds.Add(idVal);
                        }
                    }
                }

                continue;
            }

            if (!isWrite)
            {
                continue;
            }

            WriteSinkPassiveReason passiveReason = classifyWriteAsPassive(cmd);
            if (passiveReason != WriteSinkPassiveReason.None)
            {
                passiveWriteCount++;
                passiveReasons.Add(passiveReason);
                continue;
            }

            writeCount++;
            if (isInsert)
            {
                insertCount++;
            }
            else if (isUpdate)
            {
                updateCount++;
            }
            else if (isDeleteOrMerge)
            {
                deleteCount++;
            }

            if (!string.IsNullOrWhiteSpace(cmd.TableName) && seenWriteTables.Add(cmd.TableName))
            {
                writeTables.Add(cmd.TableName);
            }

            long seq = cmd.WriteSequenceNumber > 0
                ? cmd.WriteSequenceNumber
                : Interlocked.Increment(ref s_globalWriteSequence);
            IReadOnlyList<string> updatedCols = cmd.UpdatedColumns
                ?? (isUpdate ? ExtractUpdatedColumns(cmd.CommandText) : Array.Empty<string>());
            writeEvents.Add(new PeerSqlWriteEventRecord(
                SequenceNumber: seq,
                TimestampTicks: cmd.ObservedAtUtc.UtcTicks,
                TableName: cmd.TableName,
                Operation: cmd.Operation,
                UpdatedColumns: updatedCols,
                ReferencedIds: cmd.ReferencedIdValues ?? Array.Empty<string>()));

            if (cmd.ReferencedIdValues is { Count: > 0 })
            {
                foreach (string idVal in cmd.ReferencedIdValues)
                {
                    if (string.IsNullOrWhiteSpace(idVal))
                    {
                        continue;
                    }

                    if (referencedIds.Count < maxReferencedIds && seenReferencedIds.Add(idVal))
                    {
                        referencedIds.Add(idVal);
                    }

                    if ((isUpdate || isDeleteOrMerge)
                        && mutationReferencedIds.Count < maxReferencedIds
                        && seenMutationReferencedIds.Add(idVal))
                    {
                        mutationReferencedIds.Add(idVal);
                    }
                    else if (isInsert
                        && insertReferencedIds.Count < maxReferencedIds
                        && seenInsertReferencedIds.Add(idVal))
                    {
                        insertReferencedIds.Add(idVal);
                    }
                }
            }
        }

        IReadOnlyList<string>? sortedWriteTables = null;
        if (writeTables.Count > 0)
        {
            writeTables.Sort(StringComparer.OrdinalIgnoreCase);
            sortedWriteTables = writeTables;
        }

        IReadOnlyList<string>? sortedReadTables = null;
        if (readTables.Count > 0)
        {
            readTables.Sort(StringComparer.OrdinalIgnoreCase);
            sortedReadTables = readTables;
        }

        IReadOnlyList<WriteSinkPassiveReason>? sortedPassiveReasons = passiveReasons.Count > 0
            ? passiveReasons.OrderBy(static r => r.ToString(), StringComparer.Ordinal).ToList()
            : null;

        return new ScopedSqlCommandSummary(
            ReadCount: readCount,
            WriteCount: writeCount,
            InsertCount: insertCount,
            UpdateCount: updateCount,
            DeleteCount: deleteCount,
            WriteTables: sortedWriteTables,
            ReferencedIds: referencedIds.Count > 0 ? referencedIds : Array.Empty<string>(),
            MutationReferencedIds: mutationReferencedIds.Count > 0 ? mutationReferencedIds : Array.Empty<string>(),
            InsertReferencedIds: insertReferencedIds.Count > 0 ? insertReferencedIds : Array.Empty<string>(),
            WriteEvents: writeEvents.Count > 0 ? writeEvents : null,
            ReadTables: sortedReadTables,
            Statements: statements.Count > 0 ? statements : null,
            PassiveWriteCount: passiveWriteCount,
            PassiveWriteReasons: sortedPassiveReasons);
    }

    internal static IEnumerable<string> ExtractSelectReadTables(string sql) =>
        ExtractReadTablesFromSelectSql(sql);

    internal static ScopedSqlCommandSummary SummarizeCommands(
        IReadOnlyList<ObservedSqlCommand> commands,
        Func<string?, bool>? isPassiveTable = null,
        int maxReferencedIds = 64)
    {
        if (commands.Count == 0)
        {
            return new ScopedSqlCommandSummary(
                ReadCount: 0,
                WriteCount: 0,
                InsertCount: 0,
                UpdateCount: 0,
                DeleteCount: 0,
                WriteTables: null,
                ReferencedIds: null,
                MutationReferencedIds: null,
                InsertReferencedIds: null);
        }

        Func<string?, bool> passiveCheck = isPassiveTable
            ?? (static _ => false);

        int readCount = 0;
        int writeCount = 0;
        int insertCount = 0;
        int updateCount = 0;
        int deleteCount = 0;
        List<string> readTables = [];
        HashSet<string> seenReadTables = new(StringComparer.OrdinalIgnoreCase);
        List<string> writeTables = [];
        HashSet<string> seenWriteTables = new(StringComparer.OrdinalIgnoreCase);
        List<string> referencedIds = [];
        HashSet<string> seenReferencedIds = new(StringComparer.OrdinalIgnoreCase);
        List<string> mutationReferencedIds = [];
        HashSet<string> seenMutationReferencedIds = new(StringComparer.OrdinalIgnoreCase);
        List<string> insertReferencedIds = [];
        HashSet<string> seenInsertReferencedIds = new(StringComparer.OrdinalIgnoreCase);
        List<PeerSqlWriteEventRecord> writeEvents = [];
        List<SqlStatementEvidenceRecord> statements = [];

        foreach (ObservedSqlCommand cmd in commands)
        {
            if (cmd.Statement is not null)
            {
                statements.Add(cmd.Statement);
            }

            bool isPassive = passiveCheck(cmd.TableName);
            bool isSelect = string.Equals(cmd.Operation, "SELECT", StringComparison.OrdinalIgnoreCase);
            bool isWrite = IsWriteOperation(cmd.Operation);
            bool isInsert = IsInsertOperation(cmd.Operation);
            bool isUpdate = IsUpdateOperation(cmd.Operation);
            bool isDeleteOrMerge = IsDeleteOrMergeOperation(cmd.Operation);

            if (isSelect)
            {
                readCount++;

                if (!isPassive && !string.IsNullOrWhiteSpace(cmd.TableName) && seenReadTables.Add(cmd.TableName))
                {
                    readTables.Add(cmd.TableName);
                }

                if (!string.IsNullOrWhiteSpace(cmd.CommandText))
                {
                    foreach (string extraReadTable in ExtractReadTablesFromSelectSql(cmd.CommandText))
                    {
                        if (!passiveCheck(extraReadTable) && seenReadTables.Add(extraReadTable))
                        {
                            readTables.Add(extraReadTable);
                        }
                    }
                }
            }
            else if (isWrite && !isPassive)
            {
                writeCount++;
                if (isInsert)
                {
                    insertCount++;
                }
                else if (isUpdate)
                {
                    updateCount++;
                }
                else if (isDeleteOrMerge)
                {
                    deleteCount++;
                }

                if (!string.IsNullOrWhiteSpace(cmd.TableName) && seenWriteTables.Add(cmd.TableName))
                {
                    writeTables.Add(cmd.TableName);
                }

                long seq = cmd.WriteSequenceNumber > 0
                    ? cmd.WriteSequenceNumber
                    : Interlocked.Increment(ref s_globalWriteSequence);
                IReadOnlyList<string> updatedCols = cmd.UpdatedColumns
                    ?? (isUpdate ? ExtractUpdatedColumns(cmd.CommandText) : Array.Empty<string>());
                writeEvents.Add(new PeerSqlWriteEventRecord(
                    SequenceNumber: seq,
                    TimestampTicks: cmd.ObservedAtUtc.UtcTicks,
                    TableName: cmd.TableName,
                    Operation: cmd.Operation,
                    UpdatedColumns: updatedCols,
                    ReferencedIds: cmd.ReferencedIdValues ?? Array.Empty<string>()));
            }

            if (!isPassive && cmd.ReferencedIdValues is { Count: > 0 })
            {
                foreach (string idVal in cmd.ReferencedIdValues)
                {
                    if (string.IsNullOrWhiteSpace(idVal))
                    {
                        continue;
                    }

                    if (referencedIds.Count < maxReferencedIds && seenReferencedIds.Add(idVal))
                    {
                        referencedIds.Add(idVal);
                    }

                    if ((isUpdate || isDeleteOrMerge)
                        && mutationReferencedIds.Count < maxReferencedIds
                        && seenMutationReferencedIds.Add(idVal))
                    {
                        mutationReferencedIds.Add(idVal);
                    }
                    else if (isInsert
                        && insertReferencedIds.Count < maxReferencedIds
                        && seenInsertReferencedIds.Add(idVal))
                    {
                        insertReferencedIds.Add(idVal);
                    }
                }
            }
        }

        IReadOnlyList<string>? sortedWriteTables = null;
        if (writeTables.Count > 0)
        {
            writeTables.Sort(StringComparer.OrdinalIgnoreCase);
            sortedWriteTables = writeTables;
        }

        IReadOnlyList<string>? sortedReadTables = null;
        if (readTables.Count > 0)
        {
            readTables.Sort(StringComparer.OrdinalIgnoreCase);
            sortedReadTables = readTables;
        }

        return new ScopedSqlCommandSummary(
            ReadCount: readCount,
            WriteCount: writeCount,
            InsertCount: insertCount,
            UpdateCount: updateCount,
            DeleteCount: deleteCount,
            WriteTables: sortedWriteTables,
            ReferencedIds: referencedIds.Count > 0 ? referencedIds : Array.Empty<string>(),
            MutationReferencedIds: mutationReferencedIds.Count > 0 ? mutationReferencedIds : Array.Empty<string>(),
            InsertReferencedIds: insertReferencedIds.Count > 0 ? insertReferencedIds : Array.Empty<string>(),
            WriteEvents: writeEvents.Count > 0 ? writeEvents : null,
            ReadTables: sortedReadTables,
            Statements: statements.Count > 0 ? statements : null);
    }

    private static IEnumerable<string> ExtractReadTablesFromSelectSql(string sql)
    {
        foreach (Match match in FromTableRegex.Matches(sql))
        {
            string normalized = NormalizeTableName(match.Groups[1].Value);
            if (!string.IsNullOrWhiteSpace(normalized)
                && !string.Equals(normalized, "SELECT", StringComparison.OrdinalIgnoreCase))
            {
                yield return normalized;
            }
        }

        foreach (Match match in JoinTableRegex.Matches(sql))
        {
            string normalized = NormalizeTableName(match.Groups[1].Value);
            if (!string.IsNullOrWhiteSpace(normalized)
                && !string.Equals(normalized, "SELECT", StringComparison.OrdinalIgnoreCase))
            {
                yield return normalized;
            }
        }
    }

    /// <summary>
    /// Extracts normalized column names assigned in the <c>SET</c> clause of an <c>UPDATE</c> statement.
    /// </summary>
    internal static IReadOnlyList<string> ExtractUpdatedColumns(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return Array.Empty<string>();
        }

        Match setMatch = Regex.Match(sql, @"\bSET\b", RegexOptions.IgnoreCase);
        if (!setMatch.Success)
        {
            return Array.Empty<string>();
        }

        int startIndex = setMatch.Index + setMatch.Length;
        int endIndex = sql.Length;
        Match endMatch = Regex.Match(
            sql[startIndex..],
            @"\b(?:WHERE|OUTPUT|RETURNING|FROM)\b|;",
            RegexOptions.IgnoreCase);
        if (endMatch.Success)
        {
            endIndex = startIndex + endMatch.Index;
        }

        string setClause = sql[startIndex..endIndex];
        if (string.IsNullOrWhiteSpace(setClause))
        {
            return Array.Empty<string>();
        }

        List<string> columns = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        int parenDepth = 0;
        bool inSingleQuote = false;
        int assignmentStart = 0;

        for (int i = 0; i <= setClause.Length; i++)
        {
            char ch = i < setClause.Length ? setClause[i] : ',';
            if (ch == '\'' && i < setClause.Length)
            {
                inSingleQuote = !inSingleQuote;
                continue;
            }

            if (inSingleQuote)
            {
                continue;
            }

            if (ch == '(')
            {
                parenDepth++;
                continue;
            }

            if (ch == ')' && parenDepth > 0)
            {
                parenDepth--;
                continue;
            }

            if (ch == ',' && parenDepth == 0)
            {
                string assignment = setClause[assignmentStart..i];
                assignmentStart = i + 1;
                int eqIdx = assignment.IndexOf('=');
                if (eqIdx <= 0)
                {
                    continue;
                }

                string lhs = assignment[..eqIdx].Trim();
                int dotIdx = lhs.LastIndexOf('.');
                if (dotIdx >= 0 && dotIdx + 1 < lhs.Length)
                {
                    lhs = lhs[(dotIdx + 1)..].Trim();
                }

                string col = lhs.Trim().Trim('"', '`', '[', ']');
                if (!string.IsNullOrWhiteSpace(col) && seen.Add(col))
                {
                    columns.Add(col);
                }
            }
        }

        return columns.Count > 0 ? columns : Array.Empty<string>();
    }

    /// <summary>
    /// Classifies a (possibly batched, multi-statement) SQL command into one
    /// (operation, table) pair per mutated table, in statement order. QA wave15 C2:
    /// the previous single-match classification checked INSERT first, so a batch like
    /// <c>INSERT INTO SystemLogs...; UPDATE Orders...</c> was recorded only as the
    /// passive log write and the substantive mutation counted as zero in the
    /// gRPC / background-job / event-consumer simulation oracles.
    /// </summary>
    internal static IReadOnlyList<(string Operation, string TableName)> ClassifySqlCommands(string sql)
    {
        string stripped = LeadingNoiseRegex.Replace(sql, string.Empty).TrimStart();
        if (string.IsNullOrWhiteSpace(stripped))
        {
            return [];
        }

        string? cteName = null;
        Match cteMatch = CteNameRegex.Match(stripped);
        if (cteMatch.Success)
        {
            cteName = NormalizeTableName(cteMatch.Groups[1].Value);
        }

        bool startsWithSelect = stripped.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            && (stripped.Length == 6 || !char.IsLetterOrDigit(stripped[6]));

        // A plain single SELECT cannot mutate; only scan for writes when the
        // command does not start with SELECT, or is a batch / CTE that could
        // wrap a data-modifying statement.
        bool mayContainWrites = !startsWithSelect
            || cteMatch.Success
            || stripped.Contains(';');

        List<(int Index, string Operation, string TableName)> writes = [];
        if (mayContainWrites)
        {
            CollectWriteMatches(InsertTableRegex, "INSERT", stripped, cteName, writes);
            CollectWriteMatches(ReplaceTableRegex, "REPLACE", stripped, cteName, writes);
            CollectWriteMatches(MergeTableRegex, "MERGE", stripped, cteName, writes);
            CollectWriteMatches(UpdateTableRegex, "UPDATE", stripped, cteName, writes);
            CollectWriteMatches(DeleteTableRegex, "DELETE", stripped, cteName, writes);
            writes.Sort(static (a, b) => a.Index.CompareTo(b.Index));
        }

        if (writes.Count > 0)
        {
            return writes.Select(static w => (w.Operation, w.TableName)).ToList();
        }

        if ((startsWithSelect || cteMatch.Success)
            && Regex.IsMatch(stripped, @"\bSELECT\b", RegexOptions.IgnoreCase))
        {
            Match fromMatch = FromTableRegex.Match(stripped);
            string tableName = fromMatch.Success ? NormalizeTableName(fromMatch.Groups[1].Value) : string.Empty;
            return [("SELECT", tableName)];
        }

        return [];
    }

    private static void CollectWriteMatches(
        Regex regex,
        string operation,
        string sql,
        string? cteName,
        List<(int Index, string Operation, string TableName)> writes)
    {
        foreach (Match match in regex.Matches(sql))
        {
            string rawTable = match.Groups[1].Value;
            // "ON CONFLICT DO UPDATE SET ..." upserts: SET is not a table.
            if (string.Equals(rawTable, "SET", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rawTable, "WHERE", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rawTable, "VALUES", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rawTable, "SELECT", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string tableName = operation is "UPDATE" or "DELETE"
                ? ResolveTargetTableName(rawTable, sql, cteName)
                : NormalizeTableName(rawTable);
            writes.Add((match.Index, operation, tableName));
        }
    }

    /// <summary>
    /// Single-pair classification kept for existing callers: for a batched command it
    /// returns the first <b>substantive</b> mutated table when one exists (never a
    /// passive log/audit table hiding a domain write behind it), otherwise the first
    /// classified pair.
    /// </summary>
    internal static bool TryClassifySqlCommand(string sql, out string operation, out string tableName)
    {
        IReadOnlyList<(string Operation, string TableName)> classified = ClassifySqlCommands(sql);
        if (classified.Count == 0)
        {
            operation = string.Empty;
            tableName = string.Empty;
            return false;
        }

        // Gate item 5: prefer existing-row mutations (UPDATE/DELETE/MERGE/REPLACE) over append-only INSERT
        // when collapsing a multi-statement batch to a single primary (Operation, TableName) pair (zero table-name lists).
        (operation, tableName) = classified.FirstOrDefault(
            static c => IsUpdateOperation(c.Operation)
                || IsDeleteOrMergeOperation(c.Operation)
                || string.Equals(c.Operation, "REPLACE", StringComparison.OrdinalIgnoreCase),
            classified.FirstOrDefault(
                static c => IsWriteOperation(c.Operation),
                classified[0]));
        return true;
    }

    private static string ResolveTargetTableName(string matchedTarget, string sql, string? cteName)
    {
        string normalized = NormalizeTableName(matchedTarget);
        if (!string.IsNullOrWhiteSpace(cteName)
            && string.Equals(normalized, cteName, StringComparison.OrdinalIgnoreCase))
        {
            Match fromMatch = FromTableRegex.Match(sql);
            if (fromMatch.Success)
            {
                return NormalizeTableName(fromMatch.Groups[1].Value);
            }
        }

        return normalized;
    }

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Volatile.Write(ref _fallbackActiveBuffer, null);
        _activeBuffersByTraceId.Clear();
        _allListenersSubscription.Dispose();
        while (_subscriptions.TryTake(out IDisposable? sub))
        {
            sub.Dispose();
        }
    }

    /// <summary>
    /// Discovers all EF Core table names whose entity CLR model defines a <c>TenantId</c> property.
    /// </summary>
    internal static HashSet<string> DiscoverMultiTenantTableNames(IServiceProvider rootServices)
    {
        HashSet<string> tables = new(StringComparer.OrdinalIgnoreCase);

        try
        {
            using IServiceScope scope = rootServices.CreateScope();
            List<ServiceDescriptor>? descriptors = rootServices
                .GetService<RegisteredHostServiceCatalog>() is { DbContextTypes.Count: > 0 } catalog
                    ? catalog.DbContextTypes.Select(static t => ServiceDescriptor.Scoped(t, t)).ToList()
                    : null;

            IEnumerable<Type> dbContextTypes = descriptors?.Select(static d => d.ServiceType)
                ?? Enumerable.Empty<Type>();

            using IDisposable httpScope = SecurityEntityOwnershipResolver.EnsureDefaultHttpContextIfMissing(scope.ServiceProvider);

            foreach (Type dbContextType in dbContextTypes)
            {
                try
                {
                    if (scope.ServiceProvider.GetService(dbContextType) is not DbContext dbContext)
                    {
                        continue;
                    }

                    foreach (IEntityType entityType in dbContext.Model.GetEntityTypes())
                    {
                        if (entityType.FindProperty("TenantId") is null)
                        {
                            continue;
                        }

                        string? tableName = entityType.GetTableName();
                        if (!string.IsNullOrWhiteSpace(tableName))
                        {
                            tables.Add(NormalizeTableName(tableName));
                        }
                    }
                }
                catch (Exception ex)
                {
                    NullLogger.Instance.LogDebug(
                        ex,
                        "[ScopedEfSqlAuditListener] DbContextUnavailable: {DbContextType}: {Message}",
                        dbContextType.Name,
                        ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[ScopedEfSqlAuditListener] Could not inspect EF Core multi-tenant tables: {Message}",
                ex.Message);
        }

        return tables;
    }

    internal static int GetOutboundHttpSnapshotCount(ISecurityTestHostContext hostContext)
    {
        if (hostContext.Properties.TryGetValue(SandboxPropertyKeys.OutboundHttpRequests, out object? raw)
            && raw is IReadOnlyCollection<SandboxOutboundHttpRequestRecord> records)
        {
            return records.Count;
        }

        return 0;
    }

    private static string NormalizeTableName(string raw)
    {
        string cleaned = raw.Trim().Trim('"', '`', '[', ']');
        int dotIdx = cleaned.LastIndexOf('.');
        if (dotIdx >= 0 && dotIdx + 1 < cleaned.Length)
        {
            cleaned = cleaned[(dotIdx + 1)..].Trim('"', '`', '[', ']');
        }

        return cleaned;
    }

    internal static IReadOnlyList<string>? ExtractReferencedIdValues(DbCommand dbCommand, string sql)
    {
        return ExtractReferencedIdValuesCore(dbCommand, sql, filterParametersBySqlReference: false);
    }

    private static IReadOnlyList<string>? ExtractReferencedIdValuesForSegment(DbCommand dbCommand, string segmentSql)
    {
        return ExtractReferencedIdValuesCore(dbCommand, segmentSql, filterParametersBySqlReference: true);
    }

    private static string? FindMatchingBatchSegment(string[] segments, string operation, string tableName)
    {
        foreach (string segment in segments)
        {
            IReadOnlyList<(string Operation, string TableName)> segClassified = ClassifySqlCommands(segment);
            foreach ((string segOp, string segTable) in segClassified)
            {
                if (string.Equals(segOp, operation, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(segTable, tableName, StringComparison.OrdinalIgnoreCase))
                {
                    return segment;
                }
            }
        }

        return null;
    }

    private static bool SegmentReferencesParameter(string segmentSql, string paramName)
    {
        if (string.IsNullOrWhiteSpace(segmentSql) || string.IsNullOrWhiteSpace(paramName))
        {
            return false;
        }

        string trimmed = paramName.Trim();
        string bare = trimmed.TrimStart('@', ':', '$', '?');
        if (string.IsNullOrEmpty(bare))
        {
            return false;
        }

        int searchFrom = 0;
        while (searchFrom < segmentSql.Length)
        {
            int idx = segmentSql.IndexOf(bare, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return false;
            }

            bool validPrefix = idx > 0 && segmentSql[idx - 1] is '@' or ':' or '$';
            int afterIdx = idx + bare.Length;
            bool validSuffix = afterIdx >= segmentSql.Length || (!char.IsLetterOrDigit(segmentSql[afterIdx]) && segmentSql[afterIdx] != '_');
            if (validPrefix && validSuffix)
            {
                return true;
            }

            searchFrom = idx + bare.Length;
        }

        return false;
    }

    private static IReadOnlyList<string>? ExtractReferencedIdValuesCore(
        DbCommand dbCommand,
        string sql,
        bool filterParametersBySqlReference)
    {
        List<string> values = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        try
        {
            DbParameterCollection parameters = dbCommand.Parameters;
            for (int i = 0; i < parameters.Count && values.Count < MaxReferencedIdsPerCommand; i++)
            {
                DbParameter? param = parameters[i];
                if (param is null)
                {
                    continue;
                }

                string paramName = param.ParameterName ?? string.Empty;
                if (IsSensitiveParameterName(paramName))
                {
                    continue;
                }

                if (filterParametersBySqlReference && !SegmentReferencesParameter(sql, paramName))
                {
                    continue;
                }

                object? rawVal = param.Value;
                if (rawVal is null or DBNull)
                {
                    continue;
                }

                string? extracted = TryExtractScalarIdValue(paramName, rawVal);
                if (!string.IsNullOrWhiteSpace(extracted) && seen.Add(extracted))
                {
                    values.Add(extracted);
                }
            }
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[ScopedEfSqlAuditListener] Could not inspect DbCommand.Parameters for referenced ID correlation: {Message}",
                ex.Message);
        }

        if (values.Count < MaxReferencedIdsPerCommand && !string.IsNullOrWhiteSpace(sql))
        {
            foreach (Match match in InlineGuidRegex.Matches(sql))
            {
                if (values.Count >= MaxReferencedIdsPerCommand)
                {
                    break;
                }

                if (Guid.TryParse(match.Value, out Guid inlineGuid) && inlineGuid != Guid.Empty)
                {
                    string formatted = inlineGuid.ToString("D");
                    if (seen.Add(formatted))
                    {
                        values.Add(formatted);
                    }
                }
            }

            foreach (Match match in InlineCompactGuidRegex.Matches(sql))
            {
                if (values.Count >= MaxReferencedIdsPerCommand)
                {
                    break;
                }

                if (Guid.TryParse(match.Groups["guid"].Value, out Guid compactGuid) && compactGuid != Guid.Empty)
                {
                    string formatted = compactGuid.ToString("D");
                    if (seen.Add(formatted))
                    {
                        values.Add(formatted);
                    }
                }
            }
        }

        return values.Count > 0 ? values : null;
    }

    private static bool IsSensitiveParameterName(string? paramName)
    {
        if (string.IsNullOrWhiteSpace(paramName))
        {
            return false;
        }

        foreach (string token in SensitiveSqlParameterNameTokens)
        {
            if (paramName.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsIdLikeParameterName(string? paramName)
    {
        if (string.IsNullOrWhiteSpace(paramName))
        {
            return false;
        }

        ReadOnlySpan<char> cleaned = paramName.AsSpan().Trim().TrimStart("@:$?");
        if (cleaned.IsEmpty)
        {
            return false;
        }

        if (cleaned.Contains("id", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (cleaned.StartsWith("__", StringComparison.Ordinal))
        {
            return true;
        }

        if ((cleaned[0] == 'p' || cleaned[0] == 'P') && cleaned.Length >= 2)
        {
            bool allDigits = true;
            for (int i = 1; i < cleaned.Length; i++)
            {
                if (!char.IsAsciiDigit(cleaned[i]))
                {
                    allDigits = false;
                    break;
                }
            }

            if (allDigits)
            {
                return true;
            }
        }

        bool numericOnly = true;
        for (int i = 0; i < cleaned.Length; i++)
        {
            if (!char.IsAsciiDigit(cleaned[i]))
            {
                numericOnly = false;
                break;
            }
        }

        return numericOnly;
    }

    private static bool IsJtiParameterName(string? paramName)
    {
        if (string.IsNullOrWhiteSpace(paramName))
        {
            return false;
        }

        string cleaned = paramName.Trim().TrimStart('@', ':', '$', '?');
        return string.Equals(cleaned, "jti", StringComparison.OrdinalIgnoreCase)
            || cleaned.EndsWith("jti", StringComparison.OrdinalIgnoreCase);
    }

    private static string? TryExtractScalarIdValue(string paramName, object rawVal)
    {
        switch (rawVal)
        {
            case Guid guidVal when guidVal != Guid.Empty:
                return guidVal.ToString("D");

            case string strVal:
            {
                string trimmed = strVal.Trim();
                if (string.IsNullOrEmpty(trimmed))
                {
                    return null;
                }

                if (Guid.TryParse(trimmed, out Guid parsedGuid) && parsedGuid != Guid.Empty)
                {
                    return parsedGuid.ToString("D");
                }

                if (IsJtiParameterName(paramName)
                    && trimmed.Length is >= 6 and <= 64
                    && !trimmed.Contains('.', StringComparison.Ordinal)
                    && !trimmed.Any(char.IsWhiteSpace))
                {
                    return trimmed;
                }

                if (trimmed.Length <= 20
                    && IsIdLikeParameterName(paramName)
                    && long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedLong)
                    && parsedLong > 0)
                {
                    return parsedLong.ToString(CultureInfo.InvariantCulture);
                }

                return null;
            }

            case int intVal when intVal > 0 && IsIdLikeParameterName(paramName):
                return intVal.ToString(CultureInfo.InvariantCulture);

            case long longVal when longVal > 0 && IsIdLikeParameterName(paramName):
                return longVal.ToString(CultureInfo.InvariantCulture);

            case short shortVal when shortVal > 0 && IsIdLikeParameterName(paramName):
                return shortVal.ToString(CultureInfo.InvariantCulture);

            default:
                return null;
        }
    }

    private static readonly Regex TenantEqualsRhsRegex = new(
        @"(?:[""`\[\]]?[A-Za-z0-9_]+[""`\[\]]?\.)?[""`\[\]]?(?:TenantId|tenant_id)[""`\[\]]?\s*=\s*(?<val>[@:$?][A-Za-z0-9_]+|'[^']*')",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TenantEqualsLhsRegex = new(
        @"(?<val>[@:$?][A-Za-z0-9_]+|'[^']*')\s*=\s*(?:[""`\[\]]?[A-Za-z0-9_]+[""`\[\]]?\.)?[""`\[\]]?(?:TenantId|tenant_id)[""`\[\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TenantNullOrEmptyCheckRegex = new(
        @"[""`\[\]]?(?:TenantId|tenant_id)[""`\[\]]?\s*(?:IS\s+NULL|=\s*''|=\s*NULL)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex InsertColsValsRegex = new(
        @"\bINSERT\s+(?:OR\s+\w+\s+)?INTO\s+(?:[""`\[\]]?[A-Za-z0-9_\-]+[""`\[\]]?\.)?[""`\[\]]?[A-Za-z0-9_\-]+[""`\[\]]?\s*\((?<cols>[^)]+)\)\s*VALUES\s*\((?<vals>[^)]+)\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static bool HasTenantFilterInWhere(string sql, DbCommand dbCommand)
    {
        int whereIdx = sql.IndexOf("WHERE", StringComparison.OrdinalIgnoreCase);
        if (whereIdx < 0)
        {
            return false;
        }

        string whereClause = sql[whereIdx..];
        if (!whereClause.Contains("TenantId", StringComparison.OrdinalIgnoreCase)
            && !whereClause.Contains("tenant_id", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Check explicit equality bindings (TenantId = @p0 / @p0 = TenantId / TenantId = 'tenant-a')
        // so an empty or NULL tenant parameter (e.g. WHERE TenantId = '' when tenant claim is missing)
        // never passes as a valid tenant filter.
        bool sawExplicitEquality = false;
        foreach (Match m in TenantEqualsRhsRegex.Matches(whereClause))
        {
            sawExplicitEquality = true;
            if (IsNonEmptySqlValueToken(m.Groups["val"].Value, dbCommand))
            {
                return true;
            }
        }

        foreach (Match m in TenantEqualsLhsRegex.Matches(whereClause))
        {
            sawExplicitEquality = true;
            if (IsNonEmptySqlValueToken(m.Groups["val"].Value, dbCommand))
            {
                return true;
            }
        }

        if (sawExplicitEquality)
        {
            return false;
        }

        // Non-equality tenant predicate (e.g. IN (...)): reject explicit IS NULL / = ''.
        return !TenantNullOrEmptyCheckRegex.IsMatch(whereClause);
    }

    private static bool HasTenantColumnInInsert(string sql, DbCommand dbCommand)
    {
        Match m = InsertColsValsRegex.Match(sql);
        if (!m.Success)
        {
            return false;
        }

        string[] cols = m.Groups["cols"].Value.Split(',');
        string[] vals = m.Groups["vals"].Value.Split(',');
        if (cols.Length != vals.Length)
        {
            return false;
        }

        for (int i = 0; i < cols.Length; i++)
        {
            string col = cols[i].Trim().Trim('"', '`', '[', ']');
            if (string.Equals(col, "TenantId", StringComparison.OrdinalIgnoreCase)
                || string.Equals(col, "tenant_id", StringComparison.OrdinalIgnoreCase))
            {
                if (IsNonEmptySqlValueToken(vals[i].Trim(), dbCommand))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsNonEmptySqlValueToken(string token, DbCommand dbCommand)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        string trimmed = token.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '\'' && trimmed[^1] == '\'')
        {
            string inner = trimmed[1..^1];
            return !string.IsNullOrWhiteSpace(inner);
        }

        if (trimmed[0] is '@' or ':' or '$' or '?')
        {
            if (TryResolveParameterValue(dbCommand, trimmed, out object? rawVal, out bool parametersAccessible))
            {
                return IsNonEmptyTenantParameterValue(rawVal);
            }

            // When DbCommand has no accessible/populated Parameters (e.g. synthetic command text), accept the explicit parameter binding.
            return !parametersAccessible;
        }

        return !string.Equals(trimmed, "NULL", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryResolveParameterValue(
        DbCommand dbCommand,
        string token,
        out object? value,
        out bool parametersAccessible)
    {
        value = null;
        parametersAccessible = false;
        string bare = token.Trim().TrimStart('@', ':', '$', '?');
        if (string.IsNullOrEmpty(bare))
        {
            return false;
        }

        try
        {
            DbParameterCollection parameters = dbCommand.Parameters;
            parametersAccessible = parameters.Count > 0;
            for (int i = 0; i < parameters.Count; i++)
            {
                DbParameter? param = parameters[i];
                if (param is null || string.IsNullOrWhiteSpace(param.ParameterName))
                {
                    continue;
                }

                string pBare = param.ParameterName.Trim().TrimStart('@', ':', '$', '?');
                if (string.Equals(pBare, bare, StringComparison.OrdinalIgnoreCase))
                {
                    value = param.Value;
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            parametersAccessible = false;
            NullLogger.Instance.LogDebug(
                ex,
                "[ScopedEfSqlAuditListener] Could not resolve DbCommand parameter '{ParameterName}': {Message}",
                token,
                ex.Message);
        }

        return false;
    }

    private static bool IsNonEmptyTenantParameterValue(object? rawVal)
    {
        return rawVal switch
        {
            null or DBNull => false,
            string s => !string.IsNullOrWhiteSpace(s),
            Guid g => g != Guid.Empty,
            int i => i > 0,
            long l => l > 0,
            short sh => sh > 0,
            _ => !string.IsNullOrWhiteSpace(rawVal.ToString())
        };
    }

    private static IReadOnlyList<string>? ExtractWhereParameterValues(DbCommand dbCommand, string sql)
    {
        int whereIdx = sql.IndexOf("WHERE", StringComparison.OrdinalIgnoreCase);
        if (whereIdx < 0)
        {
            return null;
        }

        return ExtractScalarParameterValuesForClause(dbCommand, sql[whereIdx..]);
    }

    private static IReadOnlyList<string>? ExtractInsertParameterValues(DbCommand dbCommand, string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return null;
        }

        return ExtractScalarParameterValuesForClause(dbCommand, sql);
    }

    private static IReadOnlyList<string>? ExtractScalarParameterValuesForClause(DbCommand dbCommand, string clauseSql)
    {
        List<string> values = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        try
        {
            DbParameterCollection parameters = dbCommand.Parameters;
            for (int i = 0; i < parameters.Count && values.Count < MaxReferencedIdsPerCommand; i++)
            {
                DbParameter? param = parameters[i];
                if (param is null)
                {
                    continue;
                }

                string paramName = param.ParameterName ?? string.Empty;
                if (IsSensitiveParameterName(paramName) || !SegmentReferencesParameter(clauseSql, paramName))
                {
                    continue;
                }

                string? formatted = FormatNonSensitiveScalarParameter(param.Value);
                if (!string.IsNullOrWhiteSpace(formatted) && seen.Add(formatted))
                {
                    values.Add(formatted);
                }
            }
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[ScopedEfSqlAuditListener] Could not extract scalar parameter values for tenant-filter inspection: {Message}",
                ex.Message);
        }

        return values.Count > 0 ? values : null;
    }

    private static string? FormatNonSensitiveScalarParameter(object? rawVal)
    {
        return rawVal switch
        {
            null or DBNull => null,
            Guid g when g != Guid.Empty => g.ToString("D"),
            string s when !string.IsNullOrWhiteSpace(s) && s.Trim().Length <= 128 => s.Trim(),
            int i when i > 0 => i.ToString(CultureInfo.InvariantCulture),
            long l when l > 0 => l.ToString(CultureInfo.InvariantCulture),
            _ => null
        };
    }

    private sealed class CaptureBufferState(List<ObservedSqlCommand> commands, string? captureTraceId = null)
    {
        private readonly List<PendingEfCoreCommand> _pendingEfCommands = [];
        private readonly List<TrackedEfCommandEntry> _efCommandTrackers = [];
        private readonly List<TrackedSqlClientEntry> _sqlClientTrackers = [];
        private readonly List<PendingSaveChangesEntry> _pendingSaveChanges = [];
        private readonly List<TrackedTransactionEntry> _trackedTransactions = [];

        public List<ObservedSqlCommand> Commands { get; } = commands;

        public string? CaptureTraceId { get; } = captureTraceId;

        public void TrackEfCoreCommand(
            Guid commandId,
            DbCommand dbCommand,
            DbContext? dbContext,
            bool isFromSaveChanges,
            List<int> commandIndices,
            List<SqlStatementSqlParser.ParsedBatchStatement> parsedStatements)
        {
            _efCommandTrackers.Add(new TrackedEfCommandEntry(
                commandId,
                new WeakReference<DbCommand>(dbCommand),
                dbContext is not null ? new WeakReference<DbContext>(dbContext) : null,
                isFromSaveChanges,
                commandIndices,
                parsedStatements));

            DbTransaction? tx = dbCommand.Transaction;
            if (tx is not null)
            {
                List<int> dmlIndices = [];
                for (int i = 0; i < commandIndices.Count; i++)
                {
                    if (SqlStatementSqlParser.IsWriteOperation(parsedStatements[i].Operation))
                    {
                        dmlIndices.Add(commandIndices[i]);
                    }
                }

                if (dmlIndices.Count > 0)
                {
                    TrackedTransactionEntry? txEntry = FindTrackedTransaction(tx);
                    if (txEntry is null)
                    {
                        txEntry = new TrackedTransactionEntry(
                            new WeakReference<DbTransaction>(tx),
                            dbContext is not null ? new WeakReference<DbContext>(dbContext) : null);
                        _trackedTransactions.Add(txEntry);
                    }

                    txEntry.DmlIndices.AddRange(dmlIndices);
                }
            }
        }

        public void TrackSqlClientCommand(
            Guid operationId,
            DbCommand dbCommand,
            List<int> commandIndices,
            List<SqlStatementSqlParser.ParsedBatchStatement> parsedStatements)
        {
            _sqlClientTrackers.Add(new TrackedSqlClientEntry(
                operationId,
                new WeakReference<DbCommand>(dbCommand),
                commandIndices,
                parsedStatements));
        }

        public void ApplyEfCoreNonQueryResult(Guid commandId, DbCommand dbCommand, int nonQueryRows)
        {
            TrackedEfCommandEntry? entry = FindTrackedEfCommand(commandId, dbCommand);
            if (entry is null)
            {
                return;
            }

            List<int> dmlIndices = GetDmlIndices(entry);
            if (dmlIndices.Count == 1)
            {
                SetStatementRowsAffected(dmlIndices[0], nonQueryRows);
            }
            else if (dmlIndices.Count > 1 && nonQueryRows == 0)
            {
                foreach (int idx in dmlIndices)
                {
                    SetStatementRowsAffected(idx, 0);
                }
            }

            // Multi-DML batch with nonQueryRows > 0 remains RowsAffected = null unless SaveChangesCompleted resolves it.
            if (dmlIndices.Count <= 1)
            {
                _efCommandTrackers.Remove(entry);
            }
        }

        public void ApplyEfCoreReaderExecuted(Guid commandId, DbCommand dbCommand, bool hasRows, int recordsAffected)
        {
            TrackedEfCommandEntry? entry = FindTrackedEfCommand(commandId, dbCommand);
            if (entry is null)
            {
                return;
            }

            entry.HasRows = hasRows;
            if (recordsAffected >= 0)
            {
                entry.ReaderRecordsAffected = recordsAffected;
            }

            if (entry.CommandIndices.Count == 1)
            {
                int idx = entry.CommandIndices[0];
                SqlStatementSqlParser.ParsedBatchStatement parsed = entry.ParsedStatements[0];
                if (string.Equals(parsed.Operation, "SELECT", StringComparison.OrdinalIgnoreCase))
                {
                    if (!parsed.IsScalarAggregateQuery)
                    {
                        SetStatementRowsReturned(idx, hasRows ? 1 : 0);
                    }
                }
                else if (SqlStatementSqlParser.IsWriteOperation(parsed.Operation))
                {
                    if (recordsAffected >= 0)
                    {
                        SetStatementRowsAffected(idx, recordsAffected);
                    }
                    else if (parsed.HasReturningOrOutput && !parsed.HasRowCountEpilogue)
                    {
                        SetStatementRowsAffected(idx, hasRows ? 1 : 0);
                    }
                }
            }
            else if (recordsAffected == 0)
            {
                foreach (int idx in GetDmlIndices(entry))
                {
                    SetStatementRowsAffected(idx, 0);
                }
            }
        }

        public void ApplyEfCoreDataReaderDisposing(Guid commandId, DbCommand dbCommand, int readCount, int recordsAffected)
        {
            TrackedEfCommandEntry? entry = FindTrackedEfCommand(commandId, dbCommand);
            if (entry is null)
            {
                return;
            }

            if (recordsAffected >= 0)
            {
                entry.ReaderRecordsAffected = recordsAffected;
            }

            if (entry.CommandIndices.Count == 1)
            {
                int idx = entry.CommandIndices[0];
                SqlStatementSqlParser.ParsedBatchStatement parsed = entry.ParsedStatements[0];
                if (string.Equals(parsed.Operation, "SELECT", StringComparison.OrdinalIgnoreCase))
                {
                    if (!parsed.IsScalarAggregateQuery)
                    {
                        int effectiveRows = entry.HasRows switch
                        {
                            false => 0,
                            true => Math.Max(1, readCount - 1),
                            null => readCount > 1 ? readCount - 1 : 0
                        };
                        SetStatementRowsReturned(idx, effectiveRows);
                    }

                    _efCommandTrackers.Remove(entry);
                    return;
                }

                if (SqlStatementSqlParser.IsWriteOperation(parsed.Operation))
                {
                    if (entry.ReaderRecordsAffected is >= 0)
                    {
                        SetStatementRowsAffected(idx, entry.ReaderRecordsAffected.Value);
                        _efCommandTrackers.Remove(entry);
                        return;
                    }

                    if (parsed.HasReturningOrOutput && !parsed.HasRowCountEpilogue)
                    {
                        int effectiveRows = entry.HasRows switch
                        {
                            false => 0,
                            true => Math.Max(1, readCount - 1),
                            null => readCount > 1 ? readCount - 1 : 0
                        };
                        SetStatementRowsAffected(idx, effectiveRows);
                        _efCommandTrackers.Remove(entry);
                        return;
                    }

                    // SQL Server SET NOCOUNT ON; ... SELECT @@ROWCOUNT; stays pending until SaveChangesCompleted/Failed.
                    return;
                }
            }
            else if (entry.ReaderRecordsAffected == 0)
            {
                foreach (int idx in GetDmlIndices(entry))
                {
                    SetStatementRowsAffected(idx, 0);
                }

                _efCommandTrackers.Remove(entry);
            }
        }

        public void ApplyEfCoreCommandError(Guid commandId, DbCommand dbCommand)
        {
            TrackedEfCommandEntry? entry = FindTrackedEfCommand(commandId, dbCommand);
            if (entry is null)
            {
                return;
            }

            foreach (int idx in entry.CommandIndices)
            {
                SetStatementRowsAffected(idx, 0);
                SetStatementRowsReturned(idx, 0);
            }

            _efCommandTrackers.Remove(entry);
        }

        public void RecordSaveChangesStarting(DbContext context, Dictionary<(string Table, string Op), int> trackedCounts)
        {
            for (int i = _pendingSaveChanges.Count - 1; i >= 0; i--)
            {
                if (!_pendingSaveChanges[i].ContextRef.TryGetTarget(out DbContext? existing) || ReferenceEquals(existing, context))
                {
                    _pendingSaveChanges.RemoveAt(i);
                }
            }

            _pendingSaveChanges.Add(new PendingSaveChangesEntry(new WeakReference<DbContext>(context), trackedCounts));
        }

        public void ApplySaveChangesCompleted(DbContext context, int entitiesSavedCount)
        {
            _ = PopSaveChangesEntry(context);
            List<TrackedEfCommandEntry> contextCommands = FindPendingCommandsForContext(context);

            // Aspect 1 (Defect 7): Only commands with CommandSource.SaveChanges belong to SaveChanges.
            // - If EntitiesSavedCount <= 0: zero any unknown RowsAffected.
            // - If exactly 1 DML statement ran in SaveChanges: assign EntitiesSavedCount.
            // - In a multi-statement EF SaveChanges batch: EF Core checks affected rows of every UPDATE/DELETE
            //   it generates and throws DbUpdateConcurrencyException if count != 1. Therefore any UPDATE/DELETE
            //   whose WHERE clause binds the entity's full primary key in context.Model affected exactly 1 row
            //   (and is still zeroed out later if an explicit enclosing transaction rolls back).
            List<int> allDmlIndicesInSaveChanges = [];
            foreach (TrackedEfCommandEntry cmdEntry in contextCommands)
            {
                if (!cmdEntry.IsFromSaveChanges)
                {
                    continue;
                }

                foreach (int idx in GetDmlIndices(cmdEntry))
                {
                    allDmlIndicesInSaveChanges.Add(idx);
                }
            }

            if (entitiesSavedCount <= 0)
            {
                foreach (int idx in allDmlIndicesInSaveChanges)
                {
                    if (idx >= 0 && idx < Commands.Count && Commands[idx].Statement?.RowsAffected is null)
                    {
                        SetStatementRowsAffected(idx, 0);
                    }
                }
            }
            else if (allDmlIndicesInSaveChanges.Count == 1)
            {
                int idx = allDmlIndicesInSaveChanges[0];
                if (idx >= 0 && idx < Commands.Count && Commands[idx].Statement?.RowsAffected is null)
                {
                    SetStatementRowsAffected(idx, entitiesSavedCount);
                }
            }
            else if (allDmlIndicesInSaveChanges.Count > 1)
            {
                foreach (int idx in allDmlIndicesInSaveChanges)
                {
                    if (idx >= 0 && idx < Commands.Count)
                    {
                        SqlStatementEvidenceRecord? stmt = Commands[idx].Statement;
                        if (stmt is not null
                            && stmt.RowsAffected is null
                            && SqlStatementSqlParser.StatementWhereHoldsFullPrimaryKey(stmt, context))
                        {
                            SetStatementRowsAffected(idx, 1);
                        }
                    }
                }
            }

            foreach (TrackedEfCommandEntry cmdEntry in contextCommands)
            {
                if (cmdEntry.IsFromSaveChanges)
                {
                    _efCommandTrackers.Remove(cmdEntry);
                }
            }
        }

        public void ApplySaveChangesFailed(DbContext context)
        {
            _ = PopSaveChangesEntry(context);
            foreach (TrackedEfCommandEntry cmdEntry in FindPendingCommandsForContext(context))
            {
                if (!cmdEntry.IsFromSaveChanges)
                {
                    continue;
                }

                foreach (int idx in GetDmlIndices(cmdEntry))
                {
                    SetStatementRowsAffected(idx, 0);
                }

                _efCommandTrackers.Remove(cmdEntry);
            }
        }

        public void ApplyTransactionCommitted(DbTransaction? tx, DbContext? context)
        {
            for (int i = _trackedTransactions.Count - 1; i >= 0; i--)
            {
                TrackedTransactionEntry entry = _trackedTransactions[i];
                if (MatchesTransaction(entry, tx, context))
                {
                    entry.Committed = true;
                }
            }
        }

        public void ApplyTransactionRolledBack(DbTransaction? tx, DbContext? context, bool onlyIfUncommitted)
        {
            for (int i = _trackedTransactions.Count - 1; i >= 0; i--)
            {
                TrackedTransactionEntry entry = _trackedTransactions[i];
                if (!MatchesTransaction(entry, tx, context))
                {
                    continue;
                }

                if (!onlyIfUncommitted || !entry.Committed)
                {
                    foreach (int idx in entry.DmlIndices)
                    {
                        SetStatementRowsAffected(idx, 0);
                    }
                }

                _trackedTransactions.RemoveAt(i);
            }
        }

        private TrackedTransactionEntry? FindTrackedTransaction(DbTransaction tx)
        {
            for (int i = _trackedTransactions.Count - 1; i >= 0; i--)
            {
                if (_trackedTransactions[i].TransactionRef.TryGetTarget(out DbTransaction? target)
                    && ReferenceEquals(target, tx))
                {
                    return _trackedTransactions[i];
                }
            }

            return null;
        }

        private static bool MatchesTransaction(TrackedTransactionEntry entry, DbTransaction? tx, DbContext? context)
        {
            if (tx is not null
                && entry.TransactionRef.TryGetTarget(out DbTransaction? trackedTx)
                && ReferenceEquals(trackedTx, tx))
            {
                return true;
            }

            if (tx is null
                && context is not null
                && entry.ContextRef is not null
                && entry.ContextRef.TryGetTarget(out DbContext? trackedCtx)
                && ReferenceEquals(trackedCtx, context))
            {
                return true;
            }

            return false;
        }

        public void ApplySqlClientCommandAfter(Guid operationId, DbCommand? dbCommand, int? rowsAffected)
        {
            TrackedSqlClientEntry? entry = FindTrackedSqlClient(operationId, dbCommand);
            if (entry is null)
            {
                return;
            }

            if (rowsAffected.HasValue)
            {
                List<int> dmlIndices = [];
                for (int i = 0; i < entry.CommandIndices.Count; i++)
                {
                    if (SqlStatementSqlParser.IsWriteOperation(entry.ParsedStatements[i].Operation))
                    {
                        dmlIndices.Add(entry.CommandIndices[i]);
                    }
                }

                if (dmlIndices.Count == 1)
                {
                    SetStatementRowsAffected(dmlIndices[0], rowsAffected.Value);
                }
                else if (dmlIndices.Count > 1 && rowsAffected.Value == 0)
                {
                    foreach (int idx in dmlIndices)
                    {
                        SetStatementRowsAffected(idx, 0);
                    }
                }
            }

            _sqlClientTrackers.Remove(entry);
        }

        public void ApplySqlClientCommandError(Guid operationId, DbCommand? dbCommand)
        {
            TrackedSqlClientEntry? entry = FindTrackedSqlClient(operationId, dbCommand);
            if (entry is null)
            {
                return;
            }

            foreach (int idx in entry.CommandIndices)
            {
                SetStatementRowsAffected(idx, 0);
                SetStatementRowsReturned(idx, 0);
            }

            _sqlClientTrackers.Remove(entry);
        }

        private TrackedEfCommandEntry? FindTrackedEfCommand(Guid commandId, DbCommand dbCommand)
        {
            for (int i = _efCommandTrackers.Count - 1; i >= 0; i--)
            {
                TrackedEfCommandEntry candidate = _efCommandTrackers[i];
                if (commandId != Guid.Empty && candidate.CommandId == commandId)
                {
                    return candidate;
                }

                if (candidate.CommandRef.TryGetTarget(out DbCommand? target) && ReferenceEquals(target, dbCommand))
                {
                    return candidate;
                }
            }

            return null;
        }

        private TrackedSqlClientEntry? FindTrackedSqlClient(Guid operationId, DbCommand? dbCommand)
        {
            for (int i = _sqlClientTrackers.Count - 1; i >= 0; i--)
            {
                TrackedSqlClientEntry candidate = _sqlClientTrackers[i];
                if (operationId != Guid.Empty && candidate.OperationId == operationId)
                {
                    return candidate;
                }

                if (dbCommand is not null
                    && candidate.CommandRef.TryGetTarget(out DbCommand? target)
                    && ReferenceEquals(target, dbCommand))
                {
                    return candidate;
                }
            }

            return null;
        }

        private List<TrackedEfCommandEntry> FindPendingCommandsForContext(DbContext context)
        {
            List<TrackedEfCommandEntry> matched = [];
            foreach (TrackedEfCommandEntry candidate in _efCommandTrackers)
            {
                if (candidate.ContextRef is not null
                    && candidate.ContextRef.TryGetTarget(out DbContext? target)
                    && ReferenceEquals(target, context))
                {
                    matched.Add(candidate);
                }
            }

            return matched;
        }

        private PendingSaveChangesEntry? PopSaveChangesEntry(DbContext context)
        {
            for (int i = _pendingSaveChanges.Count - 1; i >= 0; i--)
            {
                if (_pendingSaveChanges[i].ContextRef.TryGetTarget(out DbContext? target)
                    && ReferenceEquals(target, context))
                {
                    PendingSaveChangesEntry entry = _pendingSaveChanges[i];
                    _pendingSaveChanges.RemoveAt(i);
                    return entry;
                }
            }

            return null;
        }

        private static List<int> GetDmlIndices(TrackedEfCommandEntry entry)
        {
            List<int> indices = [];
            for (int i = 0; i < entry.CommandIndices.Count; i++)
            {
                if (SqlStatementSqlParser.IsWriteOperation(entry.ParsedStatements[i].Operation))
                {
                    indices.Add(entry.CommandIndices[i]);
                }
            }

            return indices;
        }

        private void SetStatementRowsReturned(int index, int rowsReturned)
        {
            if (index < 0 || index >= Commands.Count)
            {
                return;
            }

            ObservedSqlCommand current = Commands[index];
            SqlStatementEvidenceRecord? updatedStmt = current.Statement is not null
                ? current.Statement with { RowsReturned = rowsReturned }
                : null;
            Commands[index] = current with { RowsReadCount = rowsReturned, Statement = updatedStmt };
        }

        private void SetStatementRowsAffected(int index, int rowsAffected)
        {
            if (index < 0 || index >= Commands.Count)
            {
                return;
            }

            ObservedSqlCommand current = Commands[index];
            SqlStatementEvidenceRecord? updatedStmt = current.Statement is not null
                ? current.Statement with { RowsAffected = rowsAffected }
                : null;
            Commands[index] = current with { Statement = updatedStmt };
        }

        private sealed class TrackedEfCommandEntry(
            Guid commandId,
            WeakReference<DbCommand> commandRef,
            WeakReference<DbContext>? contextRef,
            bool isFromSaveChanges,
            List<int> commandIndices,
            List<SqlStatementSqlParser.ParsedBatchStatement> parsedStatements)
        {
            public Guid CommandId { get; } = commandId;
            public WeakReference<DbCommand> CommandRef { get; } = commandRef;
            public WeakReference<DbContext>? ContextRef { get; } = contextRef;
            public bool IsFromSaveChanges { get; } = isFromSaveChanges;
            public List<int> CommandIndices { get; } = commandIndices;
            public List<SqlStatementSqlParser.ParsedBatchStatement> ParsedStatements { get; } = parsedStatements;
            public bool? HasRows { get; set; }
            public int? ReaderRecordsAffected { get; set; }
        }

        private sealed class TrackedTransactionEntry(
            WeakReference<DbTransaction> transactionRef,
            WeakReference<DbContext>? contextRef)
        {
            public WeakReference<DbTransaction> TransactionRef { get; } = transactionRef;
            public WeakReference<DbContext>? ContextRef { get; } = contextRef;
            public List<int> DmlIndices { get; } = [];
            public bool Committed { get; set; }
        }

        private sealed class TrackedSqlClientEntry(
            Guid operationId,
            WeakReference<DbCommand> commandRef,
            List<int> commandIndices,
            List<SqlStatementSqlParser.ParsedBatchStatement> parsedStatements)
        {
            public Guid OperationId { get; } = operationId;
            public WeakReference<DbCommand> CommandRef { get; } = commandRef;
            public List<int> CommandIndices { get; } = commandIndices;
            public List<SqlStatementSqlParser.ParsedBatchStatement> ParsedStatements { get; } = parsedStatements;
        }

        private sealed record PendingSaveChangesEntry(
            WeakReference<DbContext> ContextRef,
            Dictionary<(string Table, string Op), int> TrackedCounts);

        public void RecordEfCoreCommand(
            DbCommand dbCommand,
            string operation,
            string tableName,
            string sql,
            DateTimeOffset observedAtUtc)
        {
            PruneStalePending(observedAtUtc);
            _pendingEfCommands.Add(new PendingEfCoreCommand(
                new WeakReference<DbCommand>(dbCommand),
                operation,
                tableName,
                sql,
                observedAtUtc));
        }

        public bool TryConsumeMatchingEfCoreCommand(
            DbCommand dbCommand,
            string operation,
            string tableName,
            string sql,
            DateTimeOffset observedAtUtc)
        {
            PruneStalePending(observedAtUtc);

            // 1. Exact DbCommand object match (EF Core over Microsoft.Data.SqlClient / System.Data.SqlClient).
            for (int i = 0; i < _pendingEfCommands.Count; i++)
            {
                if (_pendingEfCommands[i].CommandRef.TryGetTarget(out DbCommand? efCmd)
                    && ReferenceEquals(efCmd, dbCommand))
                {
                    _pendingEfCommands.RemoveAt(i);
                    return true;
                }
            }

            // 2. Identical (Operation, TableName, CommandText) within a narrow window in the same AsyncLocal scope.
            for (int i = 0; i < _pendingEfCommands.Count; i++)
            {
                PendingEfCoreCommand pending = _pendingEfCommands[i];
                if ((observedAtUtc - pending.ObservedAtUtc) <= EfCoreDedupWindow
                    && string.Equals(pending.Operation, operation, StringComparison.Ordinal)
                    && string.Equals(pending.TableName, tableName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(pending.CommandText, sql, StringComparison.Ordinal))
                {
                    _pendingEfCommands.RemoveAt(i);
                    return true;
                }
            }

            return false;
        }

        private void PruneStalePending(DateTimeOffset now)
        {
            for (int i = _pendingEfCommands.Count - 1; i >= 0; i--)
            {
                if ((now - _pendingEfCommands[i].ObservedAtUtc) > PendingEfRetentionWindow)
                {
                    _pendingEfCommands.RemoveAt(i);
                }
            }
        }
    }

    private sealed record PendingEfCoreCommand(
        WeakReference<DbCommand> CommandRef,
        string Operation,
        string TableName,
        string CommandText,
        DateTimeOffset ObservedAtUtc);

    private sealed class CaptureScope(
        ScopedEfSqlAuditListener owner,
        CaptureBufferState? previous,
        CaptureBufferState? previousFallback,
        CaptureBufferState expected,
        bool usedFallback,
        string? captureTraceId) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            owner._activeBuffer.Value = previous;
            if (!string.IsNullOrWhiteSpace(captureTraceId))
            {
                owner._activeBuffersByTraceId.TryRemove(
                    new KeyValuePair<string, CaptureBufferState>(captureTraceId, expected));
            }

            if (usedFallback)
            {
                Interlocked.CompareExchange(ref owner._fallbackActiveBuffer, previousFallback, expected);
            }
        }
    }
}
