using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Muonroi.SecurityTesting.Internal;
using Muonroi.SecurityTesting.Sandbox;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Captured SQL read/write command observed in-process via EF Core and ADO.NET/SqlClient
/// <see cref="DiagnosticListener"/> sources without requiring provider-specific package references.
/// </summary>
internal sealed record ObservedSqlCommand(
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
    int? RowsReadCount = null);

/// <summary>
/// Aggregated SQL read/write telemetry computed from captured <see cref="ObservedSqlCommand"/> entries,
/// separating <c>INSERT</c>, <c>UPDATE</c>, and <c>DELETE</c>/<c>MERGE</c> counts as well as entity IDs
/// referenced specifically in mutating (<c>UPDATE</c>/<c>DELETE</c>/<c>MERGE</c>) vs <c>INSERT</c> statements
/// and ordered substantive write events.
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
    bool HasTenantPredicate = false,
    bool HasTenantInsert = false,
    IReadOnlyList<string>? WhereParameterValues = null,
    IReadOnlyList<string>? InsertParameterValues = null,
    int? RowsReadCount = null);

/// <summary>
/// Thread-safe, AsyncLocal-scoped EF Core and ADO.NET (<c>SqlClientDiagnosticListener</c>)
/// <see cref="DiagnosticListener"/> observer used by deep simulation modules to verify database reads,
/// mutations, idempotency, SQL taint, and multi-tenant <c>WHERE TenantId</c> scoping across EF Core and Dapper.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
internal sealed class ScopedEfSqlAuditListener : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private const string EfCoreListenerName = "Microsoft.EntityFrameworkCore";
    private const string EfCoreCommandExecutingEvent = "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting";
    private const string EfCoreCommandExecutedEvent = "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuted";
    private const string EfCoreDataReaderDisposingEvent = "Microsoft.EntityFrameworkCore.Database.Command.DataReaderDisposing";
    private const string SqlClientListenerName = "SqlClientDiagnosticListener";
    private const string MicrosoftSqlClientWriteCommandBeforeEvent = "Microsoft.Data.SqlClient.WriteCommandBefore";
    private const string SystemSqlClientWriteCommandBeforeEvent = "System.Data.SqlClient.WriteCommandBefore";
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

    private static int s_activeCaptureCount;
    private static long s_globalWriteSequence;

    private readonly AsyncLocal<CaptureBufferState?> _activeBuffer = new();
    private readonly ConcurrentBag<IDisposable> _subscriptions = [];
    private readonly IDisposable _allListenersSubscription;
    private CaptureBufferState? _fallbackActiveBuffer;
    private int _disposed;

    public ScopedEfSqlAuditListener()
    {
        _allListenersSubscription = DiagnosticListener.AllListeners.Subscribe(this);
    }

    public IDisposable BeginCapture(out List<ObservedSqlCommand> buffer, bool allowFallbackAcrossThreads = false)
    {
        buffer = [];
        CaptureBufferState? previous = _activeBuffer.Value;
        CaptureBufferState? previousFallback = Volatile.Read(ref _fallbackActiveBuffer);
        CaptureBufferState next = new(buffer);
        _activeBuffer.Value = next;
        if (allowFallbackAcrossThreads)
        {
            Volatile.Write(ref _fallbackActiveBuffer, next);
            Interlocked.Increment(ref s_activeCaptureCount);
        }

        return new CaptureScope(this, previous, previousFallback, next, allowFallbackAcrossThreads);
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
        CaptureBufferState? state = _activeBuffer.Value
            ?? (Volatile.Read(ref s_activeCaptureCount) == 1 ? Volatile.Read(ref _fallbackActiveBuffer) : null);
        if (state is null || value.Value is null)
        {
            return;
        }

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

        bool isEfCoreEvent = string.Equals(value.Key, EfCoreCommandExecutingEvent, StringComparison.Ordinal);
        bool isSqlClientEvent = !isEfCoreEvent
            && (string.Equals(value.Key, MicrosoftSqlClientWriteCommandBeforeEvent, StringComparison.Ordinal)
                || string.Equals(value.Key, SystemSqlClientWriteCommandBeforeEvent, StringComparison.Ordinal));

        if (!isEfCoreEvent && !isSqlClientEvent)
        {
            return;
        }

        PropertyInfo? commandProp = value.Value.GetType().GetProperty("Command", BindingFlags.Public | BindingFlags.Instance);
        if (commandProp?.GetValue(value.Value) is not DbCommand dbCommand)
        {
            return;
        }

        string sql = dbCommand.CommandText ?? string.Empty;
        if (string.IsNullOrWhiteSpace(sql))
        {
            return;
        }

        IReadOnlyList<(string Operation, string TableName)> classified = ClassifySqlCommands(sql);
        if (classified.Count == 0)
        {
            return;
        }

        bool hasTenantPredicate = HasTenantFilterInWhere(sql, dbCommand);
        IReadOnlyList<string>? allReferencedIdValues = ExtractReferencedIdValues(dbCommand, sql);
        IReadOnlyList<string>? allWhereParamValues = ExtractWhereParameterValues(dbCommand, sql);
        string[]? batchSegments = classified.Count > 1
            ? sql.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : null;
        DateTimeOffset observedAtUtc = DateTimeOffset.UtcNow;

        lock (state.Commands)
        {
            // QA wave15 C2: a batched DbCommand (EF SaveChanges batch, raw
            // multi-statement SQL) records one ObservedSqlCommand per
            // mutated table, so "INSERT INTO SystemLogs...; UPDATE Orders..."
            // can never hide the substantive write behind the passive one.
            for (int idx = 0; idx < classified.Count; idx++)
            {
                (string operation, string tableName) = classified[idx];
                if (isEfCoreEvent)
                {
                    state.RecordEfCoreCommand(dbCommand, operation, tableName, sql, observedAtUtc);
                }
                else if (state.TryConsumeMatchingEfCoreCommand(dbCommand, operation, tableName, sql, observedAtUtc))
                {
                    // Avoid double-counting when EF Core executes over Microsoft.Data.SqlClient / System.Data.SqlClient.
                    continue;
                }

                IReadOnlyList<string>? cmdReferencedIds = allReferencedIdValues;
                string effectiveSegmentSql = sql;
                if (batchSegments is { Length: > 1 })
                {
                    string? matchedSegment = FindMatchingBatchSegment(batchSegments, operation, tableName);
                    if (!string.IsNullOrWhiteSpace(matchedSegment))
                    {
                        effectiveSegmentSql = matchedSegment;
                        cmdReferencedIds = ExtractReferencedIdValuesForSegment(dbCommand, matchedSegment);
                    }
                }

                bool segHasTenantPredicate = batchSegments is { Length: > 1 }
                    ? HasTenantFilterInWhere(effectiveSegmentSql, dbCommand)
                    : hasTenantPredicate;
                IReadOnlyList<string>? segWhereParamValues = batchSegments is { Length: > 1 }
                    ? ExtractWhereParameterValues(dbCommand, effectiveSegmentSql)
                    : allWhereParamValues;
                bool segHasTenantInsert = IsInsertOperation(operation)
                    && HasTenantColumnInInsert(effectiveSegmentSql, dbCommand);
                IReadOnlyList<string>? segInsertParamValues = IsInsertOperation(operation)
                    ? ExtractInsertParameterValues(dbCommand, effectiveSegmentSql)
                    : null;

                long writeSequence = IsWriteOperation(operation)
                    ? Interlocked.Increment(ref s_globalWriteSequence)
                    : 0;
                IReadOnlyList<string>? updatedColumns = IsUpdateOperation(operation)
                    ? ExtractUpdatedColumns(effectiveSegmentSql)
                    : null;

                int addedIndex = state.Commands.Count;
                state.Commands.Add(new ObservedSqlCommand(
                    operation,
                    tableName,
                    sql,
                    segHasTenantPredicate,
                    observedAtUtc,
                    cmdReferencedIds,
                    writeSequence,
                    updatedColumns,
                    segHasTenantInsert,
                    segWhereParamValues,
                    segInsertParamValues));

                if (isEfCoreEvent && string.Equals(operation, "SELECT", StringComparison.OrdinalIgnoreCase))
                {
                    state.TrackEfCoreSelectCommandIndex(dbCommand, addedIndex);
                }
            }
        }
    }

    private static void TryHandleEfCoreCommandExecuted(CaptureBufferState state, object eventPayload)
    {
        try
        {
            Type payloadType = eventPayload.GetType();
            PropertyInfo? cmdProp = payloadType.GetProperty("Command", BindingFlags.Public | BindingFlags.Instance);
            PropertyInfo? resultProp = payloadType.GetProperty("Result", BindingFlags.Public | BindingFlags.Instance);
            if (cmdProp?.GetValue(eventPayload) is not DbCommand dbCommand
                || resultProp?.GetValue(eventPayload) is not DbDataReader dataReader)
            {
                return;
            }

            // At CommandExecuted (immediately after ExecuteReader, before Read/Dispose), DbDataReader.HasRows
            // accurately reflects whether >= 1 row was returned across SQLite, SqlServer, and Npgsql.
            int initialRowsRead = dataReader.HasRows ? 1 : 0;
            lock (state.Commands)
            {
                state.SetEfCoreSelectHasRows(dbCommand, dataReader.HasRows, initialRowsRead);
            }
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[ScopedEfSqlAuditListener] Could not inspect CommandExecuted DbDataReader.HasRows: {Message}",
                ex.Message);
        }
    }

    private static void TryHandleEfCoreDataReaderDisposing(CaptureBufferState state, object eventPayload)
    {
        try
        {
            Type payloadType = eventPayload.GetType();
            PropertyInfo? cmdProp = payloadType.GetProperty("Command", BindingFlags.Public | BindingFlags.Instance);
            PropertyInfo? readCountProp = payloadType.GetProperty("ReadCount", BindingFlags.Public | BindingFlags.Instance);
            if (cmdProp?.GetValue(eventPayload) is not DbCommand dbCommand
                || readCountProp?.GetValue(eventPayload) is not int readCount)
            {
                return;
            }

            lock (state.Commands)
            {
                state.ApplyEfCoreSelectRowsRead(dbCommand, readCount);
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
            ?? (static t => IsTelemetryOrInfrastructureTable(t ?? string.Empty));

        int readCount = 0;
        int? totalRowsRead = null;
        int writeCount = 0;
        int insertCount = 0;
        int updateCount = 0;
        int deleteCount = 0;
        bool hasTenantPredicate = false;
        bool hasTenantInsert = false;
        List<string> whereParameterValues = [];
        HashSet<string> seenWhereParamValues = new(StringComparer.OrdinalIgnoreCase);
        List<string> insertParameterValues = [];
        HashSet<string> seenInsertParamValues = new(StringComparer.OrdinalIgnoreCase);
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

        foreach (ObservedSqlCommand cmd in commands)
        {
            bool isPassive = passiveCheck(cmd.TableName);
            if (!isPassive && cmd.HasTenantPredicate)
            {
                hasTenantPredicate = true;
            }

            if (!isPassive && cmd.HasTenantInsert)
            {
                hasTenantInsert = true;
            }

            if (!isPassive && cmd.WhereParameterValues is { Count: > 0 })
            {
                foreach (string val in cmd.WhereParameterValues)
                {
                    if (whereParameterValues.Count < maxReferencedIds
                        && !string.IsNullOrWhiteSpace(val)
                        && seenWhereParamValues.Add(val))
                    {
                        whereParameterValues.Add(val);
                    }
                }
            }

            if (!isPassive && cmd.InsertParameterValues is { Count: > 0 })
            {
                foreach (string val in cmd.InsertParameterValues)
                {
                    if (insertParameterValues.Count < maxReferencedIds
                        && !string.IsNullOrWhiteSpace(val)
                        && seenInsertParamValues.Add(val))
                    {
                        insertParameterValues.Add(val);
                    }
                }
            }

            bool isSelect = string.Equals(cmd.Operation, "SELECT", StringComparison.OrdinalIgnoreCase);
            bool isWrite = IsWriteOperation(cmd.Operation);
            bool isInsert = IsInsertOperation(cmd.Operation);
            bool isUpdate = IsUpdateOperation(cmd.Operation);
            bool isDeleteOrMerge = IsDeleteOrMergeOperation(cmd.Operation);

            if (isSelect)
            {
                readCount++;
                if (!isPassive && cmd.RowsReadCount.HasValue)
                {
                    totalRowsRead = (totalRowsRead ?? 0) + cmd.RowsReadCount.Value;
                }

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
            HasTenantPredicate: hasTenantPredicate,
            HasTenantInsert: hasTenantInsert,
            WhereParameterValues: whereParameterValues.Count > 0 ? whereParameterValues : null,
            InsertParameterValues: insertParameterValues.Count > 0 ? insertParameterValues : null,
            RowsReadCount: totalRowsRead);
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

        (operation, tableName) = classified.FirstOrDefault(
            static c => IsWriteOperation(c.Operation)
                && !PassiveWriteTableClassifier.IsPassiveTable(c.TableName),
            classified[0]);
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
        _allListenersSubscription.Dispose();
        while (_subscriptions.TryTake(out IDisposable? sub))
        {
            sub.Dispose();
        }
    }

    /// <summary>
    /// Wave 15: delegates to <see cref="PassiveWriteTableClassifier"/> so EF/ADO.NET simulation
    /// oracles exclude exactly the same log/audit/telemetry tables (including durable request
    /// journals such as <c>SystemLogs</c>) as the Enterprise probe-capture oracle. An empty
    /// table name keeps the historical simulation behaviour of "not a business table" (it only
    /// occurs for reads without a parseable <c>FROM</c>); write classification always carries a
    /// table name, and unparseable writes still count as substantive via the classifier.
    /// </summary>
    internal static bool IsTelemetryOrInfrastructureTable(
        string tableName,
        IEnumerable<string>? additionalPassivePatterns = null,
        IEnumerable<string>? substantiveTableNames = null)
    {
        return string.IsNullOrWhiteSpace(tableName)
            || PassiveWriteTableClassifier.IsPassiveTable(tableName, additionalPassivePatterns, substantiveTableNames);
    }

    /// <summary>Wave 15: true when an observed command mutates substantive (non-log/audit/telemetry) state.</summary>
    internal static bool IsSubstantiveWrite(
        ObservedSqlCommand command,
        IEnumerable<string>? additionalPassivePatterns = null,
        IEnumerable<string>? substantiveTableNames = null)
    {
        return PassiveWriteTableClassifier.IsSubstantiveWriteOperation(
            command.Operation,
            command.TableName,
            additionalPassivePatterns,
            substantiveTableNames);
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

            foreach (Type dbContextType in dbContextTypes)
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

    private sealed class CaptureBufferState(List<ObservedSqlCommand> commands)
    {
        private readonly List<PendingEfCoreCommand> _pendingEfCommands = [];
        private readonly List<(WeakReference<DbCommand> CommandRef, int CommandIndex, bool? HasRows)> _efSelectCommandIndices = [];

        public List<ObservedSqlCommand> Commands { get; } = commands;

        public void TrackEfCoreSelectCommandIndex(DbCommand dbCommand, int commandIndex)
        {
            _efSelectCommandIndices.Add((new WeakReference<DbCommand>(dbCommand), commandIndex, null));
        }

        public void SetEfCoreSelectHasRows(DbCommand dbCommand, bool hasRows, int initialRowsRead)
        {
            for (int i = _efSelectCommandIndices.Count - 1; i >= 0; i--)
            {
                if (_efSelectCommandIndices[i].CommandRef.TryGetTarget(out DbCommand? candidate)
                    && ReferenceEquals(candidate, dbCommand))
                {
                    int idx = _efSelectCommandIndices[i].CommandIndex;
                    _efSelectCommandIndices[i] = (_efSelectCommandIndices[i].CommandRef, idx, hasRows);
                    if (idx >= 0 && idx < Commands.Count)
                    {
                        Commands[idx] = Commands[idx] with { RowsReadCount = initialRowsRead };
                    }

                    return;
                }
            }
        }

        public void ApplyEfCoreSelectRowsRead(DbCommand dbCommand, int readCount)
        {
            for (int i = _efSelectCommandIndices.Count - 1; i >= 0; i--)
            {
                if (_efSelectCommandIndices[i].CommandRef.TryGetTarget(out DbCommand? candidate)
                    && ReferenceEquals(candidate, dbCommand))
                {
                    int idx = _efSelectCommandIndices[i].CommandIndex;
                    bool? hasRows = _efSelectCommandIndices[i].HasRows;
                    if (idx >= 0 && idx < Commands.Count)
                    {
                        int effectiveRows = hasRows switch
                        {
                            false => 0,
                            true => Math.Max(1, readCount - 1),
                            null => readCount > 1 ? readCount - 1 : 0
                        };
                        Commands[idx] = Commands[idx] with { RowsReadCount = effectiveRows };
                    }

                    _efSelectCommandIndices.RemoveAt(i);
                    return;
                }
            }
        }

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
        bool usedFallback) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            owner._activeBuffer.Value = previous;
            if (usedFallback)
            {
                Interlocked.CompareExchange(ref owner._fallbackActiveBuffer, previousFallback, expected);
                Interlocked.Decrement(ref s_activeCaptureCount);
            }
        }
    }
}
