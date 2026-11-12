namespace Muonroi.SecurityTesting.Enterprise.Iast;

/// <summary>
///Immutable snapshot of an executed database command observed by <see cref="DbCommandTaintInterceptor"/>.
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

    private readonly SecurityProbeCaptureContext? _captureContext;
    private readonly ConcurrentQueue<SqlCommandObservation> _observations = new();
    private readonly ConcurrentQueue<MSecurityFinding> _findings = new();
    private readonly ConcurrentDictionary<Guid, byte> _seenCommandIds = new();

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

        _seenCommandIds.Clear();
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

    /// <summary>
    /// Inspects an executed <see cref="DbCommand"/> for raw canary taint in <see cref="DbCommand.CommandText"/>
    /// versus safe <see cref="DbParameter"/> binding, deduplicating by <paramref name="commandId"/>.
    /// </summary>
    /// <param name="command">The ADO.NET command being executed.</param>
    /// <param name="commandId">Optional EF Core command execution correlation ID.</param>
    internal void InspectCommand(DbCommand? command, Guid commandId)
    {
        if (command is null)
        {
            return;
        }

        if (commandId != Guid.Empty && !_seenCommandIds.TryAdd(commandId, 0))
        {
            return;
        }

        if (_seenCommandIds.Count > 8192)
        {
            _seenCommandIds.Clear();
        }

        string sql = command.CommandText ?? string.Empty;
        if (string.IsNullOrWhiteSpace(sql))
        {
            return;
        }

        bool isWrite = ClassifyWriteSql(sql);
        SecurityProbeCaptureScope? scope = _captureContext?.CurrentScope;
        scope?.RecordSqlCommand(sql, isWrite);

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
        if (value.Value is CommandEventData commandEventData &&
            value.Key.EndsWith(".CommandExecuting", StringComparison.Ordinal) &&
            _interceptor.ShouldProcessGlobalDiagnosticEvent)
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
