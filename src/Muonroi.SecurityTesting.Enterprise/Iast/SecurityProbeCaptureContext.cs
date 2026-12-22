using System.Text.RegularExpressions;
using Muonroi.SecurityTesting.Enterprise.Auth;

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
    private readonly ConcurrentQueue<MSecurityFinding> _iastFindings = new();
    private readonly ConcurrentQueue<string> _publishedMessages = new();
    private readonly ConcurrentQueue<string> _scheduledJobs = new();
    private int _reportedRowsAffected;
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
        Action? onSqlObserved)
    {
        ProbeId = MGuard.NotEmpty(probeId);
        Endpoint = MGuard.NotNull(endpoint);
        Persona = persona;
        _onDispose = MGuard.NotNull(onDispose);
        _onSqlObserved = onSqlObserved;
    }

    /// <summary>Gets the unique correlation identifier for this probe execution.</summary>
    public string ProbeId { get; }

    /// <summary>Gets the scanned endpoint node under test.</summary>
    public MApiSecurityEndpointNode Endpoint { get; }

    /// <summary>Gets the security persona executing the probe.</summary>
    public SecurityPersonaKind Persona { get; }

    /// <summary>Gets all SQL commands observed during this probe.</summary>
    public IReadOnlyCollection<string> ExecutedSqlCommands => _executedSqlCommands;

    /// <summary>Gets a value indicating whether at least one SQL command was observed during this probe.</summary>
    public bool HasObservedSqlCommand => !_executedSqlCommands.IsEmpty;

    /// <summary>Gets all mutating SQL commands (<c>INSERT</c>, <c>UPDATE</c>, <c>DELETE</c>, <c>MERGE</c>) observed during this probe.</summary>
    public IReadOnlyCollection<string> ExecutedWriteSqlCommands => _executedWriteSqlCommands;

    /// <summary>Gets all IAST sink findings (<c>MSEC105</c>–<c>MSEC107</c>) recorded during this probe.</summary>
    public IReadOnlyCollection<MSecurityFinding> IastFindings => _iastFindings;

    /// <summary>Gets descriptions of messages routed or queued to the outbox during this probe.</summary>
    public IReadOnlyCollection<string> PublishedMessages => _publishedMessages;

    /// <summary>Gets descriptions of background jobs enqueued or scheduled during this probe.</summary>
    public IReadOnlyCollection<string> ScheduledJobs => _scheduledJobs;

    /// <summary>
    /// Gets the cumulative number of database rows reported as affected by non-passive mutating SQL commands during this probe.
    /// </summary>
    public int ReportedRowsAffected => Volatile.Read(ref _reportedRowsAffected);

    /// <summary>Gets a value indicating whether any state-mutating side effect occurred during this probe.</summary>
    public bool HasSideEffects =>
        !_executedWriteSqlCommands.IsEmpty ||
        !_publishedMessages.IsEmpty ||
        !_scheduledJobs.IsEmpty;

    private static readonly Regex ObservabilityAuditInsertRegex = new(
        @"^\s*INSERT\s+INTO\s+[""`\[\s]*(?:[A-Za-z0-9_]+[""`\]\s]*\.\s*[""`\[\s]*)?(?:ApiLogs?|RequestLogs?|HttpLogs?|ObservabilityLogs?|ObservabilityEntit(?:y|ies)|GatewayLogs?|AccessLogs?|TelemetryLogs?)[""`\]\s]*\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Records an executed SQL statement and classifies whether it mutates database state.
    /// </summary>
    /// <param name="commandText">The executed SQL command text.</param>
    /// <param name="isWriteCommand">Whether the SQL command performs a write/mutation.</param>
    public void RecordSqlCommand(string commandText, bool isWriteCommand) =>
        RecordSqlCommand(commandText, isWriteCommand, rowsAffected: null);

    /// <summary>
    /// Records an executed SQL statement, classifies whether it mutates database state, and accumulates reported affected row counts.
    /// </summary>
    /// <param name="commandText">The executed SQL command text.</param>
    /// <param name="isWriteCommand">Whether the SQL command performs a write/mutation.</param>
    /// <param name="rowsAffected">Optional number of rows affected reported by the database driver.</param>
    public void RecordSqlCommand(string commandText, bool isWriteCommand, int? rowsAffected)
    {
        if (string.IsNullOrWhiteSpace(commandText))
        {
            return;
        }

        _executedSqlCommands.Enqueue(commandText);
        _onSqlObserved?.Invoke();
        if (isWriteCommand && !IsPassiveObservabilityAuditInsert(commandText))
        {
            _executedWriteSqlCommands.Enqueue(commandText);
            if (rowsAffected is > 0)
            {
                Interlocked.Add(ref _reportedRowsAffected, rowsAffected.Value);
            }
        }
    }

    private static bool IsPassiveObservabilityAuditInsert(string commandText)
    {
        return ObservabilityAuditInsertRegex.IsMatch(commandText);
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
    private readonly AsyncLocal<SecurityProbeCaptureScope?> _ambientScope = new();
    private SecurityProbeCaptureScope? _activeFallbackScope;
    private int _totalObservedSqlCommands;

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
    /// Opens a new <see cref="SecurityProbeCaptureScope"/> for an outbound security test probe.
    /// </summary>
    /// <param name="endpoint">The target endpoint node.</param>
    /// <param name="persona">The security persona executing the probe.</param>
    /// <returns>The active disposable capture scope.</returns>
    public SecurityProbeCaptureScope BeginScope(MApiSecurityEndpointNode endpoint, SecurityPersonaKind persona)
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
            onSqlObserved: RecordGlobalSqlObservation);

        _ambientScope.Value = scope;
        Volatile.Write(ref _activeFallbackScope, scope);
        return scope;
    }
}
