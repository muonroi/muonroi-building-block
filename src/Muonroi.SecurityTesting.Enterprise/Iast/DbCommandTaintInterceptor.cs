using System.Text.RegularExpressions;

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
public sealed class DbCommandTaintInterceptor : DbCommandInterceptor
{
    /// <summary>
    /// Benign canary prefix injected into string inputs during <c>MSEC105</c> taint verification.
    /// </summary>
    public const string TaintPrefix = "__MUONROI_TAINT_";

    private static readonly Regex MutatedTableNameRegex = new(
        @"(?:INSERT\s+INTO|UPDATE|DELETE\s+FROM|MERGE\s+INTO|REPLACE\s+INTO)\s+(?:[""`\[]?[A-Za-z0-9_]+[""`\]]?\s*\.\s*)?[""`\[]?([A-Za-z0-9_]+)[""`\]]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] PassiveAuditOrTelemetryTableFragments =
    [
        "AuditLog",
        "AuditTrail",
        "ApiLog",
        "RequestLog",
        "AccessLog",
        "Observability",
        "Telemetry",
        "UsageMetric",
        "ActivityLog",
        "HistoryLog"
    ];

    private readonly SecurityProbeCaptureContext? _captureContext;
    private readonly ConcurrentQueue<SqlCommandObservation> _observations = new();
    private readonly ConcurrentQueue<MSecurityFinding> _findings = new();
    private readonly ConcurrentDictionary<Guid, byte> _seenTaintCommandIds = new();
    private readonly ConcurrentDictionary<Guid, byte> _seenExecutedWriteCommandIds = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="DbCommandTaintInterceptor"/> class.
    /// </summary>
    /// <param name="captureContext">Optional ambient probe capture coordinator.</param>
    public DbCommandTaintInterceptor(SecurityProbeCaptureContext? captureContext = null)
    {
        _captureContext = captureContext;
    }

    /// <summary>Gets all SQL command observations recorded by this interceptor.</summary>
    public IReadOnlyCollection<SqlCommandObservation> Observations => _observations;

    /// <summary>Gets all <c>MSEC105</c> SQL Injection taint findings recorded by this interceptor.</summary>
    public IReadOnlyCollection<MSecurityFinding> Findings => _findings;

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
    /// Extracts the target table name from a mutating SQL statement (<c>INSERT INTO</c>, <c>UPDATE</c>, <c>DELETE FROM</c>, <c>MERGE INTO</c>, or <c>REPLACE INTO</c>).
    /// </summary>
    /// <param name="sql">The SQL command text.</param>
    /// <returns>The unquoted table name, or <see langword="null"/> if no mutated table name could be parsed.</returns>
    internal static string? ExtractMutatedTableName(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return null;
        }

        Match match = MutatedTableNameRegex.Match(sql);
        return match.Success && match.Groups.Count > 1 && !string.IsNullOrWhiteSpace(match.Groups[1].Value)
            ? match.Groups[1].Value
            : null;
    }

    /// <summary>
    /// Extracts all target table names mutated across a single or batched multi-statement SQL command
    /// (for example EF Core <c>SaveChanges</c> batches writing both an audit table and a domain entity table in one command).
    /// </summary>
    /// <param name="sql">The SQL command text.</param>
    /// <returns>All extracted unquoted table names in statement order.</returns>
    internal static IReadOnlyList<string> ExtractMutatedTableNames(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return [];
        }

        List<string> tables = [];
        foreach (Match match in MutatedTableNameRegex.Matches(sql))
        {
            if (match.Success && match.Groups.Count > 1 && !string.IsNullOrWhiteSpace(match.Groups[1].Value))
            {
                tables.Add(match.Groups[1].Value);
            }
        }

        return tables;
    }

    /// <summary>
    /// Determines whether the specified table name represents a passive audit, observability, or telemetry log table
    /// rather than a substantive domain state table.
    /// </summary>
    /// <param name="tableName">The extracted SQL table name.</param>
    /// <returns><see langword="true"/> if the table name matches passive audit/telemetry patterns; otherwise <see langword="false"/>.</returns>
    internal static bool IsPassiveAuditOrTelemetryTable(string? tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            return false;
        }

        foreach (string fragment in PassiveAuditOrTelemetryTableFragments)
        {
            if (tableName.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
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
    }

    /// <inheritdoc />
    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result)
    {
        InspectCommand(command, eventData.CommandId);
        return base.ReaderExecuting(command, eventData, result);
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        InspectCommand(command, eventData.CommandId);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    /// <inheritdoc />
    public override DbDataReader ReaderExecuted(
        DbCommand command,
        CommandExecutedEventData eventData,
        DbDataReader result)
    {
        RecordExecutedWriteCommand(command, eventData.CommandId);
        return base.ReaderExecuted(command, eventData, result);
    }

    /// <inheritdoc />
    public override ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command,
        CommandExecutedEventData eventData,
        DbDataReader result,
        CancellationToken cancellationToken = default)
    {
        RecordExecutedWriteCommand(command, eventData.CommandId);
        return base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
    }

    /// <inheritdoc />
    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result)
    {
        InspectCommand(command, eventData.CommandId);
        return base.NonQueryExecuting(command, eventData, result);
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        InspectCommand(command, eventData.CommandId);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    /// <inheritdoc />
    public override int NonQueryExecuted(
        DbCommand command,
        CommandExecutedEventData eventData,
        int result)
    {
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
        RecordExecutedWriteCommand(command, eventData.CommandId, rowsAffected: result);
        return base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
    }

    /// <inheritdoc />
    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result)
    {
        InspectCommand(command, eventData.CommandId);
        return base.ScalarExecuting(command, eventData, result);
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result,
        CancellationToken cancellationToken = default)
    {
        InspectCommand(command, eventData.CommandId);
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

    /// <summary>
    /// Inspects a <see cref="DbCommand"/> pre-execution for raw canary taint in <see cref="DbCommand.CommandText"/>
    /// versus safe <see cref="DbParameter"/> binding, deduplicating by <paramref name="commandId"/>.
    /// Mutating write commands are recorded post-execution via <see cref="RecordExecutedWriteCommand"/> so failed SQL writes are not counted.
    /// </summary>
    /// <param name="command">The ADO.NET command being executed.</param>
    /// <param name="commandId">Optional EF Core command execution correlation ID.</param>
    internal void InspectCommand(DbCommand? command, Guid commandId)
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

        bool isWrite = ClassifyWriteSql(sql);
        SecurityProbeCaptureScope? scope = _captureContext?.CurrentScope;
        if (!isWrite)
        {
            scope?.RecordSqlCommand(sql, isWriteCommand: false);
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
        MSecurityFinding finding = new()
        {
            RuleId = MSecurityRuleIds.MSEC105,
            Severity = MSecuritySeverity.Critical,
            OwaspApiCategory = "API8:2023",
            OwaspTop10Category = "A05:2025",
            CweId = "CWE-89",
            EndpointId = scope?.Endpoint.EndpointId ?? "db-command-sink",
            LocationType = scope?.Endpoint.Transport.ControllerTypeName,
            LocationMember = scope?.Endpoint.Transport.ActionMethodName,
            Message = $"Unparameterized SQL sink detected: canary token '{extractedCanary}' was concatenated directly into SQL CommandText instead of a DbParameter.",
            Evidence = $"SQL CommandText: {sql}",
            IsRuntimeFinding = true
        };

        _findings.Enqueue(finding);
        scope?.RecordFinding(finding);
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

        SecurityProbeCaptureScope? scope = _captureContext?.CurrentScope;
        scope?.RecordSqlCommand(sql, isWriteCommand: true, rowsAffected: rowsAffected);
    }

    private static bool ClassifyWriteSql(string sql)
    {
        ReadOnlySpan<char> trimmed = sql.AsSpan().TrimStart();
        return trimmed.StartsWith("INSERT ", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("UPDATE ", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("DELETE ", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("MERGE ", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("REPLACE ", StringComparison.OrdinalIgnoreCase);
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
        return end > start ? text[start..(end + 2)] : text[start..Math.Min(text.Length, start + 48)];
    }
}

/// <summary>
/// Diagnostic listener bridge that forwards EF Core <see cref="CommandEventData"/> events to <see cref="DbCommandTaintInterceptor"/>
/// even when a <see cref="DbContext"/> was registered after <c>AddMuonroiSecurityTestingEnterprise</c> without explicit interceptor wiring.
/// </summary>
internal sealed class EfDiagnosticTaintBridge : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private readonly DbCommandTaintInterceptor _interceptor;
    private readonly ConcurrentBag<IDisposable> _subscriptions = [];
    private IDisposable? _rootSubscription;

    public EfDiagnosticTaintBridge(DbCommandTaintInterceptor interceptor)
    {
        _interceptor = MGuard.NotNull(interceptor);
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
        if (string.Equals(value.Name, DbLoggerCategory.Name, StringComparison.Ordinal))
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
            int? rowsAffected = executedEventData.Result is int affectedRows ? affectedRows : null;
            _interceptor.RecordExecutedWriteCommand(executedEventData.Command, executedEventData.CommandId, rowsAffected);
            return;
        }

        if (value.Value is CommandEventData commandEventData &&
            value.Key.EndsWith(".CommandExecuting", StringComparison.Ordinal))
        {
            _interceptor.InspectCommand(commandEventData.Command, commandEventData.CommandId);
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
}
