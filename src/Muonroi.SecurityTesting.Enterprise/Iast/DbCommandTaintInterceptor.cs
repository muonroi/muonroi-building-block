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
public sealed class DbCommandTaintInterceptor : DbCommandInterceptor
{
    /// <summary>
    /// Benign canary prefix injected into string inputs during <c>MSEC105</c> taint verification.
    /// </summary>
    public const string TaintPrefix = "__MUONROI_TAINT_";

    private static readonly long EfInFlightStaleTicks = Stopwatch.Frequency * 30;

    private readonly SecurityProbeCaptureContext? _captureContext;
    private readonly IMLog? _logger;
    private readonly ConcurrentQueue<SqlCommandObservation> _observations = new();
    private readonly ConcurrentQueue<MSecurityFinding> _findings = new();
    private readonly ConcurrentDictionary<Guid, byte> _seenTaintCommandIds = new();
    private readonly ConcurrentDictionary<Guid, byte> _seenExecutedWriteCommandIds = new();
    private readonly ConcurrentDictionary<Guid, byte> _seenAdoNetBeforeOperationIds = new();
    private readonly ConcurrentDictionary<Guid, byte> _seenAdoNetAfterOperationIds = new();
    private readonly ConditionalWeakTable<DbCommand, EfCommandTrackingState> _efCommandStates = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="DbCommandTaintInterceptor"/> class.
    /// </summary>
    /// <param name="captureContext">Optional ambient probe capture coordinator.</param>
    /// <param name="logger">Optional diagnostic logger.</param>
    public DbCommandTaintInterceptor(SecurityProbeCaptureContext? captureContext = null, IMLog? logger = null)
    {
        _captureContext = captureContext;
        _logger = logger;
    }

    /// <summary>Gets all SQL command observations recorded by this interceptor.</summary>
    public IReadOnlyCollection<SqlCommandObservation> Observations => _observations;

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
    internal static IReadOnlyList<string> ExtractMutatedTableNames(string sql)
    {
        // Wave 15: shared extractor/classifier with the OSS simulation oracles.
        return PassiveWriteTableClassifier.ExtractMutatedTableNames(sql);
    }

    /// <summary>
    /// Determines whether the specified table name represents a passive audit, observability, or telemetry log table
    /// rather than a substantive domain state table.
    /// </summary>
    /// <param name="tableName">The extracted SQL table name.</param>
    /// <param name="additionalPassivePatterns">Optional extra passive substring patterns from security test options.</param>
    /// <param name="substantiveTableNames">Optional exact table names forced substantive; these always win.</param>
    /// <returns><see langword="true"/> if the table name matches passive audit/telemetry patterns; otherwise <see langword="false"/>.</returns>
    internal static bool IsPassiveAuditOrTelemetryTable(
        string? tableName,
        IEnumerable<string>? additionalPassivePatterns = null,
        IEnumerable<string>? substantiveTableNames = null)
    {
        // Wave 15: shared classifier (SystemLogs/AuditLogs/Journal*/RequestLog*/... included);
        // previously this fragment list missed durable request journals such as SystemLogs.
        return PassiveWriteTableClassifier.IsPassiveTable(
            tableName,
            additionalPassivePatterns,
            substantiveTableNames);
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

    /// <inheritdoc />
    public override void CommandFailed(DbCommand command, CommandErrorEventData eventData)
    {
        MarkEfCommandCompleted(command);
        base.CommandFailed(command, eventData);
    }

    /// <inheritdoc />
    public override Task CommandFailedAsync(
        DbCommand command,
        CommandErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        MarkEfCommandCompleted(command);
        return base.CommandFailedAsync(command, eventData, cancellationToken);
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

        EfCommandTrackingState state = _efCommandStates.GetOrCreateValue(command);
        state.CommandText = sql;
        state.ObservedTimestamp = Stopwatch.GetTimestamp();
        state.IsInFlight = true;

        InspectSqlCore(sql);
    }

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

        if (!ClassifyWriteSql(sql))
        {
            return;
        }

        SecurityProbeCaptureScope? scope = _captureContext?.CurrentScope;
        if (scope is not null)
        {
            string? dbKey = ComputeConnectionDatabaseIsolationKey(command.Connection, _logger);
            IReadOnlyList<string> paramValues = ExtractSanitizedWriteParameterValues(command);
            scope.RecordSqlCommand(
                sql,
                isWriteCommand: true,
                rowsAffected: rowsAffected,
                databaseIsolationKey: dbKey,
                parameterValues: paramValues);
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

        SecurityProbeCaptureScope? scope = _captureContext?.CurrentScope;
        if (scope is not null)
        {
            string? dbKey = ComputeConnectionDatabaseIsolationKey(command.Connection, _logger);
            IReadOnlyList<string> paramValues = ExtractSanitizedWriteParameterValues(command);
            scope.RecordSqlCommand(
                sql,
                isWriteCommand: true,
                rowsAffected: rowsAffected,
                databaseIsolationKey: dbKey,
                parameterValues: paramValues);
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
    internal static string? ComputeConnectionDatabaseIsolationKey(DbConnection? connection, IMLog? logger = null)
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
        bool isWrite = ClassifyWriteSql(sql);
        SecurityProbeCaptureScope? scope = _captureContext?.CurrentScope;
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
        return end > start ? text[start..(end + 2)] : text[start..Math.Min(text.Length, start + 48)];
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
    private readonly IMLog<EfDiagnosticTaintBridge>? _logger;
    private readonly ConcurrentBag<IDisposable> _subscriptions = [];
    private IDisposable? _rootSubscription;

    public EfDiagnosticTaintBridge(
        DbCommandTaintInterceptor interceptor,
        IMLog<EfDiagnosticTaintBridge>? logger = null)
    {
        _interceptor = MGuard.NotNull(interceptor);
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
            int? rowsAffected = executedEventData.Result is int affectedRows ? affectedRows : null;
            _interceptor.RecordExecutedWriteCommand(executedEventData.Command, executedEventData.CommandId, rowsAffected);
            return;
        }

        if (value.Value is CommandErrorEventData errorEventData &&
            value.Key.EndsWith(".CommandError", StringComparison.Ordinal))
        {
            _interceptor.MarkEfCommandCompleted(errorEventData.Command);
            return;
        }

        if (value.Value is CommandEventData commandEventData &&
            value.Key.EndsWith(".CommandExecuting", StringComparison.Ordinal))
        {
            _interceptor.InspectCommand(commandEventData.Command, commandEventData.CommandId);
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
