using System.Text.RegularExpressions;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Iast;

/// <summary>
/// Reason why a recorded SQL write was classified as passive journaling under the statement-and-model sink rule
/// (Gate item 5: zero built-in table-name lists).
/// </summary>
public enum PassiveWriteReason
{
    /// <summary>Write is substantive (not passive).</summary>
    None = 0,

    /// <summary>Target table of an <c>INSERT</c> is not mapped in any registered EF Core <see cref="DbContext"/> model.</summary>
    NotInModel = 1,

    /// <summary>
    /// Target table of an <c>INSERT</c> is in a <see cref="DbContext"/> model, has no incoming navigation or FK from
    /// any other entity, has no FK to a user or tenant table, and has not been read by any <c>SELECT</c> in this run.
    /// </summary>
    WriteOnlySink = 2,

    /// <summary>Target table matched an explicit user-configured <c>AdditionalPassiveWriteTablePatterns</c> entry.</summary>
    ConfiguredPassivePattern = 3,

    /// <summary>
    /// Pure <c>INSERT</c> whose statement shape (same normalized table and canonical column set) was emitted across
    /// at least 3 distinct endpoints in this run, with at least one request refused before the handler
    /// (HTTP 401, 403, or a routing/auth 404). Middleware writes it regardless of endpoint behavior.
    /// </summary>
    PerRequestPipelineWrite = 4
}

/// <summary>
/// Auditable record of a passive write classification produced by <see cref="SecurityProbeCaptureScope"/>.
/// </summary>
public sealed record PassiveWriteClassificationRecord(
    string CommandText,
    string TableName,
    PassiveWriteReason Reason);

/// <summary>
/// Captures SQL, HTTP SSRF, sensitive leak, message bus, and background job telemetry for a single active runtime security probe.
/// </summary>
public sealed class SecurityProbeCaptureScope : IDisposable
{
    private sealed record CapturedWriteEntry(
        string CommandText,
        int? RowsAffected,
        string? DatabaseIsolationKey,
        IReadOnlyList<(string Operation, string TableName, string StatementSql)> WriteOperations);

    private readonly Action<SecurityProbeCaptureScope> _onDispose;
    private readonly Action? _onSqlObserved;
    private readonly Action<SecurityPersonaKind, string, SecurityProbeCaptureScope>? _onSelectTableObserved;
    private readonly Func<SecurityPersonaKind, string, bool>? _hasObservedSelectByPersona;
    private readonly Action<string, string, bool>? _onInsertShapeObserved;
    private readonly Func<string, bool>? _isPerRequestPipelineWrite;
    private readonly Func<SecurityEntityOwnershipResolver?>? _getOwnershipResolver;
    private readonly ConcurrentQueue<string> _executedSqlCommands = new();
    private readonly ConcurrentQueue<CapturedWriteEntry> _capturedWriteEntries = new();
    private readonly ConcurrentDictionary<string, byte> _scopeSelectedTables = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sqlStatementsSync = new();
    private readonly List<SqlStatementEvidenceRecord> _executedSqlStatements = [];
    private readonly IReadOnlyList<string> _additionalPassiveWriteTablePatterns;
    private readonly IReadOnlyList<string> _substantiveWriteTableNames;
    private readonly ConcurrentQueue<MSecurityFinding> _iastFindings = new();
    private readonly ConcurrentQueue<string> _publishedMessages = new();
    private readonly ConcurrentQueue<string> _scheduledJobs = new();
    private readonly ConcurrentQueue<DownstreamCallTracePoint> _downstreamCalls = new();
    private int _recordedStatusCode = -1;
    private int _hitVirtualHttpDownstream;
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="SecurityProbeCaptureScope"/> class.
    /// </summary>
    /// <param name="probeId">Unique correlation identifier for this probe.</param>
    /// <param name="endpoint">The endpoint under test.</param>
    /// <param name="persona">The security persona executing the probe.</param>
    /// <param name="onDispose">Callback invoked when the scope completes.</param>
    public SecurityProbeCaptureScope(
        string probeId,
        MApiSecurityEndpointNode endpoint,
        SecurityPersonaKind persona,
        Action<SecurityProbeCaptureScope> onDispose)
        : this(probeId, endpoint, persona, onDispose, onSqlObserved: null)
    {
    }

    internal SecurityProbeCaptureScope(
        string probeId,
        MApiSecurityEndpointNode endpoint,
        SecurityPersonaKind persona,
        Action<SecurityProbeCaptureScope> onDispose,
        Action? onSqlObserved,
        IReadOnlyList<string>? additionalPassiveWriteTablePatterns = null,
        IReadOnlyList<string>? substantiveWriteTableNames = null,
        string? correlationId = null,
        string? traceId = null,
        Action<SecurityPersonaKind, string, SecurityProbeCaptureScope>? onSelectTableObserved = null,
        Func<SecurityPersonaKind, string, bool>? hasObservedSelectByPersona = null,
        Action<string, string, bool>? onInsertShapeObserved = null,
        Func<string, bool>? isPerRequestPipelineWrite = null,
        Func<SecurityEntityOwnershipResolver?>? getOwnershipResolver = null)
    {
        ProbeId = SecurityGuard.NotEmpty(probeId);
        Endpoint = SecurityGuard.NotNull(endpoint);
        Persona = persona;
        _onDispose = SecurityGuard.NotNull(onDispose);
        _onSqlObserved = onSqlObserved;
        _onSelectTableObserved = onSelectTableObserved;
        _hasObservedSelectByPersona = hasObservedSelectByPersona;
        _onInsertShapeObserved = onInsertShapeObserved;
        _isPerRequestPipelineWrite = isPerRequestPipelineWrite;
        _getOwnershipResolver = getOwnershipResolver;
        _additionalPassiveWriteTablePatterns = additionalPassiveWriteTablePatterns ?? [];
        _substantiveWriteTableNames = substantiveWriteTableNames ?? [];
        CorrelationId = string.IsNullOrWhiteSpace(correlationId) ? null : correlationId.Trim();
        TraceId = string.IsNullOrWhiteSpace(traceId) ? null : traceId.Trim();
    }

    /// <summary>Gets the HTTP status code recorded for this probe response, or <see langword="null"/> if none was recorded.</summary>
    public int? RecordedStatusCode
    {
        get
        {
            int raw = Volatile.Read(ref _recordedStatusCode);
            return raw >= 0 ? raw : null;
        }
    }

    /// <summary>
    /// Records the HTTP status code returned for this probe so per-request pipeline writes
    /// (<see cref="PassiveWriteReason.PerRequestPipelineWrite"/>) and persona-scoped read-back checks
    /// can observe whether the request succeeded or was refused before the handler.
    /// </summary>
    /// <param name="statusCode">The HTTP status code returned by the host.</param>
    public void RecordResponseStatusCode(int statusCode)
    {
        if (statusCode <= 0)
        {
            return;
        }

        Volatile.Write(ref _recordedStatusCode, statusCode);

        if (_onInsertShapeObserved is null)
        {
            return;
        }

        foreach (CapturedWriteEntry entry in _capturedWriteEntries)
        {
            foreach ((string op, string rawTable, string stmtSql) in entry.WriteOperations)
            {
                if (!string.Equals(op, "INSERT", StringComparison.OrdinalIgnoreCase)
                    || IsExistingRowUpsertSql(stmtSql))
                {
                    continue;
                }

                if (SecurityProbeCaptureContext.TryExtractInsertStatementShape(stmtSql, rawTable, out string shapeKey))
                {
                    bool refusedBeforeHandler = IsRefusedBeforeHandlerForTable(statusCode, rawTable);
                    _onInsertShapeObserved(Endpoint.EndpointId, shapeKey, refusedBeforeHandler);
                }
            }
        }
    }

    private bool IsRefusedBeforeHandlerForTable(int statusCode, string? insertTableName)
    {
        if (statusCode is 401 or 403)
        {
            return true;
        }

        if (statusCode != 404)
        {
            return false;
        }

        // Unauthenticated / invalid-token personas receiving 404 are refused by routing or auth middleware.
        if (Persona is SecurityPersonaKind.Anonymous
            or SecurityPersonaKind.ExpiredToken
            or SecurityPersonaKind.RevokedToken
            or SecurityPersonaKind.TamperedAlgorithm)
        {
            return true;
        }

        // Routing 404 executes zero SELECTs against other domain tables before the middleware INSERT.
        string normInsertTable = SecurityEntityOwnershipResolver.NormalizeIdentifier(insertTableName ?? string.Empty);
        foreach (string selected in _scopeSelectedTables.Keys)
        {
            if (!string.Equals(selected, normInsertTable, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Gets the unique correlation identifier for this probe execution.</summary>
    public string ProbeId { get; }

    /// <summary>Gets the HTTP correlation ID (<c>X-Correlation-Id</c>) associated with this probe, if any.</summary>
    public string? CorrelationId { get; }

    /// <summary>Gets the W3C trace ID associated with this probe, if any.</summary>
    public string? TraceId { get; }

    /// <summary>Gets the scanned endpoint node under test.</summary>
    public MApiSecurityEndpointNode Endpoint { get; }

    /// <summary>Gets the security persona executing the probe.</summary>
    public SecurityPersonaKind Persona { get; }

    /// <summary>Gets all SQL commands observed during this probe.</summary>
    public IReadOnlyCollection<string> ExecutedSqlCommands => _executedSqlCommands;

    /// <summary>Gets a value indicating whether at least one SQL command was observed during this probe.</summary>
    public bool HasObservedSqlCommand => !_executedSqlCommands.IsEmpty;

    /// <summary>
    /// Gets all substantive mutating SQL commands observed during this probe under the statement-and-model sink rule
    /// (Gate item 5): <c>UPDATE</c>/<c>DELETE</c>/<c>MERGE</c> always count as substantive regardless of table name;
    /// <c>INSERT</c> is excluded as passive only when the table is not in any <see cref="DbContext"/> model
    /// (<c>NotInModel</c>), is a write-only sink (<c>WriteOnlySink</c>), or matches user-configured
    /// <c>AdditionalPassiveWriteTablePatterns</c> (<c>ConfiguredPassivePattern</c>).
    /// </summary>
    public IReadOnlyCollection<string> ExecutedWriteSqlCommands
    {
        get
        {
            List<string> substantive = [];
            foreach (CapturedWriteEntry entry in _capturedWriteEntries)
            {
                if (!TryClassifyWriteEntryAsPassive(entry, out _, out _))
                {
                    substantive.Add(entry.CommandText);
                }
            }

            return substantive;
        }
    }

    /// <summary>
    /// Gets chronologically ordered per-statement SQL evidence records (<c>SELECT</c> and DML)
    /// observed during this probe for unified evaluation by <see cref="SqlStatementProofOracle"/> (Aspect 1 / S2).
    /// </summary>
    public IReadOnlyList<SqlStatementEvidenceRecord> ExecutedSqlStatements
    {
        get
        {
            lock (_sqlStatementsSync)
            {
                return [.. _executedSqlStatements];
            }
        }
    }

    internal int AddSqlStatementRecord(SqlStatementEvidenceRecord record)
    {
        if (string.Equals(record.Operation, "SELECT", StringComparison.OrdinalIgnoreCase))
        {
            NotifyObservedSelectTable(record.TableName);
            foreach (string referenced in record.TablesReferenced)
            {
                NotifyObservedSelectTable(referenced);
            }
        }

        lock (_sqlStatementsSync)
        {
            int idx = _executedSqlStatements.Count;
            _executedSqlStatements.Add(record);
            return idx;
        }
    }

    internal void UpdateSqlStatementRecord(int index, Func<SqlStatementEvidenceRecord, SqlStatementEvidenceRecord> updater)
    {
        lock (_sqlStatementsSync)
        {
            if (index >= 0 && index < _executedSqlStatements.Count)
            {
                _executedSqlStatements[index] = updater(_executedSqlStatements[index]);
            }
        }
    }

    internal SqlStatementEvidenceRecord? GetSqlStatementRecord(int index)
    {
        lock (_sqlStatementsSync)
        {
            return index >= 0 && index < _executedSqlStatements.Count
                ? _executedSqlStatements[index]
                : null;
        }
    }

    /// <summary>
    /// Gets relational database isolation keys (for example <c>DataSource|Database</c> or distinct
    /// in-memory connection identifiers) observed for substantive mutating SQL commands in this probe (Wave 35 Y1).
    /// </summary>
    public IReadOnlyCollection<string> ExecutedWriteDatabaseKeys
    {
        get
        {
            List<string> keys = [];
            foreach (CapturedWriteEntry entry in _capturedWriteEntries)
            {
                if (!string.IsNullOrWhiteSpace(entry.DatabaseIsolationKey)
                    && !TryClassifyWriteEntryAsPassive(entry, out _, out _))
                {
                    keys.Add(entry.DatabaseIsolationKey);
                }
            }

            return keys;
        }
    }

    /// <summary>
    /// Gets mutating SQL commands observed during this probe that were classified as passive journaling
    /// under the statement-and-model sink rule. Kept for auditability with reasons in
    /// <see cref="PassiveWriteClassifications"/>.
    /// </summary>
    public IReadOnlyCollection<string> ExecutedPassiveWriteSqlCommands
    {
        get
        {
            List<string> passive = [];
            foreach (CapturedWriteEntry entry in _capturedWriteEntries)
            {
                if (TryClassifyWriteEntryAsPassive(entry, out _, out _))
                {
                    passive.Add(entry.CommandText);
                }
            }

            return passive;
        }
    }

    /// <summary>
    /// Gets auditable passive write classifications with explicit reasons
    /// (<c>PassiveReason=NotInModel|WriteOnlySink|ConfiguredPassivePattern</c>).
    /// </summary>
    public IReadOnlyList<PassiveWriteClassificationRecord> PassiveWriteClassifications
    {
        get
        {
            List<PassiveWriteClassificationRecord> records = [];
            foreach (CapturedWriteEntry entry in _capturedWriteEntries)
            {
                if (TryClassifyWriteEntryAsPassive(entry, out PassiveWriteReason reason, out string tableLabel))
                {
                    records.Add(new PassiveWriteClassificationRecord(entry.CommandText, tableLabel, reason));
                }
            }

            return records;
        }
    }

    /// <summary>Gets all IAST sink findings (<c>MSEC105</c>–<c>MSEC107</c>) recorded during this probe.</summary>
    public IReadOnlyCollection<MSecurityFinding> IastFindings => _iastFindings;

    /// <summary>Gets descriptions of messages routed or queued to the outbox during this probe.</summary>
    public IReadOnlyCollection<string> PublishedMessages => _publishedMessages;

    /// <summary>Gets descriptions of background jobs enqueued or scheduled during this probe.</summary>
    public IReadOnlyCollection<string> ScheduledJobs => _scheduledJobs;

    /// <summary>Gets chronological outbound HTTP/gRPC downstream calls recorded within this probe scope.</summary>
    public IReadOnlyList<DownstreamCallTracePoint> DownstreamCalls => [.. _downstreamCalls];

    internal void RecordDownstreamCall(DownstreamCallTracePoint call)
    {
        if (!string.IsNullOrWhiteSpace(call.NormalizedTargetPath))
        {
            _downstreamCalls.Enqueue(call);
        }
    }

    /// <summary>
    /// Gets the cumulative number of database rows reported as affected by non-passive mutating SQL commands during this probe.
    /// </summary>
    public int ReportedRowsAffected
    {
        get
        {
            int total = 0;
            foreach (CapturedWriteEntry entry in _capturedWriteEntries)
            {
                if (entry.RowsAffected is > 0 && !TryClassifyWriteEntryAsPassive(entry, out _, out _))
                {
                    total += entry.RowsAffected.Value;
                }
            }

            return total;
        }
    }

    /// <summary>Gets a value indicating whether any outbound HTTP call in this probe was satisfied by a virtualized 200 OK downstream stub (Wave 36 V1).</summary>
    public bool HitVirtualHttpDownstream => Volatile.Read(ref _hitVirtualHttpDownstream) != 0;

    internal void MarkVirtualHttpDownstreamHit() => Interlocked.Exchange(ref _hitVirtualHttpDownstream, 1);

    /// <summary>Gets a value indicating whether any state-mutating side effect occurred during this probe.</summary>
    public bool HasSideEffects =>
        ExecutedWriteSqlCommands.Count > 0 ||
        !_publishedMessages.IsEmpty ||
        !_scheduledJobs.IsEmpty;

    /// <summary>
    /// Records an executed SQL statement and classifies whether it mutates database state.
    /// </summary>
    /// <param name="commandText">The executed SQL command text.</param>
    /// <param name="isWriteCommand">Whether the SQL command performs a write/mutation.</param>
    public void RecordSqlCommand(string commandText, bool isWriteCommand) =>
        RecordSqlCommand(commandText, isWriteCommand, rowsAffected: null, databaseIsolationKey: null);

    /// <summary>
    /// Records an executed SQL statement, classifies whether it mutates database state, and accumulates reported affected row counts.
    /// </summary>
    /// <param name="commandText">The executed SQL command text.</param>
    /// <param name="isWriteCommand">Whether the SQL command performs a write/mutation.</param>
    /// <param name="rowsAffected">Optional number of rows affected reported by the database driver.</param>
    public void RecordSqlCommand(string commandText, bool isWriteCommand, int? rowsAffected) =>
        RecordSqlCommand(commandText, isWriteCommand, rowsAffected, databaseIsolationKey: null);

    /// <summary>
    /// Records an executed SQL statement with optional affected row count and physical database isolation key (Wave 35 Y1).
    /// </summary>
    /// <param name="commandText">The executed SQL command text.</param>
    /// <param name="isWriteCommand">Whether the SQL command performs a write/mutation.</param>
    /// <param name="rowsAffected">Optional number of rows affected reported by the database driver.</param>
    /// <param name="databaseIsolationKey">Optional physical database identity (<c>DataSource|Database</c> or unique in-memory connection token).</param>
    public void RecordSqlCommand(string commandText, bool isWriteCommand, int? rowsAffected, string? databaseIsolationKey) =>
        RecordSqlCommand(commandText, isWriteCommand, rowsAffected, databaseIsolationKey, parameterValues: null);

    internal void RecordSqlCommand(
        string commandText,
        bool isWriteCommand,
        int? rowsAffected,
        string? databaseIsolationKey,
        IReadOnlyList<string>? parameterValues,
        bool recordSyntheticStatements = true)
    {
        if (string.IsNullOrWhiteSpace(commandText) || ScopedEfSqlAuditListener.IsSuppressed)
        {
            return;
        }

        _executedSqlCommands.Enqueue(commandText);
        _onSqlObserved?.Invoke();

        IReadOnlyList<SqlStatementSqlParser.ParsedBatchStatement> parsedStatements =
            SqlStatementSqlParser.ParseBatchStatements(commandText);

        foreach (SqlStatementSqlParser.ParsedBatchStatement p in parsedStatements)
        {
            if (string.Equals(p.Operation, "SELECT", StringComparison.OrdinalIgnoreCase))
            {
                NotifyObservedSelectTable(p.TableName);
                foreach (string referenced in p.TablesReferenced)
                {
                    NotifyObservedSelectTable(referenced);
                }
            }
        }

        if (!isWriteCommand)
        {
            return;
        }

        List<(string Operation, string TableName, string StatementSql)> writeOps = [];
        int? currentStatus = RecordedStatusCode;
        foreach (SqlStatementSqlParser.ParsedBatchStatement p in parsedStatements)
        {
            if (SqlStatementSqlParser.IsWriteOperation(p.Operation))
            {
                string stmtSql = string.IsNullOrWhiteSpace(p.StatementSql) ? commandText : p.StatementSql;
                writeOps.Add((p.Operation, p.TableName, stmtSql));

                if (_onInsertShapeObserved is not null
                    && string.Equals(p.Operation, "INSERT", StringComparison.OrdinalIgnoreCase)
                    && !IsExistingRowUpsertSql(stmtSql)
                    && SecurityProbeCaptureContext.TryExtractInsertStatementShape(stmtSql, p.TableName, out string shapeKey))
                {
                    bool refused = currentStatus.HasValue && IsRefusedBeforeHandlerForTable(currentStatus.Value, p.TableName);
                    _onInsertShapeObserved(Endpoint.EndpointId, shapeKey, refused);
                }
            }
        }

        _capturedWriteEntries.Enqueue(new CapturedWriteEntry(
            CommandText: commandText,
            RowsAffected: rowsAffected,
            DatabaseIsolationKey: string.IsNullOrWhiteSpace(databaseIsolationKey) ? null : databaseIsolationKey.Trim(),
            WriteOperations: writeOps));

        if (recordSyntheticStatements)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            int dmlCount = writeOps.Count;
            foreach (SqlStatementSqlParser.ParsedBatchStatement p in parsedStatements)
            {
                if (!SqlStatementSqlParser.IsWriteOperation(p.Operation))
                {
                    continue;
                }

                int? effectiveRows = dmlCount == 1
                    ? rowsAffected
                    : (rowsAffected == 0 ? 0 : null);
                SqlStatementEvidenceRecord stmt = SqlStatementSqlParser.BuildStatementRecord(
                    p,
                    command: null,
                    observedAtUtc: now,
                    databaseIsolationKey: databaseIsolationKey,
                    rowsReturned: null,
                    rowsAffected: effectiveRows,
                    filterParamsByStatement: parsedStatements.Count > 1);
                if (parameterValues is { Count: > 0 })
                {
                    List<string> mergedIds = [.. stmt.ReferencedIds];
                    HashSet<string> seen = new(mergedIds, StringComparer.OrdinalIgnoreCase);
                    foreach (string val in parameterValues)
                    {
                        if (!string.IsNullOrWhiteSpace(val) && seen.Add(val))
                        {
                            mergedIds.Add(val);
                        }
                    }

                    stmt = stmt with { ReferencedIds = mergedIds };
                }

                AddSqlStatementRecord(stmt);
            }
        }
    }

    private void NotifyObservedSelectTable(string? rawTable)
    {
        if (string.IsNullOrWhiteSpace(rawTable))
        {
            return;
        }

        string norm = SecurityEntityOwnershipResolver.NormalizeIdentifier(rawTable);
        if (string.IsNullOrWhiteSpace(norm))
        {
            return;
        }

        _scopeSelectedTables.TryAdd(norm, 0);
        _onSelectTableObserved?.Invoke(Persona, norm, this);
    }

    private static readonly Regex UpsertUpdateClauseRegex = new(
        @"\bON\s+CONFLICT\b[\s\S]*?\bDO\s+UPDATE\b|\bON\s+DUPLICATE\s+KEY\s+UPDATE\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private bool TryClassifyWriteEntryAsPassive(
        CapturedWriteEntry entry,
        out PassiveWriteReason reason,
        out string passiveTableLabel)
    {
        reason = PassiveWriteReason.None;
        passiveTableLabel = string.Empty;

        if (entry.WriteOperations.Count == 0)
        {
            // Unparseable write SQL (e.g. stored procedure EXEC) fails closed and counts as substantive.
            return false;
        }

        SecurityEntityOwnershipResolver? resolver = _getOwnershipResolver?.Invoke();

        PassiveWriteReason batchReason = PassiveWriteReason.None;
        List<string> passiveTables = [];

        foreach ((string op, string rawTable, string stmtSql) in entry.WriteOperations)
        {
            PassiveWriteReason opReason = SecurityProbeCaptureContext.ClassifyWriteOperationAsPassive(
                operation: op,
                rawTableName: rawTable,
                statementSql: stmtSql,
                resolver: resolver,
                hasObservedSelectByProbingPersona: _hasObservedSelectByPersona is not null
                    ? normTable => _hasObservedSelectByPersona(Persona, normTable)
                    : null,
                isPerRequestPipelineWrite: _isPerRequestPipelineWrite,
                additionalPassiveWriteTablePatterns: _additionalPassiveWriteTablePatterns,
                substantiveWriteTableNames: _substantiveWriteTableNames);

            if (opReason == PassiveWriteReason.None)
            {
                return false;
            }

            if (batchReason == PassiveWriteReason.None)
            {
                batchReason = opReason;
            }

            passiveTables.Add(rawTable);
        }

        if (batchReason == PassiveWriteReason.None)
        {
            return false;
        }

        reason = batchReason;
        passiveTableLabel = string.Join(",", passiveTables.Distinct(StringComparer.OrdinalIgnoreCase));
        return true;
    }

    internal static bool IsExistingRowUpsertSql(string? statementSql) =>
        !string.IsNullOrWhiteSpace(statementSql) && UpsertUpdateClauseRegex.IsMatch(statementSql);

    internal static bool MatchesConfiguredPassivePattern(
        string tableName,
        IReadOnlyList<string> additionalPassivePatterns)
    {
        if (additionalPassivePatterns.Count == 0)
        {
            return false;
        }

        string compactTable = CompactAlphaNumericTableName(tableName);
        if (compactTable.Length == 0)
        {
            return false;
        }

        foreach (string pattern in additionalPassivePatterns)
        {
            string compactPattern = CompactAlphaNumericTableName(pattern);
            if (compactPattern.Length > 0 && compactTable.Contains(compactPattern, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string CompactAlphaNumericTableName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        string unquoted = raw.Trim();
        int dot = unquoted.LastIndexOf('.');
        if (dot >= 0 && dot + 1 < unquoted.Length)
        {
            unquoted = unquoted[(dot + 1)..];
        }

        StringBuilder sb = new(unquoted.Length);
        foreach (char ch in unquoted)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Summarizes all executed write SQL commands in this scope grouped by extracted table name.
    /// </summary>
    /// <returns>Case-insensitive map of mutated SQL table name to execution count.</returns>
    internal Dictionary<string, int> SummarizeExecutedWriteTables()
    {
        Dictionary<string, int> tableCounts = new(StringComparer.OrdinalIgnoreCase);
        foreach (string sql in ExecutedWriteSqlCommands)
        {
            IReadOnlyList<string> tables = DbCommandTaintInterceptor.ExtractMutatedTableNames(sql);
            if (tables.Count == 0)
            {
                tableCounts["UnknownTable"] = tableCounts.TryGetValue("UnknownTable", out int unknownCount) ? unknownCount + 1 : 1;
                continue;
            }

            foreach (string tableName in tables)
            {
                tableCounts[tableName] = tableCounts.TryGetValue(tableName, out int count) ? count + 1 : 1;
            }
        }

        return tableCounts;
    }

    /// <summary>
    /// Records an IAST finding detected within this probe scope.
    /// </summary>
    /// <param name="finding">The security finding to record.</param>
    public void RecordFinding(MSecurityFinding finding)
    {
        SecurityGuard.NotNull(finding);
        _iastFindings.Enqueue(finding);
    }

    /// <summary>
    /// Records a published or routed message observed within this probe scope.
    /// </summary>
    /// <param name="messageDescription">Summary description of the published message.</param>
    public void RecordPublishedMessage(string messageDescription)
    {
        if (!string.IsNullOrWhiteSpace(messageDescription))
        {
            _publishedMessages.Enqueue(messageDescription);
        }
    }

    /// <summary>
    /// Records a background job scheduled within this probe scope.
    /// </summary>
    /// <param name="jobDescription">Summary description of the scheduled background job.</param>
    public void RecordScheduledJob(string jobDescription)
    {
        if (!string.IsNullOrWhiteSpace(jobDescription))
        {
            _scheduledJobs.Enqueue(jobDescription);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _onDispose(this);
        }
    }
}

/// <summary>
/// Coordinates ambient per-request probe scopes across asynchronous and thread-pool boundaries inside the in-process test host.
/// </summary>
public sealed class SecurityProbeCaptureContext
{
    private sealed record ObservedSelectEntry(
        SecurityPersonaKind Persona,
        string NormalizedTable,
        SecurityProbeCaptureScope Scope);

    private sealed class PipelineInsertShapeTracker
    {
        public readonly ConcurrentDictionary<string, byte> DistinctEndpoints = new(StringComparer.OrdinalIgnoreCase);
        private int _refusedBeforeHandlerFlag;

        public void MarkRefusedBeforeHandler() => Interlocked.Exchange(ref _refusedBeforeHandlerFlag, 1);

        public bool IsPerRequestPipelineWrite(int totalObservedDistinctEndpoints) =>
            (DistinctEndpoints.Count >= 3 && Volatile.Read(ref _refusedBeforeHandlerFlag) != 0)
            || (DistinctEndpoints.Count >= 5
                && totalObservedDistinctEndpoints >= 5
                && DistinctEndpoints.Count * 2 >= totalObservedDistinctEndpoints);
    }

    private static readonly Regex InsertTableAndColumnListRegex = new(
        @"\bINSERT\s+(?:OR\s+\w+\s+|IGNORE\s+)?INTO\s+(?:[""`\[\]]?[A-Za-z0-9_\-]+[""`\[\]]?\.)?[""`\[\]]?(?<table>[A-Za-z0-9_\-]+)[""`\[\]]?\s*(?:\((?<cols>[^)]+)\))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly IReadOnlyList<string> _additionalPassiveWriteTablePatterns;
    private readonly IReadOnlyList<string> _substantiveWriteTableNames;
    private readonly AsyncLocal<SecurityProbeCaptureScope?> _ambientScope = new();
    private readonly ConcurrentQueue<ObservedSelectEntry> _observedSelectEntries = new();
    private readonly ConcurrentDictionary<string, byte> _observedDistinctEndpoints = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PipelineInsertShapeTracker> _pipelineInsertShapes = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _resolverSync = new();
    private IServiceProvider? _hostServices;
    private SecurityEntityOwnershipResolver? _ownershipResolver;
    private SecurityProbeCaptureScope? _activeFallbackScope;
    private int _totalObservedSqlCommands;

    /// <summary>
    /// Initializes a new instance of the <see cref="SecurityProbeCaptureContext"/> class.
    /// </summary>
    /// <param name="additionalPassiveWriteTablePatterns">
    /// Optional extra passive table-name patterns from security test options (explicit user configuration).
    /// </param>
    /// <param name="substantiveWriteTableNames">
    /// Optional exact table names forced substantive (explicit user configuration; always wins).
    /// </param>
    /// <param name="serviceProvider">
    /// Optional host <see cref="IServiceProvider"/> used to inspect registered EF Core <see cref="DbContext"/> models
    /// for statement-and-model write-only sink classification.
    /// </param>
    public SecurityProbeCaptureContext(
        IEnumerable<string>? additionalPassiveWriteTablePatterns = null,
        IEnumerable<string>? substantiveWriteTableNames = null,
        IServiceProvider? serviceProvider = null)
    {
        _additionalPassiveWriteTablePatterns = additionalPassiveWriteTablePatterns?.ToArray() ?? [];
        _substantiveWriteTableNames = substantiveWriteTableNames?.ToArray() ?? [];
        _hostServices = serviceProvider;
    }

    /// <summary>
    /// Attaches host <see cref="IServiceProvider"/> services so EF Core <see cref="DbContext"/> model metadata
    /// is available for statement-and-model write-only sink classification.
    /// </summary>
    internal void AttachHostServices(IServiceProvider? services)
    {
        if (services is null)
        {
            return;
        }

        lock (_resolverSync)
        {
            if (ReferenceEquals(_hostServices, services) && _ownershipResolver is not null)
            {
                return;
            }

            _hostServices = services;
            _ownershipResolver = SecurityEntityOwnershipResolver.GetOrBuild(services);
        }
    }

    internal SecurityEntityOwnershipResolver? ResolveOwnershipResolver()
    {
        lock (_resolverSync)
        {
            if (_ownershipResolver is not null)
            {
                return _ownershipResolver;
            }

            if (_hostServices is null)
            {
                return null;
            }

            _ownershipResolver = SecurityEntityOwnershipResolver.GetOrBuild(_hostServices);
            return _ownershipResolver;
        }
    }

    internal void RecordObservedSelectTable(
        SecurityPersonaKind persona,
        string normalizedTableName,
        SecurityProbeCaptureScope scope)
    {
        if (!string.IsNullOrWhiteSpace(normalizedTableName))
        {
            _observedSelectEntries.Enqueue(new ObservedSelectEntry(persona, normalizedTableName, scope));
        }
    }

    internal bool HasObservedSelectByPersona(SecurityPersonaKind persona, string normalizedTableName)
    {
        if (string.IsNullOrWhiteSpace(normalizedTableName))
        {
            return false;
        }

        foreach (ObservedSelectEntry entry in _observedSelectEntries)
        {
            if (entry.Persona != persona
                || !string.Equals(entry.NormalizedTable, normalizedTableName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // A read counts only when the probing persona actually received a 2xx response
            // (or in unit tests where no HTTP status code was attached to the scope).
            int? status = entry.Scope.RecordedStatusCode;
            if (status is null or (>= 200 and < 300))
            {
                return true;
            }
        }

        return false;
    }

    internal void RecordInsertShapeObservation(string endpointId, string shapeKey, bool refusedBeforeHandler)
    {
        if (string.IsNullOrWhiteSpace(endpointId) || string.IsNullOrWhiteSpace(shapeKey))
        {
            return;
        }

        string trimmedEp = endpointId.Trim();
        _observedDistinctEndpoints.TryAdd(trimmedEp, 0);
        PipelineInsertShapeTracker tracker = _pipelineInsertShapes.GetOrAdd(
            shapeKey,
            static _ => new PipelineInsertShapeTracker());
        tracker.DistinctEndpoints.TryAdd(trimmedEp, 0);
        if (refusedBeforeHandler)
        {
            tracker.MarkRefusedBeforeHandler();
        }
    }

    internal bool IsPerRequestPipelineWrite(string shapeKey)
    {
        if (string.IsNullOrWhiteSpace(shapeKey))
        {
            return false;
        }

        return _pipelineInsertShapes.TryGetValue(shapeKey, out PipelineInsertShapeTracker? tracker)
            && tracker.IsPerRequestPipelineWrite(_observedDistinctEndpoints.Count);
    }

    internal static bool TryExtractInsertStatementShape(
        string? statementSql,
        string? fallbackTableName,
        out string shapeKey)
    {
        shapeKey = string.Empty;
        string? tableRaw = fallbackTableName;
        string? colsRaw = null;

        if (!string.IsNullOrWhiteSpace(statementSql))
        {
            Match match = InsertTableAndColumnListRegex.Match(statementSql);
            if (match.Success)
            {
                if (match.Groups["table"].Success && !string.IsNullOrWhiteSpace(match.Groups["table"].Value))
                {
                    tableRaw = match.Groups["table"].Value;
                }

                if (match.Groups["cols"].Success && !string.IsNullOrWhiteSpace(match.Groups["cols"].Value))
                {
                    colsRaw = match.Groups["cols"].Value;
                }
            }
        }

        string normTable = SecurityEntityOwnershipResolver.NormalizeIdentifier(tableRaw ?? string.Empty);
        if (string.IsNullOrWhiteSpace(normTable))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(colsRaw))
        {
            shapeKey = $"{normTable}|(*)";
            return true;
        }

        List<string> cols = [];
        foreach (string part in colsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string normCol = SecurityEntityOwnershipResolver.NormalizeIdentifier(part);
            if (!string.IsNullOrWhiteSpace(normCol))
            {
                cols.Add(normCol.ToLowerInvariant());
            }
        }

        if (cols.Count == 0)
        {
            shapeKey = $"{normTable}|(*)";
            return true;
        }

        cols.Sort(StringComparer.Ordinal);
        shapeKey = $"{normTable}|({string.Join(",", cols)})";
        return true;
    }

    /// <summary>
    /// Classifies a single SQL write operation under the corrected Gate item 5 statement-and-model sink rule
    /// (zero built-in table-name lists):
    /// <list type="number">
    /// <item>User-configured <c>SubstantiveWriteTableNames</c> always wins (<see cref="PassiveWriteReason.None"/>).</item>
    /// <item>User-configured <c>AdditionalPassiveWriteTablePatterns</c> marks passive (<see cref="PassiveWriteReason.ConfiguredPassivePattern"/>).</item>
    /// <item><c>UPDATE</c>, <c>DELETE</c>, <c>MERGE</c>, <c>REPLACE</c>, and upserts (<c>ON CONFLICT DO UPDATE</c> /
    /// <c>ON DUPLICATE KEY UPDATE</c>) always count as substantive regardless of table name.</item>
    /// <item>Pure append-only <c>INSERT</c> is passive if it is a per-request pipeline write (same table + column set
    /// emitted across at least 3 distinct endpoints with at least one request refused before the handler: 401, 403,
    /// or routing/auth 404 -> <see cref="PassiveWriteReason.PerRequestPipelineWrite"/>).</item>
    /// <item>Otherwise, pure <c>INSERT</c> is passive when EF <see cref="DbContext"/> model metadata is available
    /// and the table is either not in any registered model (<see cref="PassiveWriteReason.NotInModel"/>) or is in a model
    /// with no user/RBAC/tenant role, no incoming navigation/FK from any other entity, no FK to a user or tenant table,
    /// and no <c>SELECT</c> recorded in this run by the probing persona itself (<see cref="PassiveWriteReason.WriteOnlySink"/>).
    /// Without any registered <see cref="DbContext"/> model (and not a per-request pipeline write), writes fail closed as substantive.</item>
    /// </list>
    /// </summary>
    internal static PassiveWriteReason ClassifyWriteOperationAsPassive(
        string? operation,
        string? rawTableName,
        string? statementSql,
        SecurityEntityOwnershipResolver? resolver,
        Func<string, bool>? hasObservedSelectByProbingPersona,
        Func<string, bool>? isPerRequestPipelineWrite,
        IReadOnlyList<string>? additionalPassiveWriteTablePatterns,
        IReadOnlyList<string>? substantiveWriteTableNames)
    {
        if (string.IsNullOrWhiteSpace(rawTableName))
        {
            return PassiveWriteReason.None;
        }

        // Rule 3a: explicit user-configured substantive override always wins.
        if (substantiveWriteTableNames is { Count: > 0 }
            && PassiveWriteTableClassifier.IsForcedSubstantive(rawTableName, substantiveWriteTableNames))
        {
            return PassiveWriteReason.None;
        }

        // Rule 3b: explicit user-configured passive pattern (configuration, not built-in name list).
        if (additionalPassiveWriteTablePatterns is { Count: > 0 }
            && SecurityProbeCaptureScope.MatchesConfiguredPassivePattern(rawTableName, additionalPassiveWriteTablePatterns))
        {
            return PassiveWriteReason.ConfiguredPassivePattern;
        }

        // Existing-row mutations (UPDATE, DELETE, MERGE, REPLACE, ON CONFLICT/ON DUPLICATE KEY UPDATE)
        // ALWAYS count as substantive, whatever the table is called.
        if (!string.Equals(operation, "INSERT", StringComparison.OrdinalIgnoreCase)
            || SecurityProbeCaptureScope.IsExistingRowUpsertSql(statementSql))
        {
            return PassiveWriteReason.None;
        }

        // Corrected Rule 1: Per-request pipeline write (middleware logging emitted across >= 3 distinct endpoints
        // with the same table + column set and at least one pre-handler refusal: 401, 403, or routing/auth 404).
        if (isPerRequestPipelineWrite is not null
            && TryExtractInsertStatementShape(statementSql, rawTableName, out string shapeKey)
            && isPerRequestPipelineWrite(shapeKey))
        {
            return PassiveWriteReason.PerRequestPipelineWrite;
        }

        // Corrected Rule 2: Write-only sink (NotInModel or isolated model entity not read back by the probing persona).
        // Without any registered DbContext model (and not a per-request pipeline write), fail closed as substantive.
        if (resolver is not { HasModelMetadata: true })
        {
            return PassiveWriteReason.None;
        }

        string normTable = SecurityEntityOwnershipResolver.NormalizeIdentifier(rawTableName);
        if (string.IsNullOrWhiteSpace(normTable))
        {
            return PassiveWriteReason.None;
        }

        if (!resolver.TryGetTableWriteSinkMetadata(normTable, out TableWriteSinkMetadata? sinkMeta)
            || sinkMeta is null)
        {
            return PassiveWriteReason.NotInModel;
        }

        bool isReadByProbingPersona = hasObservedSelectByProbingPersona is not null
            && hasObservedSelectByProbingPersona(normTable);
        if (!sinkMeta.IsUserOrRbacOrTenantTable
            && !sinkMeta.HasIncomingNavigationOrFk
            && !sinkMeta.HasFkToUserOrTenantTable
            && !isReadByProbingPersona)
        {
            return PassiveWriteReason.WriteOnlySink;
        }

        return PassiveWriteReason.None;
    }

    /// <summary>Gets extra passive-table patterns configured for this capture context (Wave 15).</summary>
    internal IReadOnlyList<string> AdditionalPassiveWriteTablePatterns => _additionalPassiveWriteTablePatterns;

    /// <summary>Gets table names forced substantive for this capture context (Wave 15).</summary>
    internal IReadOnlyList<string> SubstantiveWriteTableNames => _substantiveWriteTableNames;

    /// <summary>
    /// Gets the currently active <see cref="SecurityProbeCaptureScope"/>, resolving first from <see cref="AsyncLocal{T}"/>
    /// and falling back to the sequential active probe window on the test host.
    /// </summary>
    public SecurityProbeCaptureScope? CurrentScope =>
        _ambientScope.Value ?? Volatile.Read(ref _activeFallbackScope);

    /// <summary>
    /// Gets the cumulative number of SQL commands observed across all scopes on this capture context since the last reset.
    /// </summary>
    public int TotalObservedSqlCommands => Volatile.Read(ref _totalObservedSqlCommands);

    /// <summary>
    /// Gets a value indicating whether at least one SQL command has been observed across this host context since the last reset.
    /// </summary>
    public bool HasObservedAnySqlCommands => TotalObservedSqlCommands > 0;

    /// <summary>
    /// Records a host-wide SQL command observation even when no specific per-probe scope is active.
    /// </summary>
    public void RecordGlobalSqlObservation() => Interlocked.Increment(ref _totalObservedSqlCommands);

    /// <summary>
    /// Resets cumulative host-wide telemetry counters at the start of a new audit run.
    /// </summary>
    public void ResetTelemetry()
    {
        Interlocked.Exchange(ref _totalObservedSqlCommands, 0);
        while (_observedSelectEntries.TryDequeue(out _))
        {
        }

        _pipelineInsertShapes.Clear();
    }

    /// <summary>
    /// Gets a value indicating whether the current asynchronous execution flow belongs to an active probe on this host instance.
    /// </summary>
    internal bool HasAmbientFlowScope => _ambientScope.Value is not null;

    /// <summary>
    /// Gets the active <see cref="SecurityProbeCaptureScope"/> strictly within the current asynchronous
    /// execution flow (<see cref="AsyncLocal{T}"/>), returning <see langword="null"/> for unrelated
    /// background services or concurrent hosts.
    /// </summary>
    internal SecurityProbeCaptureScope? AmbientScope => _ambientScope.Value;

    /// <summary>
    /// Resolves the <see cref="SecurityProbeCaptureScope"/> responsible for an executed SQL command:
    /// prefers the in-flow <see cref="AmbientScope"/>, and when executing across a <c>TestServer</c>
    /// HTTP boundary only falls back to <c>_activeFallbackScope</c> when the executing thread carries
    /// a matching probe <c>CorrelationId</c>, W3C <c>TraceId</c>, or active ASP.NET Core HTTP request
    /// context. Background <c>IHostedService</c>/Hangfire/timer jobs return <see langword="null"/> so
    /// unrelated background SQL (for example cover-color or reading-session flush jobs) is never
    /// attributed to an in-flight HTTP 401/403 or read-only probe (Aspect 2 Step 2).
    /// </summary>
    internal SecurityProbeCaptureScope? ResolveScopeForSqlCommand()
    {
        if (ScopedEfSqlAuditListener.IsSuppressed)
        {
            return null;
        }

        SecurityProbeCaptureScope? ambient = _ambientScope.Value;
        if (ambient is not null)
        {
            return ambient;
        }

        SecurityProbeCaptureScope? fallback = Volatile.Read(ref _activeFallbackScope);
        if (fallback is null)
        {
            return null;
        }

        string? currentCorrelation = SecurityProbeCorrelationContext.CurrentProbeCorrelationId;
        string? currentTrace = SecurityProbeCorrelationContext.CurrentProbeTraceId;
        if (string.IsNullOrWhiteSpace(currentTrace)
            && Activity.Current is { TraceId: var tid } && tid != default)
        {
            currentTrace = tid.ToString();
        }

        string? fallbackCorrelation = fallback.CorrelationId;
        string? fallbackTrace = fallback.TraceId;
        bool fallbackHasCorrelation = !string.IsNullOrWhiteSpace(fallbackCorrelation);
        bool fallbackHasTrace = !string.IsNullOrWhiteSpace(fallbackTrace);

        if (fallbackHasCorrelation || fallbackHasTrace)
        {
            if (fallbackHasCorrelation
                && fallbackCorrelation is not null
                && !string.IsNullOrWhiteSpace(currentCorrelation)
                && string.Equals(currentCorrelation.Trim(), fallbackCorrelation.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return fallback;
            }

            if (fallbackHasTrace
                && fallbackTrace is not null
                && !string.IsNullOrWhiteSpace(currentTrace)
                && string.Equals(currentTrace.Trim(), fallbackTrace.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return fallback;
            }

            return null;
        }

        // Legacy fallback when scope was opened without correlation/trace IDs: still require
        // proof that this thread is inside an HTTP request (never a background worker thread).
        if (!string.IsNullOrWhiteSpace(SecurityProbeCorrelationContext.CurrentProbeEndpointId)
            || IsInsideAspNetCoreHttpRequestActivity())
        {
            return fallback;
        }

        return null;
    }

    private static bool IsInsideAspNetCoreHttpRequestActivity()
    {
        Activity? cur = Activity.Current;
        while (cur is not null)
        {
            if (string.Equals(cur.OperationName, "Microsoft.AspNetCore.Hosting.HttpRequestIn", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            cur = cur.Parent;
        }

        return false;
    }

    /// <summary>
    /// Resolves the <see cref="SecurityProbeCaptureScope"/> responsible for an outbound HTTP/gRPC call:
    /// prefers the in-flow <see cref="AmbientScope"/>, and only falls back to the active host scope when
    /// the outbound request positively carries that scope's <c>CorrelationId</c> or W3C <c>TraceId</c>.
    /// Unattributed background calls return <see langword="null"/> and never pollute an active probe (Aspect 1 Point 2).
    /// </summary>
    internal SecurityProbeCaptureScope? ResolveScopeForOutboundCall(string? correlationId, string? traceId)
    {
        SecurityProbeCaptureScope? ambient = _ambientScope.Value;
        if (ambient is not null)
        {
            return ambient;
        }

        SecurityProbeCaptureScope? fallback = Volatile.Read(ref _activeFallbackScope);
        if (fallback is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(correlationId)
            && !string.IsNullOrWhiteSpace(fallback.CorrelationId)
            && string.Equals(correlationId.Trim(), fallback.CorrelationId, StringComparison.OrdinalIgnoreCase))
        {
            return fallback;
        }

        if (string.IsNullOrWhiteSpace(correlationId)
            && !string.IsNullOrWhiteSpace(traceId)
            && !string.IsNullOrWhiteSpace(fallback.TraceId)
            && string.Equals(traceId.Trim(), fallback.TraceId, StringComparison.OrdinalIgnoreCase))
        {
            return fallback;
        }

        return null;
    }

    /// <summary>
    /// Opens a new <see cref="SecurityProbeCaptureScope"/> for an outbound security test probe.
    /// </summary>
    /// <param name="endpoint">The target endpoint node.</param>
    /// <param name="persona">The security persona executing the probe.</param>
    /// <param name="correlationId">Optional HTTP correlation ID (<c>X-Correlation-Id</c>) for strict outbound attribution.</param>
    /// <param name="traceId">Optional W3C trace ID for strict outbound attribution.</param>
    /// <returns>The active disposable capture scope.</returns>
    public SecurityProbeCaptureScope BeginScope(
        MApiSecurityEndpointNode endpoint,
        SecurityPersonaKind persona,
        string? correlationId = null,
        string? traceId = null)
    {
        SecurityGuard.NotNull(endpoint);
        if (!string.IsNullOrWhiteSpace(endpoint.EndpointId))
        {
            _observedDistinctEndpoints.TryAdd(endpoint.EndpointId.Trim(), 0);
        }

        string probeId = $"secprobe-{Guid.NewGuid():N}";
        SecurityProbeCaptureScope? previousAmbient = _ambientScope.Value;

        SecurityProbeCaptureScope scope = new(
            probeId,
            endpoint,
            persona,
            disposedScope =>
            {
                if (ReferenceEquals(_ambientScope.Value, disposedScope))
                {
                    _ambientScope.Value = previousAmbient;
                }

                _ = Interlocked.CompareExchange(ref _activeFallbackScope, null, disposedScope);
            },
            onSqlObserved: RecordGlobalSqlObservation,
            additionalPassiveWriteTablePatterns: _additionalPassiveWriteTablePatterns,
            substantiveWriteTableNames: _substantiveWriteTableNames,
            correlationId: correlationId,
            traceId: traceId,
            onSelectTableObserved: RecordObservedSelectTable,
            hasObservedSelectByPersona: HasObservedSelectByPersona,
            onInsertShapeObserved: RecordInsertShapeObservation,
            isPerRequestPipelineWrite: IsPerRequestPipelineWrite,
            getOwnershipResolver: ResolveOwnershipResolver);

        _ambientScope.Value = scope;
        Volatile.Write(ref _activeFallbackScope, scope);
        return scope;
    }
}
