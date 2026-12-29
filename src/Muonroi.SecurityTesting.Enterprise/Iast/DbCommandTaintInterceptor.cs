// Public only as cross-package internal contract ([EditorBrowsable(Never)]).
#pragma warning disable CS1591
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Iast;

/// <summary>
/// Immutable snapshot of an executed database command observed by <see cref="DbCommandTaintInterceptor"/>.
/// </summary>
/// <param name="CommandText">The SQL command text executed.</param>
/// <param name="IsWriteCommand">Whether the SQL statement performs a state mutation.</param>
/// <param name="ContainsRawTaint">Whether an unparameterized <c>__MUONROI_TAINT_</c> token appeared directly in <paramref name="CommandText"/>.</param>
/// <param name="EndpointId">The endpoint identifier active when the command ran, if known.</param>
/// <param name="ObservedAtUtc">UTC timestamp when the command was intercepted.</param>
public sealed record SqlCommandObservation(
    string CommandText,
    bool IsWriteCommand,
    bool ContainsRawTaint,
    string? EndpointId,
    DateTimeOffset ObservedAtUtc);

/// <summary>
/// EF Core <see cref="DbCommandInterceptor"/> that detects unparameterized SQL taint sinks (<c>MSEC105</c>)
/// using benign deterministic canary tokens (<c>__MUONROI_TAINT_{fieldName}__</c>) and tracks SQL activity for the Layer Oracle.
/// </summary>
public sealed class DbCommandTaintInterceptor : DbCommandInterceptor, IDbTransactionInterceptor
{
    /// <summary>
    /// Benign canary prefix injected into string inputs during <c>MSEC105</c> taint verification.
    /// </summary>
    public const string TaintPrefix = "__MUONROI_TAINT_";

    private static readonly long EfInFlightStaleTicks = Stopwatch.Frequency * 30;

    private readonly SecurityProbeCaptureContext? _captureContext;
    private readonly ILogger? _logger;
    private readonly SecurityTaintMarkerRegistry? _markerRegistry;
    private readonly ConcurrentQueue<SqlCommandObservation> _observations = new();
    private readonly ConcurrentQueue<MSecurityFinding> _findings = new();
    private readonly ConcurrentDictionary<Guid, byte> _seenTaintCommandIds = new();
    private readonly ConcurrentDictionary<Guid, byte> _seenExecutedWriteCommandIds = new();
    private readonly ConcurrentDictionary<Guid, byte> _seenAdoNetBeforeOperationIds = new();
    private readonly ConcurrentDictionary<Guid, byte> _seenAdoNetAfterOperationIds = new();
    private readonly ConditionalWeakTable<DbCommand, EfCommandTrackingState> _efCommandStates = new();
    private readonly object _statementTrackingSync = new();
    private readonly List<TrackedLocalStatementCommand> _trackedStatementCommands = [];
    private readonly List<PendingLocalSaveChanges> _pendingSaveChanges = [];
    private readonly List<TrackedLocalTransaction> _trackedTransactions = [];
    private readonly List<SqlStatementEvidenceRecord> _globalSqlStatements = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="DbCommandTaintInterceptor"/> class.
    /// </summary>
    /// <param name="captureContext">Optional ambient probe capture coordinator.</param>
    /// <param name="logger">Optional diagnostic logger.</param>
    /// <param name="markerRegistry">Optional per-probe taint marker registry for delayed/background SQL sink attribution.</param>
    public DbCommandTaintInterceptor(
        SecurityProbeCaptureContext? captureContext = null,
        ILogger? logger = null,
        SecurityTaintMarkerRegistry? markerRegistry = null)
    {
        _captureContext = captureContext;
        _logger = logger;
        _markerRegistry = markerRegistry;
    }

    /// <summary>Gets all SQL command observations recorded by this interceptor.</summary>
    public IReadOnlyCollection<SqlCommandObservation> Observations => _observations;

    /// <summary>Gets all per-statement SQL evidence records observed by this interceptor (Aspect 1 / S2).</summary>
    public IReadOnlyList<SqlStatementEvidenceRecord> SqlStatements
    {
        get
        {
            lock (_statementTrackingSync)
            {
                return [.. _globalSqlStatements];
            }
        }
    }

    /// <summary>Gets all <c>MSEC105</c> SQL Injection taint findings recorded by this interceptor.</summary>
    public IReadOnlyCollection<MSecurityFinding> Findings => _findings;

    /// <summary>Gets a value indicating whether at least one SQL command (EF Core or ADO.NET/Dapper) was observed since the last reset.</summary>
    public bool HasObservedAnySqlCommands => !_observations.IsEmpty;

    internal bool ShouldProcessGlobalDiagnosticEvent =>
        _captureContext is null || _captureContext.HasAmbientFlowScope;

    /// <summary>
    /// Builds a deterministic benign taint canary string for the specified field name.
    /// </summary>
    /// <param name="fieldName">The parameter or property name.</param>
    /// <returns>Formatted canary token <c>__MUONROI_TAINT_{fieldName}__</c>.</returns>
    public static string CreateCanary(string fieldName)
    {
        string raw = string.IsNullOrWhiteSpace(fieldName) ? "input" : fieldName.Trim();
        StringBuilder sanitized = new(raw.Length);
        foreach (char ch in raw)
        {
            sanitized.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
        }

        return $"{TaintPrefix}{sanitized}__";
    }

    /// <summary>
    /// Builds a deterministic per-probe taint canary string carrying both field name and unique probe ID
    /// (<c>__MUONROI_TAINT_{fieldName}__{probeId}__</c>, preserving <c>__MUONROI_TAINT_{fieldName}__</c> as a prefix)
    /// so delayed/background sinks can be mapped back to their originating endpoint and field (Aspect 4 / A4-3 &amp; A4-4).
    /// </summary>
    public static string CreateProbeCanary(string fieldName, string probeId)
    {
        string rawField = string.IsNullOrWhiteSpace(fieldName) ? "input" : fieldName.Trim();
        StringBuilder sanitizedField = new(rawField.Length);
        foreach (char ch in rawField)
        {
            sanitizedField.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
        }

        string rawProbe = string.IsNullOrWhiteSpace(probeId) ? "p0" : probeId.Trim();
        StringBuilder sanitizedProbe = new(rawProbe.Length);
        foreach (char ch in rawProbe)
        {
            sanitizedProbe.Append(char.IsLetterOrDigit(ch) ? ch : '_');
        }

        return $"{TaintPrefix}{sanitizedField}__{sanitizedProbe}__";
    }

    /// <summary>
    /// Extracts the target table name from a mutating SQL statement (<c>INSERT INTO</c>, <c>UPDATE</c>, <c>DELETE FROM</c>, <c>MERGE INTO</c>, or <c>REPLACE INTO</c>).
    /// </summary>
    /// <param name="sql">The SQL command text.</param>
    /// <returns>The unquoted table name, or <see langword="null"/> if no mutated table name could be parsed.</returns>
    internal static string? ExtractMutatedTableName(string sql)
    {
        IReadOnlyList<string> tables = ExtractMutatedTableNames(sql);
        return tables.Count > 0 ? tables[0] : null;
    }

    /// <summary>
    /// Extracts all target table names mutated across a single or batched multi-statement SQL command
    /// (for example EF Core <c>SaveChanges</c> batches writing both an audit table and a domain entity table in one command).
    /// </summary>
    /// <param name="sql">The SQL command text.</param>
    /// <returns>All extracted unquoted table names in statement order.</returns>
    public static IReadOnlyList<string> ExtractMutatedTableNames(string sql)
    {
        // Wave 15: shared extractor/classifier with the OSS simulation oracles.
        return PassiveWriteTableClassifier.ExtractMutatedTableNames(sql);
    }

    /// <summary>
    /// Clears all recorded observations and findings.
    /// </summary>
    public void Reset()
    {
        while (_observations.TryDequeue(out _))
        {
        }

        while (_findings.TryDequeue(out _))
        {
        }

        _seenTaintCommandIds.Clear();
        _seenExecutedWriteCommandIds.Clear();
        _seenAdoNetBeforeOperationIds.Clear();
        _seenAdoNetAfterOperationIds.Clear();

        lock (_statementTrackingSync)
        {
            _globalSqlStatements.Clear();
            _trackedStatementCommands.Clear();
            _pendingSaveChanges.Clear();
            _trackedTransactions.Clear();
        }
    }

    /// <inheritdoc />
    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result)
    {
        InspectCommand(command, eventData.CommandId, eventData.Context, eventData.CommandSource);
        return base.ReaderExecuting(command, eventData, result);
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        InspectCommand(command, eventData.CommandId, eventData.Context, eventData.CommandSource);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    /// <inheritdoc />
    public override DbDataReader ReaderExecuted(
        DbCommand command,
        CommandExecutedEventData eventData,
        DbDataReader result)
    {
        RecordEfReaderExecuted(command, eventData.CommandId, result);
        RecordExecutedWriteCommand(command, eventData.CommandId);
        // NEVER wrap or advance DbDataReader (NpgsqlModificationCommandBatch casts directly to NpgsqlDataReader).
        return base.ReaderExecuted(command, eventData, result);
    }

    /// <inheritdoc />
    public override ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        DbDataReader result,
        CancellationToken cancellationToken = default)
    {
        RecordEfReaderExecuted(command, eventData.CommandId, result);
        RecordExecutedWriteCommand(command, eventData.CommandId);
        // NEVER wrap or advance DbDataReader (NpgsqlModificationCommandBatch casts directly to NpgsqlDataReader).
        return base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
    }

    /// <inheritdoc />
    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result)
    {
        InspectCommand(command, eventData.CommandId, eventData.Context, eventData.CommandSource);
        return base.NonQueryExecuting(command, eventData, result);
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        InspectCommand(command, eventData.CommandId, eventData.Context, eventData.CommandSource);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    /// <inheritdoc />
    public override int NonQueryExecuted(
        DbCommand command,
        CommandExecutedEventData eventData,
        int result)
    {
        RecordEfNonQueryExecuted(command, eventData.CommandId, result);
        RecordExecutedWriteCommand(command, eventData.CommandId, rowsAffected: result);
        return base.NonQueryExecuted(command, eventData, result);
    }

    /// <inheritdoc />
    public override ValueTask<int> NonQueryExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        RecordEfNonQueryExecuted(command, eventData.CommandId, result);
        RecordExecutedWriteCommand(command, eventData.CommandId, rowsAffected: result);
        return base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
    }

    /// <inheritdoc />
    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result)
    {
        InspectCommand(command, eventData.CommandId, eventData.Context, eventData.CommandSource);
        return base.ScalarExecuting(command, eventData, result);
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result,
        CancellationToken cancellationToken = default)
    {
        InspectCommand(command, eventData.CommandId, eventData.Context, eventData.CommandSource);
        return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }

    /// <inheritdoc />
    public override object? ScalarExecuted(
        DbCommand command,
        CommandExecutedEventData eventData,
        object? result)
    {
        RecordExecutedWriteCommand(command, eventData.CommandId);
        return base.ScalarExecuted(command, eventData, result);
    }

    /// <inheritdoc />
    public override ValueTask<object?> ScalarExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        object? result,
        CancellationToken cancellationToken = default)
    {
        RecordExecutedWriteCommand(command, eventData.CommandId);
        return base.ScalarExecutedAsync(command, eventData, result, cancellationToken);
    }

    /// <inheritdoc />
    public override void CommandFailed(DbCommand command, CommandErrorEventData eventData)
    {
        RecordEfCommandError(command, eventData.CommandId);
        MarkEfCommandCompleted(command);
        base.CommandFailed(command, eventData);
    }

    /// <inheritdoc />
    public override Task CommandFailedAsync(
        DbCommand command,
        CommandErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        RecordEfCommandError(command, eventData.CommandId);
        MarkEfCommandCompleted(command);
        return base.CommandFailedAsync(command, eventData, cancellationToken);
    }

    /// <inheritdoc />
    public override InterceptionResult DataReaderDisposing(
        DbCommand command,
        DataReaderDisposingEventData eventData,
        InterceptionResult result)
    {
        RecordEfDataReaderDisposing(command, eventData.CommandId, eventData.ReadCount, eventData.DataReader);
        return base.DataReaderDisposing(command, eventData, result);
    }

    /// <inheritdoc />
    public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData eventData)
    {
        RecordEfTransactionCommitted(transaction, eventData.Context);
    }

    /// <inheritdoc />
    public Task TransactionCommittedAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        RecordEfTransactionCommitted(transaction, eventData.Context);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData eventData)
    {
        RecordEfTransactionRolledBack(transaction, eventData.Context, onlyIfUncommitted: false);
    }

    /// <inheritdoc />
    public Task TransactionRolledBackAsync(
        DbTransaction transaction,
        TransactionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        RecordEfTransactionRolledBack(transaction, eventData.Context, onlyIfUncommitted: false);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Inspects a <see cref="DbCommand"/> pre-execution for raw canary taint in <see cref="DbCommand.CommandText"/>
    /// versus safe <see cref="DbParameter"/> binding, deduplicating by <paramref name="commandId"/>.
    /// Mutating write commands are recorded post-execution via <see cref="RecordExecutedWriteCommand"/> so failed SQL writes are not counted.
    /// </summary>
    /// <param name="command">The ADO.NET command being executed.</param>
    /// <param name="commandId">Optional EF Core command execution correlation ID.</param>
    /// <param name="dbContext">Optional EF Core <see cref="DbContext"/> executing the command.</param>
    /// <param name="commandSource">EF Core <see cref="CommandSource"/> identifying whether this command originated from <c>SaveChanges</c>.</param>
    internal void InspectCommand(
        DbCommand? command,
        Guid commandId,
        DbContext? dbContext = null,
        CommandSource commandSource = CommandSource.Unknown)
    {
        if (command is null)
        {
            return;
        }

        if (commandId != Guid.Empty && !_seenTaintCommandIds.TryAdd(commandId, 0))
        {
            return;
        }

        if (_seenTaintCommandIds.Count > 8192)
        {
            _seenTaintCommandIds.Clear();
        }

        string sql = command.CommandText ?? string.Empty;
        if (string.IsNullOrWhiteSpace(sql))
        {
            return;
        }

        EfCommandTrackingState state = _efCommandStates.GetOrCreateValue(command);
        state.CommandText = sql;
        state.ObservedTimestamp = Stopwatch.GetTimestamp();
        state.IsInFlight = true;

        TrackSqlStatementsBeforeExecution(command, commandId, dbContext, commandSource == CommandSource.SaveChanges, sql);
        InspectSqlCore(sql);
    }

    private void TrackSqlStatementsBeforeExecution(
        DbCommand command,
        Guid commandOrOpId,
        DbContext? dbContext,
        bool isFromSaveChanges,
        string sql)
    {
        if (ScopedEfSqlAuditListener.IsSuppressed)
        {
            return;
        }

        IReadOnlyList<SqlStatementSqlParser.ParsedBatchStatement> parsed = SqlStatementSqlParser.ParseBatchStatements(sql);
        if (parsed.Count == 0)
        {
            return;
        }

        SecurityProbeCaptureScope? scope = _captureContext?.ResolveScopeForSqlCommand();
        string? dbKey = ComputeConnectionDatabaseIsolationKey(command.Connection, _logger);
        DateTimeOffset observedAtUtc = DateTimeOffset.UtcNow;

        List<int> scopeIndices = [];
        List<int> globalIndices = [];
        lock (_statementTrackingSync)
        {
            foreach (SqlStatementSqlParser.ParsedBatchStatement p in parsed)
            {
                SqlStatementEvidenceRecord rec = SqlStatementSqlParser.BuildStatementRecord(
                    p,
                    command,
                    observedAtUtc,
                    databaseIsolationKey: dbKey,
                    rowsReturned: null,
                    rowsAffected: null,
                    filterParamsByStatement: parsed.Count > 1);
                globalIndices.Add(_globalSqlStatements.Count);
                _globalSqlStatements.Add(rec);
                if (scope is not null)
                {
                    scopeIndices.Add(scope.AddSqlStatementRecord(rec));
                }
            }

            if (_trackedStatementCommands.Count > 1024)
            {
                _trackedStatementCommands.RemoveRange(0, _trackedStatementCommands.Count - 512);
            }

            _trackedStatementCommands.Add(new TrackedLocalStatementCommand(
                commandOrOpId,
                new WeakReference<DbCommand>(command),
                dbContext is not null ? new WeakReference<DbContext>(dbContext) : null,
                isFromSaveChanges,
                scope,
                scopeIndices,
                globalIndices,
                parsed));

            DbTransaction? tx = command.Transaction;
            if (tx is not null)
            {
                List<(SecurityProbeCaptureScope? Scope, int ScopeIndex, int GlobalIndex)> dmlRefs = [];
                for (int i = 0; i < parsed.Count; i++)
                {
                    if (SqlStatementSqlParser.IsWriteOperation(parsed[i].Operation))
                    {
                        int sIdx = scope is not null && i < scopeIndices.Count ? scopeIndices[i] : -1;
                        int gIdx = i < globalIndices.Count ? globalIndices[i] : -1;
                        dmlRefs.Add((scope, sIdx, gIdx));
                    }
                }

                if (dmlRefs.Count > 0)
                {
                    TrackedLocalTransaction? txEntry = FindTrackedLocalTransaction(tx);
                    if (txEntry is null)
                    {
                        txEntry = new TrackedLocalTransaction(
                            new WeakReference<DbTransaction>(tx),
                            dbContext is not null ? new WeakReference<DbContext>(dbContext) : null);
                        _trackedTransactions.Add(txEntry);
                    }

                    txEntry.DmlRefs.AddRange(dmlRefs);
                }
            }
        }
    }

    private void UpdateTrackedStatement(
        TrackedLocalStatementCommand entry,
        int statementPosition,
        Func<SqlStatementEvidenceRecord, SqlStatementEvidenceRecord> updater)
    {
        if (entry.Scope is not null && statementPosition >= 0 && statementPosition < entry.ScopeIndices.Count)
        {
            entry.Scope.UpdateSqlStatementRecord(entry.ScopeIndices[statementPosition], updater);
        }

        if (statementPosition >= 0 && statementPosition < entry.GlobalIndices.Count)
        {
            int gIdx = entry.GlobalIndices[statementPosition];
            if (gIdx >= 0 && gIdx < _globalSqlStatements.Count)
            {
                _globalSqlStatements[gIdx] = updater(_globalSqlStatements[gIdx]);
            }
        }
    }

    private SqlStatementEvidenceRecord? GetTrackedStatement(TrackedLocalStatementCommand entry, int statementPosition)
    {
        if (entry.Scope is not null && statementPosition >= 0 && statementPosition < entry.ScopeIndices.Count)
        {
            return entry.Scope.GetSqlStatementRecord(entry.ScopeIndices[statementPosition]);
        }

        if (statementPosition >= 0 && statementPosition < entry.GlobalIndices.Count)
        {
            int gIdx = entry.GlobalIndices[statementPosition];
            if (gIdx >= 0 && gIdx < _globalSqlStatements.Count)
            {
                return _globalSqlStatements[gIdx];
            }
        }

        return null;
    }

    internal void RecordEfNonQueryExecuted(DbCommand? command, Guid commandId, int nonQueryRows)
    {
        if (command is null)
        {
            return;
        }

        lock (_statementTrackingSync)
        {
            TrackedLocalStatementCommand? entry = FindTrackedStatementCommand(commandId, command);
            if (entry is null)
            {
                return;
            }

            List<int> dmlPositions = GetDmlPositions(entry);
            if (dmlPositions.Count == 1)
            {
                UpdateTrackedStatement(entry, dmlPositions[0], s => s with { RowsAffected = nonQueryRows });
            }
            else if (dmlPositions.Count > 1 && nonQueryRows == 0)
            {
                foreach (int pos in dmlPositions)
                {
                    UpdateTrackedStatement(entry, pos, static s => s with { RowsAffected = 0 });
                }
            }

            if (dmlPositions.Count <= 1)
            {
                _trackedStatementCommands.Remove(entry);
            }
        }
    }

    internal void RecordEfReaderExecuted(DbCommand? command, Guid commandId, DbDataReader? reader)
    {
        if (command is null || reader is null)
        {
            return;
        }

        bool hasRows = false;
        int recordsAffected = -1;
        try
        {
            hasRows = reader.HasRows;
            recordsAffected = reader.RecordsAffected;
        }
        catch (Exception ex)
        {
            _logger?.Debug("[DbCommandTaintInterceptor] Could not inspect DbDataReader metadata at ReaderExecuted: {Message}", ex.Message);
        }

        lock (_statementTrackingSync)
        {
            TrackedLocalStatementCommand? entry = FindTrackedStatementCommand(commandId, command);
            if (entry is null)
            {
                return;
            }

            entry.HasRows = hasRows;
            if (recordsAffected >= 0)
            {
                entry.ReaderRecordsAffected = recordsAffected;
            }

            if (entry.ParsedStatements.Count == 1)
            {
                SqlStatementSqlParser.ParsedBatchStatement parsed = entry.ParsedStatements[0];
                if (string.Equals(parsed.Operation, "SELECT", StringComparison.OrdinalIgnoreCase))
                {
                    if (!parsed.IsScalarAggregateQuery)
                    {
                        UpdateTrackedStatement(entry, 0, s => s with { RowsReturned = hasRows ? 1 : 0 });
                    }
                }
                else if (SqlStatementSqlParser.IsWriteOperation(parsed.Operation))
                {
                    if (recordsAffected >= 0)
                    {
                        UpdateTrackedStatement(entry, 0, s => s with { RowsAffected = recordsAffected });
                    }
                    else if (parsed.HasReturningOrOutput && !parsed.HasRowCountEpilogue)
                    {
                        UpdateTrackedStatement(entry, 0, s => s with { RowsAffected = hasRows ? 1 : 0 });
                    }
                }
            }
            else if (recordsAffected == 0)
            {
                foreach (int pos in GetDmlPositions(entry))
                {
                    UpdateTrackedStatement(entry, pos, static s => s with { RowsAffected = 0 });
                }
            }
        }
    }

    internal void RecordEfDataReaderDisposing(DbCommand? command, Guid commandId, int readCount, DbDataReader? reader)
    {
        if (command is null)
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
                _logger?.Debug("[DbCommandTaintInterceptor] Could not read DbDataReader.RecordsAffected at DataReaderDisposing: {Message}", ex.Message);
            }
        }

        lock (_statementTrackingSync)
        {
            TrackedLocalStatementCommand? entry = FindTrackedStatementCommand(commandId, command);
            if (entry is null)
            {
                return;
            }

            if (recordsAffected >= 0)
            {
                entry.ReaderRecordsAffected = recordsAffected;
            }

            if (entry.ParsedStatements.Count == 1)
            {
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
                        UpdateTrackedStatement(entry, 0, s => s with { RowsReturned = effectiveRows });
                    }

                    _trackedStatementCommands.Remove(entry);
                    return;
                }

                if (SqlStatementSqlParser.IsWriteOperation(parsed.Operation))
                {
                    if (entry.ReaderRecordsAffected is >= 0)
                    {
                        int affected = entry.ReaderRecordsAffected.Value;
                        UpdateTrackedStatement(entry, 0, s => s with { RowsAffected = affected });
                        _trackedStatementCommands.Remove(entry);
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
                        UpdateTrackedStatement(entry, 0, s => s with { RowsAffected = effectiveRows });
                        _trackedStatementCommands.Remove(entry);
                        return;
                    }

                    return;
                }
            }
            else if (entry.ReaderRecordsAffected == 0)
            {
                foreach (int pos in GetDmlPositions(entry))
                {
                    UpdateTrackedStatement(entry, pos, static s => s with { RowsAffected = 0 });
                }

                _trackedStatementCommands.Remove(entry);
            }
        }
    }

    internal void RecordEfCommandError(DbCommand? command, Guid commandId)
    {
        if (command is null)
        {
            return;
        }

        lock (_statementTrackingSync)
        {
            TrackedLocalStatementCommand? entry = FindTrackedStatementCommand(commandId, command);
            if (entry is null)
            {
                return;
            }

            for (int pos = 0; pos < entry.ParsedStatements.Count; pos++)
            {
                UpdateTrackedStatement(entry, pos, static s => s with { RowsAffected = 0, RowsReturned = 0 });
            }

            _trackedStatementCommands.Remove(entry);
        }
    }

    internal void RecordEfSaveChangesStarting(DbContext? context)
    {
        if (context is null)
        {
            return;
        }

        try
        {
            Dictionary<(string Table, string Op), int> counts = [];
            foreach (Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry in context.ChangeTracker.Entries())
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

                string table = SqlStatementSqlParser.NormalizeTableName(entry.Metadata.GetTableName());
                if (string.IsNullOrWhiteSpace(table))
                {
                    continue;
                }

                (string, string) key = (table.ToUpperInvariant(), op);
                counts[key] = counts.TryGetValue(key, out int existing) ? existing + 1 : 1;
            }

            lock (_statementTrackingSync)
            {
                for (int i = _pendingSaveChanges.Count - 1; i >= 0; i--)
                {
                    if (!_pendingSaveChanges[i].ContextRef.TryGetTarget(out DbContext? existing) || ReferenceEquals(existing, context))
                    {
                        _pendingSaveChanges.RemoveAt(i);
                    }
                }

                _pendingSaveChanges.Add(new PendingLocalSaveChanges(new WeakReference<DbContext>(context), counts));
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug("[DbCommandTaintInterceptor] Could not inspect SaveChangesStarting ChangeTracker: {Message}", ex.Message);
        }
    }

    internal void RecordEfSaveChangesCompleted(DbContext? context, int entitiesSavedCount)
    {
        if (context is null)
        {
            return;
        }

        lock (_statementTrackingSync)
        {
            _ = PopPendingSaveChanges(context);
            List<TrackedLocalStatementCommand> pendingCmds = FindTrackedCommandsForContext(context);

            // Aspect 1 (Defect 7): Only commands with CommandSource.SaveChanges belong to SaveChanges.
            // In a multi-statement EF SaveChanges batch, EF Core verifies affected rows of every UPDATE/DELETE
            // it generates and throws DbUpdateConcurrencyException if count != 1; thus any UPDATE/DELETE whose
            // WHERE holds the full primary key from context.Model affected exactly 1 row (zeroed later on rollback).
            List<(TrackedLocalStatementCommand Entry, int Pos)> allDmlInSaveChanges = [];
            foreach (TrackedLocalStatementCommand cmdEntry in pendingCmds)
            {
                if (!cmdEntry.IsFromSaveChanges)
                {
                    continue;
                }

                foreach (int pos in GetDmlPositions(cmdEntry))
                {
                    allDmlInSaveChanges.Add((cmdEntry, pos));
                }
            }

            if (entitiesSavedCount <= 0)
            {
                foreach ((TrackedLocalStatementCommand entry, int pos) in allDmlInSaveChanges)
                {
                    SqlStatementEvidenceRecord? stmt = GetTrackedStatement(entry, pos);
                    if (stmt is not null && stmt.RowsAffected is null)
                    {
                        UpdateTrackedStatement(entry, pos, static s => s with { RowsAffected = 0 });
                    }
                }
            }
            else if (allDmlInSaveChanges.Count == 1)
            {
                (TrackedLocalStatementCommand entry, int pos) = allDmlInSaveChanges[0];
                SqlStatementEvidenceRecord? stmt = GetTrackedStatement(entry, pos);
                if (stmt is not null && stmt.RowsAffected is null)
                {
                    UpdateTrackedStatement(entry, pos, s => s with { RowsAffected = entitiesSavedCount });
                }
            }
            else if (allDmlInSaveChanges.Count > 1)
            {
                foreach ((TrackedLocalStatementCommand entry, int pos) in allDmlInSaveChanges)
                {
                    SqlStatementEvidenceRecord? stmt = GetTrackedStatement(entry, pos);
                    if (stmt is not null
                        && stmt.RowsAffected is null
                        && SqlStatementSqlParser.StatementWhereHoldsFullPrimaryKey(stmt, context))
                    {
                        UpdateTrackedStatement(entry, pos, static s => s with { RowsAffected = 1 });
                    }
                }
            }

            foreach (TrackedLocalStatementCommand cmdEntry in pendingCmds)
            {
                if (cmdEntry.IsFromSaveChanges)
                {
                    _trackedStatementCommands.Remove(cmdEntry);
                }
            }
        }
    }

    internal void RecordEfSaveChangesFailed(DbContext? context)
    {
        if (context is null)
        {
            return;
        }

        lock (_statementTrackingSync)
        {
            _ = PopPendingSaveChanges(context);
            foreach (TrackedLocalStatementCommand cmdEntry in FindTrackedCommandsForContext(context))
            {
                if (!cmdEntry.IsFromSaveChanges)
                {
                    continue;
                }

                foreach (int pos in GetDmlPositions(cmdEntry))
                {
                    UpdateTrackedStatement(cmdEntry, pos, static s => s with { RowsAffected = 0 });
                }

                _trackedStatementCommands.Remove(cmdEntry);
            }
        }
    }

    internal void RecordEfTransactionCommitted(DbTransaction? transaction, DbContext? context)
    {
        lock (_statementTrackingSync)
        {
            for (int i = _trackedTransactions.Count - 1; i >= 0; i--)
            {
                if (MatchesLocalTransaction(_trackedTransactions[i], transaction, context))
                {
                    _trackedTransactions[i].Committed = true;
                }
            }
        }
    }

    internal void RecordEfTransactionRolledBack(DbTransaction? transaction, DbContext? context, bool onlyIfUncommitted)
    {
        lock (_statementTrackingSync)
        {
            for (int i = _trackedTransactions.Count - 1; i >= 0; i--)
            {
                TrackedLocalTransaction entry = _trackedTransactions[i];
                if (!MatchesLocalTransaction(entry, transaction, context))
                {
                    continue;
                }

                if (!onlyIfUncommitted || !entry.Committed)
                {
                    foreach ((SecurityProbeCaptureScope? scope, int scopeIndex, int globalIndex) in entry.DmlRefs)
                    {
                        if (scope is not null && scopeIndex >= 0)
                        {
                            scope.UpdateSqlStatementRecord(scopeIndex, static s => s with { RowsAffected = 0 });
                        }

                        if (globalIndex >= 0 && globalIndex < _globalSqlStatements.Count)
                        {
                            _globalSqlStatements[globalIndex] = _globalSqlStatements[globalIndex] with { RowsAffected = 0 };
                        }
                    }
                }

                _trackedTransactions.RemoveAt(i);
            }
        }
    }

    private TrackedLocalTransaction? FindTrackedLocalTransaction(DbTransaction tx)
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

    private static bool MatchesLocalTransaction(TrackedLocalTransaction entry, DbTransaction? tx, DbContext? context)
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

    private TrackedLocalStatementCommand? FindTrackedStatementCommand(Guid commandId, DbCommand command)
    {
        for (int i = _trackedStatementCommands.Count - 1; i >= 0; i--)
        {
            TrackedLocalStatementCommand candidate = _trackedStatementCommands[i];
            if (commandId != Guid.Empty && candidate.CommandId == commandId)
            {
                return candidate;
            }

            if (candidate.CommandRef.TryGetTarget(out DbCommand? target) && ReferenceEquals(target, command))
            {
                return candidate;
            }
        }

        return null;
    }

    private List<TrackedLocalStatementCommand> FindTrackedCommandsForContext(DbContext context)
    {
        List<TrackedLocalStatementCommand> matched = [];
        foreach (TrackedLocalStatementCommand candidate in _trackedStatementCommands)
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

    private PendingLocalSaveChanges? PopPendingSaveChanges(DbContext context)
    {
        for (int i = _pendingSaveChanges.Count - 1; i >= 0; i--)
        {
            if (_pendingSaveChanges[i].ContextRef.TryGetTarget(out DbContext? target) && ReferenceEquals(target, context))
            {
                PendingLocalSaveChanges entry = _pendingSaveChanges[i];
                _pendingSaveChanges.RemoveAt(i);
                return entry;
            }
        }

        return null;
    }

    private static List<int> GetDmlPositions(TrackedLocalStatementCommand entry)
    {
        List<int> positions = [];
        for (int i = 0; i < entry.ParsedStatements.Count; i++)
        {
            if (SqlStatementSqlParser.IsWriteOperation(entry.ParsedStatements[i].Operation))
            {
                positions.Add(i);
            }
        }

        return positions;
    }

    private sealed class TrackedLocalStatementCommand(
        Guid commandId,
        WeakReference<DbCommand> commandRef,
        WeakReference<DbContext>? contextRef,
        bool isFromSaveChanges,
        SecurityProbeCaptureScope? scope,
        List<int> scopeIndices,
        List<int> globalIndices,
        IReadOnlyList<SqlStatementSqlParser.ParsedBatchStatement> parsedStatements)
    {
        public Guid CommandId { get; } = commandId;
        public WeakReference<DbCommand> CommandRef { get; } = commandRef;
        public WeakReference<DbContext>? ContextRef { get; } = contextRef;
        public bool IsFromSaveChanges { get; } = isFromSaveChanges;
        public SecurityProbeCaptureScope? Scope { get; } = scope;
        public List<int> ScopeIndices { get; } = scopeIndices;
        public List<int> GlobalIndices { get; } = globalIndices;
        public IReadOnlyList<SqlStatementSqlParser.ParsedBatchStatement> ParsedStatements { get; } = parsedStatements;
        public bool? HasRows { get; set; }
        public int? ReaderRecordsAffected { get; set; }
    }

    private sealed class TrackedLocalTransaction(
        WeakReference<DbTransaction> transactionRef,
        WeakReference<DbContext>? contextRef)
    {
        public WeakReference<DbTransaction> TransactionRef { get; } = transactionRef;
        public WeakReference<DbContext>? ContextRef { get; } = contextRef;
        public List<(SecurityProbeCaptureScope? Scope, int ScopeIndex, int GlobalIndex)> DmlRefs { get; } = [];
        public bool Committed { get; set; }
    }

    private sealed record PendingLocalSaveChanges(
        WeakReference<DbContext> ContextRef,
        Dictionary<(string Table, string Op), int> TrackedCounts);

    /// <summary>
    /// Marks an EF Core <see cref="DbCommand"/> lifecycle as completed so subsequent raw ADO.NET reuse of the same command instance is not suppressed.
    /// </summary>
    /// <param name="command">The completed EF Core command.</param>
    internal void MarkEfCommandCompleted(DbCommand? command)
    {
        if (command is not null && _efCommandStates.TryGetValue(command, out EfCommandTrackingState? state))
        {
            state.IsInFlight = false;
        }
    }

    /// <summary>
    /// Inspects a direct ADO.NET / Dapper <see cref="DbCommand"/> captured from <c>SqlClientDiagnosticListener</c> before execution,
    /// skipping commands already tracked by EF Core so EF Core over SqlClient is never double-counted.
    /// </summary>
    /// <param name="command">The ADO.NET command being executed.</param>
    /// <param name="operationId">Optional SqlClient diagnostic operation correlation ID.</param>
    internal void InspectAdoNetCommand(DbCommand? command, Guid operationId)
    {
        if (command is null)
        {
            return;
        }

        string sql = command.CommandText ?? string.Empty;
        if (string.IsNullOrWhiteSpace(sql) || IsTrackedByEfCore(command, sql))
        {
            return;
        }

        if (operationId != Guid.Empty && !_seenAdoNetBeforeOperationIds.TryAdd(operationId, 0))
        {
            return;
        }

        if (_seenAdoNetBeforeOperationIds.Count > 8192)
        {
            _seenAdoNetBeforeOperationIds.Clear();
        }

        TrackSqlStatementsBeforeExecution(command, operationId, dbContext: null, isFromSaveChanges: false, sql);
        InspectSqlCore(sql);
    }

    /// <summary>
    /// Records a direct ADO.NET / Dapper mutating SQL command captured from <c>SqlClientDiagnosticListener</c> after successful execution,
    /// skipping commands already tracked by EF Core so EF Core writes are never double-counted.
    /// </summary>
    /// <param name="command">The executed ADO.NET command.</param>
    /// <param name="operationId">Optional SqlClient diagnostic operation correlation ID.</param>
    /// <param name="rowsAffected">Optional number of rows affected reported by the driver.</param>
    internal void RecordExecutedAdoNetWriteCommand(DbCommand? command, Guid operationId, int? rowsAffected = null)
    {
        if (command is null)
        {
            return;
        }

        string sql = command.CommandText ?? string.Empty;
        if (string.IsNullOrWhiteSpace(sql) || IsTrackedByEfCore(command, sql))
        {
            return;
        }

        if (operationId != Guid.Empty && !_seenAdoNetAfterOperationIds.TryAdd(operationId, 0))
        {
            return;
        }

        if (_seenAdoNetAfterOperationIds.Count > 8192)
        {
            _seenAdoNetAfterOperationIds.Clear();
        }

        if (rowsAffected.HasValue)
        {
            RecordEfNonQueryExecuted(command, operationId, rowsAffected.Value);
        }

        if (!ClassifyWriteSql(sql))
        {
            return;
        }

        SecurityProbeCaptureScope? scope = _captureContext?.ResolveScopeForSqlCommand();
        if (scope is not null)
        {
            string? dbKey = ComputeConnectionDatabaseIsolationKey(command.Connection, _logger);
            IReadOnlyList<string> paramValues = ExtractSanitizedWriteParameterValues(command);
            scope.RecordSqlCommand(
                sql,
                isWriteCommand: true,
                rowsAffected: rowsAffected,
                databaseIsolationKey: dbKey,
                parameterValues: paramValues,
                recordSyntheticStatements: false);
        }
        else
        {
            _captureContext?.RecordGlobalSqlObservation();
        }
    }

    private static IReadOnlyList<string> ExtractSanitizedWriteParameterValues(DbCommand command)
    {
        if (command.Parameters is null || command.Parameters.Count == 0)
        {
            return Array.Empty<string>();
        }

        List<string> values = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        const int maxCaptured = 32;

        for (int i = 0; i < command.Parameters.Count && values.Count < maxCaptured; i++)
        {
            DbParameter? param = command.Parameters[i];
            if (param is null || param.Value is null || param.Value == DBNull.Value)
            {
                continue;
            }

            string paramName = param.ParameterName ?? string.Empty;
            bool isSensitiveName =
                paramName.Contains("password", StringComparison.OrdinalIgnoreCase)
                || paramName.Contains("secret", StringComparison.OrdinalIgnoreCase)
                || paramName.Contains("token", StringComparison.OrdinalIgnoreCase)
                || paramName.Contains("hash", StringComparison.OrdinalIgnoreCase);

            string? formatted = param.Value switch
            {
                Guid g => g.ToString("D"),
                int v => v.ToString(CultureInfo.InvariantCulture),
                long v => v.ToString(CultureInfo.InvariantCulture),
                short v => v.ToString(CultureInfo.InvariantCulture),
                string s when !isSensitiveName && s.Length is > 0 and <= 128 => s.Trim(),
                _ => null
            };

            if (!string.IsNullOrWhiteSpace(formatted) && seen.Add(formatted))
            {
                values.Add(formatted);
            }
        }

        return values.Count > 0 ? values : Array.Empty<string>();
    }

    /// <summary>
    /// Marks a failed ADO.NET / Dapper diagnostic operation so no write mutation is recorded for it.
    /// </summary>
    /// <param name="operationId">Optional SqlClient diagnostic operation correlation ID.</param>
    internal void HandleAdoNetCommandError(Guid operationId)
    {
        if (operationId != Guid.Empty)
        {
            _seenAdoNetAfterOperationIds.TryAdd(operationId, 0);
        }
    }

    /// <summary>
    /// Records a mutating SQL command in the active <see cref="SecurityProbeCaptureScope"/> only after the database command
    /// completed execution without throwing, deduplicating by <paramref name="commandId"/>.
    /// </summary>
    /// <param name="command">The executed ADO.NET command.</param>
    /// <param name="commandId">Optional EF Core command execution correlation ID.</param>
    /// <param name="rowsAffected">Optional number of rows affected reported by the database driver.</param>
    internal void RecordExecutedWriteCommand(DbCommand? command, Guid commandId, int? rowsAffected = null)
    {
        if (command is null)
        {
            return;
        }

        MarkEfCommandCompleted(command);

        if (commandId != Guid.Empty && !_seenExecutedWriteCommandIds.TryAdd(commandId, 0))
        {
            return;
        }

        if (_seenExecutedWriteCommandIds.Count > 8192)
        {
            _seenExecutedWriteCommandIds.Clear();
        }

        string sql = command.CommandText ?? string.Empty;
        if (string.IsNullOrWhiteSpace(sql) || !ClassifyWriteSql(sql))
        {
            return;
        }

        SecurityProbeCaptureScope? scope = _captureContext?.ResolveScopeForSqlCommand();
        if (scope is not null)
        {
            string? dbKey = ComputeConnectionDatabaseIsolationKey(command.Connection, _logger);
            IReadOnlyList<string> paramValues = ExtractSanitizedWriteParameterValues(command);
            scope.RecordSqlCommand(
                sql,
                isWriteCommand: true,
                rowsAffected: rowsAffected,
                databaseIsolationKey: dbKey,
                parameterValues: paramValues,
                recordSyntheticStatements: false);
        }
        else
        {
            _captureContext?.RecordGlobalSqlObservation();
        }
    }

    /// <summary>
    /// Derives a normalized physical database isolation key from an ADO.NET <see cref="DbConnection"/>
    /// so database-per-tenant architectures can distinguish writes targeting Tenant A vs Tenant B
    /// even when the SQL command text contains no tenant identifier column (Wave 35 Y1).
    /// </summary>
    internal static string? ComputeConnectionDatabaseIsolationKey(DbConnection? connection, ILogger? logger = null)
    {
        if (connection is null)
        {
            return null;
        }

        try
        {
            string dataSource = connection.DataSource ?? string.Empty;
            string database = connection.Database ?? string.Empty;
            string connStr = connection.ConnectionString ?? string.Empty;

            bool connLooksInMemory =
                string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase)
                || connStr.Contains(":memory:", StringComparison.OrdinalIgnoreCase)
                || connStr.Contains("Mode=Memory", StringComparison.OrdinalIgnoreCase);

            bool isPrivateInMemory =
                connLooksInMemory
                && (string.IsNullOrWhiteSpace(database)
                    || string.Equals(database, "main", StringComparison.OrdinalIgnoreCase))
                && !connStr.Contains("Cache=Shared", StringComparison.OrdinalIgnoreCase);

            if (isPrivateInMemory)
            {
                return $"inmemory:{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(connection)}";
            }

            if (!string.IsNullOrWhiteSpace(dataSource))
            {
                return $"{dataSource}|{database}";
            }

            if (!string.IsNullOrWhiteSpace(database))
            {
                return $"|{database}";
            }

            if (string.IsNullOrWhiteSpace(connStr))
            {
                return null;
            }

            // V5: Never emit raw connection strings (which may include passwords) into security evidence; hash instead.
            byte[] connHash = SHA256.HashData(Encoding.UTF8.GetBytes(connStr));
            return $"connsha256:{Convert.ToHexString(connHash)[..16]}";
        }
        catch (Exception ex)
        {
            // Some mock or disposed DbConnection implementations throw on DataSource/Database access;
            // log at debug level and treat the physical DB key as unavailable.
            logger?.Debug(
                "[DbCommandTaintInterceptor] Failed reading connection database isolation key from '{ConnectionType}': {Message}",
                connection.GetType().FullName,
                ex.Message);
            return null;
        }
    }

    private void InspectSqlCore(string sql)
    {
        if (ScopedEfSqlAuditListener.IsSuppressed)
        {
            return;
        }

        bool isWrite = ClassifyWriteSql(sql);
        SecurityProbeCaptureScope? scope = _captureContext?.ResolveScopeForSqlCommand();
        if (!isWrite)
        {
            if (scope is not null)
            {
                scope.RecordSqlCommand(sql, isWriteCommand: false);
            }
            else
            {
                _captureContext?.RecordGlobalSqlObservation();
            }
        }
        else
        {
            _captureContext?.RecordGlobalSqlObservation();
        }

        // Parameterized SQL places __MUONROI_TAINT_* inside DbParameter.Value while keeping CommandText parameterized (@p0, $1, ?).
        // If CommandText itself contains __MUONROI_TAINT_, untrusted input reached the SQL command string unparameterized.
        bool containsRawTaint = sql.Contains(TaintPrefix, StringComparison.OrdinalIgnoreCase);

        SqlCommandObservation observation = new(
            CommandText: sql,
            IsWriteCommand: isWrite,
            ContainsRawTaint: containsRawTaint,
            EndpointId: scope?.Endpoint.EndpointId,
            ObservedAtUtc: DateTimeOffset.UtcNow);
        _observations.Enqueue(observation);

        if (!containsRawTaint)
        {
            return;
        }

        string extractedCanary = ExtractCanaryToken(sql);
        PlantedTaintMarker? plantedMarker = null;
        _markerRegistry?.TryResolveMarkerInText(sql, out plantedMarker);

        string resolvedEndpointId = plantedMarker?.EndpointId
            ?? scope?.Endpoint.EndpointId
            ?? "db-command-sink";
        string? resolvedLocationType = plantedMarker?.ControllerTypeName
            ?? scope?.Endpoint.Transport.ControllerTypeName;
        string? resolvedLocationMember = plantedMarker?.ActionMethodName
            ?? scope?.Endpoint.Transport.ActionMethodName;

        string markerEvidenceSuffix = plantedMarker is not null
            ? $"; OriginEndpointId={plantedMarker.EndpointId}; OriginField={plantedMarker.FieldPath}; ProbeId={plantedMarker.ProbeId}{(plantedMarker.SubtypeName is not null ? $"; OriginSubtype={plantedMarker.SubtypeName}" : string.Empty)}; DelayedSink={(scope is null || !string.Equals(scope.Endpoint.EndpointId, plantedMarker.EndpointId, StringComparison.OrdinalIgnoreCase))}"
            : string.Empty;

        MSecurityFinding finding = new()
        {
            RuleId = MSecurityRuleIds.MSEC105,
            Severity = MSecuritySeverity.Critical,
            OwaspApiCategory = "API8:2023",
            OwaspTop10Category = "A05:2025",
            CweId = "CWE-89",
            EndpointId = resolvedEndpointId,
            LocationType = resolvedLocationType,
            LocationMember = resolvedLocationMember,
            Message = $"Unparameterized SQL sink detected: canary token '{extractedCanary}' was concatenated directly into SQL CommandText instead of a DbParameter.",
            Evidence = $"SQL CommandText: {sql}{markerEvidenceSuffix}",
            IsRuntimeFinding = true
        };

        _findings.Enqueue(finding);
        scope?.RecordFinding(finding);
    }

    private bool IsTrackedByEfCore(DbCommand command, string sql)
    {
        if (!_efCommandStates.TryGetValue(command, out EfCommandTrackingState? state))
        {
            return false;
        }

        if (!state.IsInFlight || !string.Equals(state.CommandText, sql, StringComparison.Ordinal))
        {
            return false;
        }

        long elapsedTicks = Stopwatch.GetTimestamp() - state.ObservedTimestamp;
        if (elapsedTicks > EfInFlightStaleTicks)
        {
            state.IsInFlight = false;
            return false;
        }

        return true;
    }

    internal static bool ClassifyWriteSql(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return false;
        }

        ReadOnlySpan<char> span = sql.AsSpan();
        while (true)
        {
            span = SkipLeadingCommentsAndSetStatements(span);
            if (span.IsEmpty)
            {
                return false;
            }

            if (StartsWithSqlKeyword(span, "INSERT")
                || StartsWithSqlKeyword(span, "UPDATE")
                || StartsWithSqlKeyword(span, "DELETE")
                || StartsWithSqlKeyword(span, "MERGE")
                || StartsWithSqlKeyword(span, "REPLACE"))
            {
                if (!IsTempOrTableVariableMutation(span))
                {
                    return true;
                }
            }

            int semicolon = span.IndexOf(';');
            if (semicolon < 0)
            {
                return false;
            }

            span = span[(semicolon + 1)..];
        }
    }

    private static bool IsTempOrTableVariableMutation(ReadOnlySpan<char> statement)
    {
        // Advance past the leading DML keyword (INSERT/UPDATE/DELETE/MERGE/REPLACE)
        int i = 0;
        while (i < statement.Length && char.IsLetter(statement[i]))
        {
            i++;
        }

        ReadOnlySpan<char> rest = SkipLeadingComments(statement[i..]);

        // Skip optional TOP (...) clause (T-SQL: INSERT TOP (10) INTO @Selected ...)
        if (StartsWithSqlKeyword(rest, "TOP"))
        {
            rest = SkipLeadingComments(rest[3..]);
            if (!rest.IsEmpty && rest[0] == '(')
            {
                int closeParen = rest.IndexOf(')');
                if (closeParen >= 0)
                {
                    rest = SkipLeadingComments(rest[(closeParen + 1)..]);
                }
            }
            else
            {
                int j = 0;
                while (j < rest.Length && !char.IsWhiteSpace(rest[j]))
                {
                    j++;
                }

                rest = SkipLeadingComments(rest[j..]);
            }
        }

        // Skip optional INTO or FROM keyword
        if (StartsWithSqlKeyword(rest, "INTO"))
        {
            rest = SkipLeadingComments(rest[4..]);
        }
        else if (StartsWithSqlKeyword(rest, "FROM"))
        {
            rest = SkipLeadingComments(rest[4..]);
        }

        if (rest.IsEmpty)
        {
            return false;
        }

        char first = rest[0];
        if (first is '[' or '"' or '`')
        {
            return rest.Length > 1 && rest[1] is '@' or '#';
        }

        return first is '@' or '#';
    }

    private static ReadOnlySpan<char> SkipLeadingComments(ReadOnlySpan<char> span)
    {
        while (true)
        {
            span = span.TrimStart();
            if (span.StartsWith("--", StringComparison.Ordinal))
            {
                int newline = span.IndexOf('\n');
                if (newline < 0)
                {
                    return ReadOnlySpan<char>.Empty;
                }

                span = span[(newline + 1)..];
                continue;
            }

            if (span.StartsWith("/*", StringComparison.Ordinal))
            {
                int endComment = span.IndexOf("*/", StringComparison.Ordinal);
                if (endComment < 0)
                {
                    return ReadOnlySpan<char>.Empty;
                }

                span = span[(endComment + 2)..];
                continue;
            }

            return span;
        }
    }

    private static ReadOnlySpan<char> SkipLeadingCommentsAndSetStatements(ReadOnlySpan<char> span)
    {
        while (true)
        {
            span = span.TrimStart();
            if (span.StartsWith("--", StringComparison.Ordinal))
            {
                int newline = span.IndexOf('\n');
                if (newline < 0)
                {
                    return ReadOnlySpan<char>.Empty;
                }

                span = span[(newline + 1)..];
                continue;
            }

            if (span.StartsWith("/*", StringComparison.Ordinal))
            {
                int endComment = span.IndexOf("*/", StringComparison.Ordinal);
                if (endComment < 0)
                {
                    return ReadOnlySpan<char>.Empty;
                }

                span = span[(endComment + 2)..];
                continue;
            }

            if (StartsWithSqlKeyword(span, "SET") || StartsWithSqlKeyword(span, "DECLARE"))
            {
                int semicolon = span.IndexOf(';');
                if (semicolon < 0)
                {
                    return span;
                }

                span = span[(semicolon + 1)..];
                continue;
            }

            return span;
        }
    }

    private static bool StartsWithSqlKeyword(ReadOnlySpan<char> span, string keyword)
    {
        if (!span.StartsWith(keyword, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return span.Length > keyword.Length && (char.IsWhiteSpace(span[keyword.Length]) || span[keyword.Length] == '(');
    }

    private sealed class EfCommandTrackingState
    {
        public string? CommandText;
        public long ObservedTimestamp;
        public bool IsInFlight;
    }

    private static string ExtractCanaryToken(string text)
    {
        int start = text.IndexOf(TaintPrefix, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return TaintPrefix;
        }

        int suffixStart = start + TaintPrefix.Length;
        int end = text.IndexOf("__", suffixStart, StringComparison.Ordinal);
        if (end <= start)
        {
            return text[start..Math.Min(text.Length, start + 48)];
        }

        int probeEnd = end + 2;
        if (probeEnd < text.Length && text[probeEnd] == 'p')
        {
            int nextEnd = text.IndexOf("__", probeEnd, StringComparison.Ordinal);
            if (nextEnd > probeEnd && nextEnd - probeEnd <= 16)
            {
                return text[start..(nextEnd + 2)];
            }
        }

        return text[start..probeEnd];
    }
}

/// <summary>
/// Diagnostic listener bridge that forwards both EF Core (<c>Microsoft.EntityFrameworkCore</c>) and raw ADO.NET / Dapper
/// (<c>SqlClientDiagnosticListener</c>) SQL command events to <see cref="DbCommandTaintInterceptor"/>
/// even when a <see cref="DbContext"/> was registered after <c>AddMuonroiSecurityTestingEnterprise</c> or queries bypass EF Core entirely.
/// </summary>
internal sealed class EfDiagnosticTaintBridge : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private const string SqlClientDiagnosticListenerName = "SqlClientDiagnosticListener";
    private static readonly ConcurrentDictionary<Type, SqlClientPayloadAccessors> PayloadAccessorsCache = new();

    private readonly DbCommandTaintInterceptor _interceptor;
    private readonly ILogger<EfDiagnosticTaintBridge>? _logger;
    private readonly ConcurrentBag<IDisposable> _subscriptions = [];
    private IDisposable? _rootSubscription;

    public EfDiagnosticTaintBridge(
        DbCommandTaintInterceptor interceptor,
        ILogger<EfDiagnosticTaintBridge>? logger = null)
    {
        _interceptor = SecurityGuard.NotNull(interceptor);
        _logger = logger;
        _rootSubscription = DiagnosticListener.AllListeners.Subscribe(this);
    }

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    public void OnNext(DiagnosticListener value)
    {
        if (string.Equals(value.Name, DbLoggerCategory.Name, StringComparison.Ordinal) ||
            string.Equals(value.Name, SqlClientDiagnosticListenerName, StringComparison.Ordinal))
        {
            _subscriptions.Add(value.Subscribe(this));
        }
    }

    public void OnNext(KeyValuePair<string, object?> value)
    {
        if (!_interceptor.ShouldProcessGlobalDiagnosticEvent)
        {
            return;
        }

        if (value.Value is CommandExecutedEventData executedEventData &&
            value.Key.EndsWith(".CommandExecuted", StringComparison.Ordinal))
        {
            if (executedEventData.Result is int affectedRows)
            {
                _interceptor.RecordEfNonQueryExecuted(executedEventData.Command, executedEventData.CommandId, affectedRows);
                _interceptor.RecordExecutedWriteCommand(executedEventData.Command, executedEventData.CommandId, affectedRows);
            }
            else if (executedEventData.Result is DbDataReader reader)
            {
                _interceptor.RecordEfReaderExecuted(executedEventData.Command, executedEventData.CommandId, reader);
                _interceptor.RecordExecutedWriteCommand(executedEventData.Command, executedEventData.CommandId, rowsAffected: null);
            }
            else
            {
                _interceptor.RecordExecutedWriteCommand(executedEventData.Command, executedEventData.CommandId, rowsAffected: null);
            }

            return;
        }

        if (value.Value is DataReaderDisposingEventData disposingEventData &&
            value.Key.EndsWith(".DataReaderDisposing", StringComparison.Ordinal))
        {
            _interceptor.RecordEfDataReaderDisposing(
                disposingEventData.Command,
                disposingEventData.CommandId,
                disposingEventData.ReadCount,
                disposingEventData.DataReader);
            return;
        }

        if (value.Value is CommandErrorEventData errorEventData &&
            value.Key.EndsWith(".CommandError", StringComparison.Ordinal))
        {
            _interceptor.RecordEfCommandError(errorEventData.Command, errorEventData.CommandId);
            _interceptor.MarkEfCommandCompleted(errorEventData.Command);
            return;
        }

        if (value.Value is CommandEventData commandEventData &&
            value.Key.EndsWith(".CommandExecuting", StringComparison.Ordinal))
        {
            _interceptor.InspectCommand(
                commandEventData.Command,
                commandEventData.CommandId,
                commandEventData.Context,
                commandEventData.CommandSource);
            return;
        }

        if (value.Value is SaveChangesCompletedEventData saveCompleted &&
            value.Key.EndsWith(".SaveChangesCompleted", StringComparison.Ordinal))
        {
            _interceptor.RecordEfSaveChangesCompleted(saveCompleted.Context, saveCompleted.EntitiesSavedCount);
            return;
        }

        if (value.Value is DbContextEventData saveStarting &&
            value.Key.EndsWith(".SaveChangesStarting", StringComparison.Ordinal))
        {
            _interceptor.RecordEfSaveChangesStarting(saveStarting.Context);
            return;
        }

        if (value.Value is DbContextEventData saveFailed &&
            value.Key.EndsWith(".SaveChangesFailed", StringComparison.Ordinal))
        {
            _interceptor.RecordEfSaveChangesFailed(saveFailed.Context);
            return;
        }

        if (value.Value is TransactionEventData txCommitted &&
            value.Key.EndsWith(".TransactionCommitted", StringComparison.Ordinal))
        {
            _interceptor.RecordEfTransactionCommitted(txCommitted.Transaction, txCommitted.Context);
            return;
        }

        if (value.Value is TransactionEventData txRolledBack &&
            value.Key.EndsWith(".TransactionRolledBack", StringComparison.Ordinal))
        {
            _interceptor.RecordEfTransactionRolledBack(txRolledBack.Transaction, txRolledBack.Context, onlyIfUncommitted: false);
            return;
        }

        if (value.Value is TransactionEventData txDisposed &&
            value.Key.EndsWith(".TransactionDisposed", StringComparison.Ordinal))
        {
            _interceptor.RecordEfTransactionRolledBack(txDisposed.Transaction, txDisposed.Context, onlyIfUncommitted: true);
            return;
        }

        if (value.Value is null || string.IsNullOrEmpty(value.Key))
        {
            return;
        }

        if (value.Key.EndsWith(".WriteCommandBefore", StringComparison.Ordinal))
        {
            (DbCommand? cmd, Guid opId, _) = ExtractSqlClientPayload(value.Key, value.Value);
            _interceptor.InspectAdoNetCommand(cmd, opId);
            return;
        }

        if (value.Key.EndsWith(".WriteCommandAfter", StringComparison.Ordinal))
        {
            (DbCommand? cmd, Guid opId, int? rowsAffected) = ExtractSqlClientPayload(value.Key, value.Value);
            _interceptor.RecordExecutedAdoNetWriteCommand(cmd, opId, rowsAffected);
            return;
        }

        if (value.Key.EndsWith(".WriteCommandError", StringComparison.Ordinal))
        {
            (_, Guid opId, _) = ExtractSqlClientPayload(value.Key, value.Value);
            _interceptor.HandleAdoNetCommandError(opId);
        }
    }

    private (DbCommand? Command, Guid OperationId, int? RowsAffected) ExtractSqlClientPayload(
        string eventKey,
        object payload)
    {
        Type payloadType = payload.GetType();
        SqlClientPayloadAccessors accessors = PayloadAccessorsCache.GetOrAdd(payloadType, static t => new SqlClientPayloadAccessors(
            CommandProperty: t.GetProperty("Command", BindingFlags.Public | BindingFlags.Instance),
            OperationIdProperty: t.GetProperty("OperationId", BindingFlags.Public | BindingFlags.Instance),
            RowsAffectedProperty: t.GetProperty("RowsAffected", BindingFlags.Public | BindingFlags.Instance)
                ?? t.GetProperty("RecordsAffected", BindingFlags.Public | BindingFlags.Instance)));

        try
        {
            DbCommand? command = accessors.CommandProperty?.GetValue(payload) as DbCommand;
            Guid operationId = accessors.OperationIdProperty?.GetValue(payload) is Guid parsedId
                ? parsedId
                : Guid.Empty;
            int? rowsAffected = accessors.RowsAffectedProperty?.GetValue(payload) is int affected
                ? affected
                : null;
            return (command, operationId, rowsAffected);
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[EfDiagnosticTaintBridge] Failed to extract SqlClient diagnostic payload for '{EventKey}' ({PayloadType}): {Message}",
                eventKey,
                payloadType.Name,
                ex.Message);
            return (null, Guid.Empty, null);
        }
    }

    public void Dispose()
    {
        _rootSubscription?.Dispose();
        _rootSubscription = null;
        while (_subscriptions.TryTake(out IDisposable? sub))
        {
            sub.Dispose();
        }
    }

    private sealed record SqlClientPayloadAccessors(
        PropertyInfo? CommandProperty,
        PropertyInfo? OperationIdProperty,
        PropertyInfo? RowsAffectedProperty);
}
