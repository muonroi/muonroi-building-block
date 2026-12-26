using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Simulation;

namespace Muonroi.SecurityTesting.Enterprise.Iast;

/// <summary>
/// Captures SQL, HTTP SSRF, sensitive leak, message bus, and background job telemetry for a single active runtime security probe.
/// </summary>
public sealed class SecurityProbeCaptureScope : IDisposable
{
    private readonly Action<SecurityProbeCaptureScope> _onDispose;
    private readonly Action? _onSqlObserved;
    private readonly ConcurrentQueue<string> _executedSqlCommands = new();
    private readonly ConcurrentQueue<string> _executedWriteSqlCommands = new();
    private readonly object _sqlStatementsSync = new();
    private readonly List<SqlStatementEvidenceRecord> _executedSqlStatements = [];
    private readonly ConcurrentQueue<string> _executedWriteDatabaseKeys = new();
    private readonly ConcurrentQueue<string> _executedPassiveWriteSqlCommands = new();
    private readonly IReadOnlyList<string> _additionalPassiveWriteTablePatterns;
    private readonly IReadOnlyList<string> _substantiveWriteTableNames;
    private readonly ConcurrentQueue<MSecurityFinding> _iastFindings = new();
    private readonly ConcurrentQueue<string> _publishedMessages = new();
    private readonly ConcurrentQueue<string> _scheduledJobs = new();
    private readonly ConcurrentQueue<DownstreamCallTracePoint> _downstreamCalls = new();
    private int _reportedRowsAffected;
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
        string? traceId = null)
    {
        ProbeId = MGuard.NotEmpty(probeId);
        Endpoint = MGuard.NotNull(endpoint);
        Persona = persona;
        _onDispose = MGuard.NotNull(onDispose);
        _onSqlObserved = onSqlObserved;
        _additionalPassiveWriteTablePatterns = additionalPassiveWriteTablePatterns ?? [];
        _substantiveWriteTableNames = substantiveWriteTableNames ?? [];
        CorrelationId = string.IsNullOrWhiteSpace(correlationId) ? null : correlationId.Trim();
        TraceId = string.IsNullOrWhiteSpace(traceId) ? null : traceId.Trim();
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
    /// Gets all substantive mutating SQL commands (<c>INSERT</c>, <c>UPDATE</c>, <c>DELETE</c>,
    /// <c>MERGE</c>, <c>REPLACE</c> against domain tables) observed during this probe. Wave 15:
    /// writes that touch only passive log/audit/telemetry tables (for example a durable
    /// <c>SystemLogs</c> request journal appended even for correctly rejected 401/403/404
    /// probes) are excluded here and reported via <see cref="ExecutedPassiveWriteSqlCommands"/>;
    /// a batched command that also mutates a domain table still counts.
    /// </summary>
    public IReadOnlyCollection<string> ExecutedWriteSqlCommands => _executedWriteSqlCommands;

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
    public IReadOnlyCollection<string> ExecutedWriteDatabaseKeys => _executedWriteDatabaseKeys;

    /// <summary>
    /// Gets mutating SQL commands observed during this probe that touched only passive
    /// log/audit/telemetry/infrastructure tables (Wave 15). Kept for evidence
    /// (for example <c>AuditOnlyTables</c>) but never counted as a mutation leak.
    /// </summary>
    public IReadOnlyCollection<string> ExecutedPassiveWriteSqlCommands => _executedPassiveWriteSqlCommands;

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
    public int ReportedRowsAffected => Volatile.Read(ref _reportedRowsAffected);

    /// <summary>Gets a value indicating whether any outbound HTTP call in this probe was satisfied by a virtualized 200 OK downstream stub (Wave 36 V1).</summary>
    public bool HitVirtualHttpDownstream => Volatile.Read(ref _hitVirtualHttpDownstream) != 0;

    internal void MarkVirtualHttpDownstreamHit() => Interlocked.Exchange(ref _hitVirtualHttpDownstream, 1);

    /// <summary>Gets a value indicating whether any state-mutating side effect occurred during this probe.</summary>
    public bool HasSideEffects =>
        !_executedWriteSqlCommands.IsEmpty ||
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
        if (!isWriteCommand)
        {
            return;
        }

        // Wave 15: classify every write verb (INSERT/UPDATE/DELETE/MERGE/REPLACE), not only
        // observability INSERTs, through the shared passive-table classifier. A durable log
        // append such as INSERT INTO SystemLogs on a correctly rejected probe is journaling,
        // not a mutation leak; a batch that also writes a domain table stays substantive.
        if (PassiveWriteTableClassifier.IsPassiveWriteSql(
                commandText,
                _additionalPassiveWriteTablePatterns,
                _substantiveWriteTableNames))
        {
            _executedPassiveWriteSqlCommands.Enqueue(commandText);
            return;
        }

        _executedWriteSqlCommands.Enqueue(commandText);
        if (!string.IsNullOrWhiteSpace(databaseIsolationKey))
        {
            _executedWriteDatabaseKeys.Enqueue(databaseIsolationKey.Trim());
        }

        if (rowsAffected is > 0)
        {
            Interlocked.Add(ref _reportedRowsAffected, rowsAffected.Value);
        }

        if (recordSyntheticStatements)
        {
            IReadOnlyList<SqlStatementSqlParser.ParsedBatchStatement> parsed =
                SqlStatementSqlParser.ParseBatchStatements(commandText);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            int dmlCount = parsed.Count(static p => SqlStatementSqlParser.IsWriteOperation(p.Operation));
            foreach (SqlStatementSqlParser.ParsedBatchStatement p in parsed)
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
                    filterParamsByStatement: parsed.Count > 1);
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

    /// <summary>
    /// Summarizes all executed write SQL commands in this scope grouped by extracted table name.
    /// </summary>
    /// <returns>Case-insensitive map of mutated SQL table name to execution count.</returns>
    internal Dictionary<string, int> SummarizeExecutedWriteTables()
    {
        Dictionary<string, int> tableCounts = new(StringComparer.OrdinalIgnoreCase);
        foreach (string sql in _executedWriteSqlCommands)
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
        MGuard.NotNull(finding);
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
    private readonly IReadOnlyList<string> _additionalPassiveWriteTablePatterns;
    private readonly IReadOnlyList<string> _substantiveWriteTableNames;
    private readonly AsyncLocal<SecurityProbeCaptureScope?> _ambientScope = new();
    private SecurityProbeCaptureScope? _activeFallbackScope;
    private int _totalObservedSqlCommands;

    /// <summary>
    /// Initializes a new instance of the <see cref="SecurityProbeCaptureContext"/> class.
    /// </summary>
    /// <param name="additionalPassiveWriteTablePatterns">
    /// Optional extra passive log/audit/telemetry table-name patterns from security test options
    /// (Wave 15), merged on top of the built-in patterns.
    /// </param>
    /// <param name="substantiveWriteTableNames">
    /// Optional exact table names forced substantive even when they match a passive pattern.
    /// </param>
    public SecurityProbeCaptureContext(
        IEnumerable<string>? additionalPassiveWriteTablePatterns = null,
        IEnumerable<string>? substantiveWriteTableNames = null)
    {
        _additionalPassiveWriteTablePatterns = additionalPassiveWriteTablePatterns?.ToArray() ?? [];
        _substantiveWriteTableNames = substantiveWriteTableNames?.ToArray() ?? [];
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
    public void ResetTelemetry() => Interlocked.Exchange(ref _totalObservedSqlCommands, 0);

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
        MGuard.NotNull(endpoint);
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
            traceId: traceId);

        _ambientScope.Value = scope;
        Volatile.Write(ref _activeFallbackScope, scope);
        return scope;
    }
}
