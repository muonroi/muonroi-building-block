// Public only as cross-package internal contract ([EditorBrowsable(Never)]).
#pragma warning disable CS1591
using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Muonroi.SecurityTesting.Options;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Auditable reason why a recorded SQL write was classified as passive journaling under the
/// corrected statement-and-model write-only sink rule (Aspect 2 Gate item 5: zero built-in table-name lists).
/// </summary>
public enum WriteSinkPassiveReason
{
    /// <summary>Write is substantive (not passive).</summary>
    None = 0,

    /// <summary>Target table of a pure <c>INSERT</c> is not mapped in any registered EF Core <c>DbContext</c> model.</summary>
    NotInModel = 1,

    /// <summary>
    /// Target table of a pure <c>INSERT</c> is in a <c>DbContext</c> model, is not a user/RBAC/tenant table,
    /// has no incoming navigation or FK from any other entity, has no FK to a user or tenant table,
    /// and has not been read back by the probing caller/persona in this run.
    /// </summary>
    WriteOnlySink = 2,

    /// <summary>Target table matched an explicit user-configured <c>AdditionalPassiveWriteTablePatterns</c> entry.</summary>
    ConfiguredPassivePattern = 3,

    /// <summary>
    /// Pure <c>INSERT</c> whose statement shape (same normalized table and canonical column set) was emitted across
    /// at least 3 distinct endpoints in this run, with at least one request refused before the handler
    /// (HTTP 401, 403, routing/auth 404, or gRPC Unauthenticated/PermissionDenied).
    /// </summary>
    PerRequestPipelineWrite = 4,

    /// <summary>
    /// Pure <c>INSERT</c> whose statement shape (same normalized table and canonical column set) was emitted on
    /// deliveries of at least 3 different event types handled by the consumer host, or on every write-executing
    /// delivery of the consumer probe (including non-valid/poison/cross-tenant deliveries).
    /// </summary>
    PerMessagePipelineWrite = 5
}

/// <summary>
/// Shared statement-and-model write-only sink classifier (Aspect 2 Gate item 5).
/// Never uses any built-in table-name list to decide a verdict.
/// </summary>
internal static class WriteSinkClassifier
{
    private static readonly Regex UpsertUpdateClauseRegex = new(
        @"\bON\s+CONFLICT\b[\s\S]*?\bDO\s+UPDATE\b|\bON\s+DUPLICATE\s+KEY\s+UPDATE\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex InsertTableAndColumnListRegex = new(
        @"\bINSERT\s+(?:OR\s+\w+\s+|IGNORE\s+)?INTO\s+(?:[""`\[\]]?[A-Za-z0-9_\-]+[""`\[\]]?\.)?[""`\[\]]?(?<table>[A-Za-z0-9_\-]+)[""`\[\]]?\s*(?:\((?<cols>[^)]+)\))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Classifies a single SQL write operation under the corrected Gate item 5 statement-and-model sink rule:
    /// <list type="number">
    /// <item>User-configured <c>SubstantiveWriteTableNames</c> always wins (<see cref="WriteSinkPassiveReason.None"/>).</item>
    /// <item>User-configured <c>AdditionalPassiveWriteTablePatterns</c> marks passive (<see cref="WriteSinkPassiveReason.ConfiguredPassivePattern"/>).</item>
    /// <item><c>UPDATE</c>, <c>DELETE</c>, <c>MERGE</c>, <c>REPLACE</c>, and upserts (<c>ON CONFLICT DO UPDATE</c> /
    /// <c>ON DUPLICATE KEY UPDATE</c>) always count as substantive regardless of table name.</item>
    /// <item>Pure <c>INSERT</c> is passive if it is a per-request pipeline write (<see cref="WriteSinkPassiveReason.PerRequestPipelineWrite"/>).</item>
    /// <item>Otherwise, pure <c>INSERT</c> is passive ONLY when EF Core <c>DbContext</c> model metadata is present AND the table is
    /// either <see cref="WriteSinkPassiveReason.NotInModel"/> or <see cref="WriteSinkPassiveReason.WriteOnlySink"/> (not read back by
    /// the probing caller/persona). Without any registered <c>DbContext</c> model (and not a per-request pipeline write), writes fail closed as substantive.</item>
    /// </list>
    /// </summary>
    internal static WriteSinkPassiveReason ClassifyWriteOperationAsPassive(
        string? operation,
        string? rawTableName,
        string? statementSql,
        SecurityEntityOwnershipResolver? resolver,
        Func<string, bool>? hasObservedSelectByProbingCaller,
        Func<string, bool>? isPerRequestPipelineWrite,
        IEnumerable<string>? additionalPassiveWriteTablePatterns,
        IEnumerable<string>? substantiveWriteTableNames,
        bool evaluateWriteOnlySink = true,
        Func<string, bool>? isPerMessagePipelineWrite = null)
    {
        if (string.IsNullOrWhiteSpace(rawTableName))
        {
            return WriteSinkPassiveReason.None;
        }

        // User-configured substantive override always wins.
        if (substantiveWriteTableNames is not null
            && IsForcedSubstantive(rawTableName, substantiveWriteTableNames))
        {
            return WriteSinkPassiveReason.None;
        }

        // User-configured passive pattern (configuration, not built-in name list).
        if (additionalPassiveWriteTablePatterns is not null
            && MatchesConfiguredPassivePattern(rawTableName, additionalPassiveWriteTablePatterns))
        {
            return WriteSinkPassiveReason.ConfiguredPassivePattern;
        }

        // Existing-row mutations (UPDATE, DELETE, MERGE, REPLACE, ON CONFLICT/ON DUPLICATE KEY UPDATE)
        // ALWAYS count as substantive, whatever the table is called.
        if (!string.Equals(operation, "INSERT", StringComparison.OrdinalIgnoreCase)
            || IsExistingRowUpsertSql(statementSql))
        {
            return WriteSinkPassiveReason.None;
        }

        // Corrected Rule 1: Per-request pipeline write (same table + column set across >= 3 distinct endpoints
        // with at least one pre-handler refusal: 401, 403, routing/auth 404, or gRPC auth denial).
        if (isPerRequestPipelineWrite is not null
            && TryExtractInsertStatementShape(statementSql, rawTableName, out string shapeKey)
            && isPerRequestPipelineWrite(shapeKey))
        {
            return WriteSinkPassiveReason.PerRequestPipelineWrite;
        }

        // Per-message pipeline write (analogous rule for event consumers, zero table-name lists):
        // same pure-INSERT statement shape emitted across >= 3 different event types on the host,
        // or on every write-executing delivery of the consumer probe (including non-valid/poison deliveries).
        // Evaluated before the DbContext model check so Tier-3/unbootstrapped model hosts still classify accurately.
        if (isPerMessagePipelineWrite is not null
            && TryExtractInsertStatementShape(statementSql, rawTableName, out string msgShapeKey)
            && isPerMessagePipelineWrite(msgShapeKey))
        {
            return WriteSinkPassiveReason.PerMessagePipelineWrite;
        }

        // Corrected Rule 2: Write-only sink (NotInModel or isolated model entity not read back by the probing caller).
        // Without any registered DbContext model (and not a per-request pipeline write), fail closed as substantive.
        if (resolver is not { HasModelMetadata: true })
        {
            return WriteSinkPassiveReason.None;
        }

        string normTable = SecurityEntityOwnershipResolver.NormalizeIdentifier(rawTableName);
        if (string.IsNullOrWhiteSpace(normTable))
        {
            return WriteSinkPassiveReason.None;
        }

        if (!resolver.TryGetTableWriteSinkMetadata(normTable, out TableWriteSinkMetadata? sinkMeta)
            || sinkMeta is null)
        {
            return WriteSinkPassiveReason.NotInModel;
        }

        if (!evaluateWriteOnlySink)
        {
            return WriteSinkPassiveReason.None;
        }

        bool isReadByProbingCaller = hasObservedSelectByProbingCaller is not null
            && hasObservedSelectByProbingCaller(normTable);
        if (!sinkMeta.IsUserOrRbacOrTenantTable
            && !sinkMeta.HasIncomingNavigationOrFk
            && !sinkMeta.HasFkToUserOrTenantTable
            && !isReadByProbingCaller)
        {
            return WriteSinkPassiveReason.WriteOnlySink;
        }

        return WriteSinkPassiveReason.None;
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

    internal static bool IsExistingRowUpsertSql(string? statementSql) =>
        !string.IsNullOrWhiteSpace(statementSql) && UpsertUpdateClauseRegex.IsMatch(statementSql);

    public static bool IsForcedSubstantive(
        string? tableName,
        IEnumerable<string>? substantiveTableNames)
    {
        if (string.IsNullOrWhiteSpace(tableName) || substantiveTableNames is null)
        {
            return false;
        }

        string compactTable = CompactAlphaNumericTableName(tableName);
        if (compactTable.Length == 0)
        {
            return false;
        }

        foreach (string candidate in substantiveTableNames)
        {
            string compactCandidate = CompactAlphaNumericTableName(candidate);
            if (compactCandidate.Length > 0
                && string.Equals(compactTable, compactCandidate, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool MatchesConfiguredPassivePattern(
        string? tableName,
        IEnumerable<string>? additionalPassivePatterns)
    {
        if (string.IsNullOrWhiteSpace(tableName) || additionalPassivePatterns is null)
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
            if (compactPattern.Length > 0
                && compactTable.Contains(compactPattern, StringComparison.Ordinal))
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
}

/// <summary>
/// Stateful per-run tracker that applies the corrected Gate item 5 statement-and-model sink rule
/// across simulation modules (<c>GrpcServer</c>, <c>EventConsumer</c>, <c>BackgroundJob</c>,
/// <c>CombinatorialFlowMatrixRunner</c>, <c>InsideOutDifferentialOracle</c>) with zero built-in table-name lists.
/// </summary>
internal sealed class WriteSinkRunTracker
{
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

    private sealed class MessagePipelineInsertShapeTracker
    {
        public readonly ConcurrentDictionary<string, byte> DistinctEventTypes = new(StringComparer.OrdinalIgnoreCase);
        public readonly ConcurrentDictionary<string, byte> DistinctDuplicateEventTypes = new(StringComparer.OrdinalIgnoreCase);
        private int _observedOnNonValidOrPoisonDeliveryFlag;

        public void MarkNonValidOrPoisonDelivery() => Interlocked.Exchange(ref _observedOnNonValidOrPoisonDeliveryFlag, 1);

        public bool ObservedOnNonValidOrPoisonDelivery => Volatile.Read(ref _observedOnNonValidOrPoisonDeliveryFlag) != 0;
    }

    private sealed class ConsumerProbeDeliveryTracker
    {
        private readonly object _gate = new();
        private int _deliveriesWithSqlWrites;
        private readonly Dictionary<string, int> _shapeDeliveryCounts = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _shapesSeenOnNonValidDelivery = new(StringComparer.OrdinalIgnoreCase);

        public void RecordDelivery(
            HashSet<string> pureInsertShapesInDelivery,
            bool hasAnySqlWrite,
            bool isNonValidOrPoisonDelivery)
        {
            if (!hasAnySqlWrite && pureInsertShapesInDelivery.Count == 0)
            {
                return;
            }

            lock (_gate)
            {
                _deliveriesWithSqlWrites++;
                foreach (string shape in pureInsertShapesInDelivery)
                {
                    _shapeDeliveryCounts[shape] = _shapeDeliveryCounts.TryGetValue(shape, out int count) ? count + 1 : 1;
                    if (isNonValidOrPoisonDelivery)
                    {
                        _shapesSeenOnNonValidDelivery.Add(shape);
                    }
                }
            }
        }

        public bool IsWrittenOnEveryDeliveryOfProbe(string shapeKey)
        {
            lock (_gate)
            {
                return _deliveriesWithSqlWrites >= 3
                    && _shapeDeliveryCounts.TryGetValue(shapeKey, out int count)
                    && count == _deliveriesWithSqlWrites
                    && _shapesSeenOnNonValidDelivery.Contains(shapeKey);
            }
        }
    }

    private readonly SecurityEntityOwnershipResolver? _resolver;
    private readonly MuonroiSecurityTestOptions? _options;
    private readonly bool _evaluateWriteOnlySink;
    private readonly ConcurrentDictionary<string, byte> _observedDistinctEndpoints =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _observedSelectTablesByCaller =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PipelineInsertShapeTracker> _pipelineInsertShapes =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PipelineInsertShapeTracker> _pipelineGeneralWriteShapes =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, MessagePipelineInsertShapeTracker> _messagePipelineInsertShapes =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConsumerProbeDeliveryTracker> _consumerProbeDeliveries =
        new(StringComparer.OrdinalIgnoreCase);

    public WriteSinkRunTracker(
        SecurityEntityOwnershipResolver? resolver,
        MuonroiSecurityTestOptions? options,
        bool evaluateWriteOnlySink = true)
    {
        _resolver = resolver;
        _options = options;
        _evaluateWriteOnlySink = evaluateWriteOnlySink;
    }

    public static WriteSinkRunTracker FromServices(
        IServiceProvider? services,
        MuonroiSecurityTestOptions? options = null,
        bool evaluateWriteOnlySink = true)
    {
        SecurityEntityOwnershipResolver? resolver = services is not null
            ? SecurityEntityOwnershipResolver.GetOrBuild(services)
            : null;
        MuonroiSecurityTestOptions? effectiveOptions = options
            ?? services?.GetService<MuonroiSecurityTestOptions>();
        return new WriteSinkRunTracker(resolver, effectiveOptions, evaluateWriteOnlySink);
    }

    public void RecordEndpointProbed(string? endpointKey)
    {
        if (!string.IsNullOrWhiteSpace(endpointKey))
        {
            _observedDistinctEndpoints.TryAdd(endpointKey.Trim(), 0);
        }
    }

    public bool RecordCommandsAndObserve(
        string endpointKey,
        string callerKey,
        bool succeeded,
        bool refusedBeforeHandler,
        IReadOnlyList<ObservedSqlCommand> commands)
    {
        RecordEndpointProbed(endpointKey);

        if (commands.Count == 0)
        {
            return false;
        }

        HashSet<string> selectedTables = new(StringComparer.OrdinalIgnoreCase);
        foreach (ObservedSqlCommand cmd in commands)
        {
            if (!string.Equals(cmd.Operation, "SELECT", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            AddNormalizedTable(selectedTables, cmd.TableName);
            if (cmd.Statement is not null)
            {
                foreach (string referenced in cmd.Statement.TablesReferenced)
                {
                    AddNormalizedTable(selectedTables, referenced);
                }
            }

            if (!string.IsNullOrWhiteSpace(cmd.CommandText))
            {
                foreach (string extraReadTable in ScopedEfSqlAuditListener.ExtractSelectReadTables(cmd.CommandText))
                {
                    AddNormalizedTable(selectedTables, extraReadTable);
                }
            }
        }

        if (succeeded && selectedTables.Count > 0)
        {
            ConcurrentDictionary<string, byte> callerReads = _observedSelectTablesByCaller.GetOrAdd(
                callerKey,
                static _ => new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase));
            foreach (string table in selectedTables)
            {
                callerReads.TryAdd(table, 0);
            }
        }

        int totalObserved = _observedDistinctEndpoints.Count;
        bool newlyPromoted = false;
        foreach (ObservedSqlCommand cmd in commands)
        {
            if (ScopedEfSqlAuditListener.IsWriteOperation(cmd.Operation) && !string.IsNullOrWhiteSpace(cmd.TableName))
            {
                string generalShapeKey = BuildGeneralWriteShapeKey(cmd.Operation, cmd.TableName);
                PipelineInsertShapeTracker genTracker = _pipelineGeneralWriteShapes.GetOrAdd(
                    generalShapeKey,
                    static _ => new PipelineInsertShapeTracker());
                bool wasGenPipeline = genTracker.IsPerRequestPipelineWrite(totalObserved);
                if (!string.IsNullOrWhiteSpace(endpointKey))
                {
                    genTracker.DistinctEndpoints.TryAdd(endpointKey.Trim(), 0);
                }

                if (refusedBeforeHandler)
                {
                    genTracker.MarkRefusedBeforeHandler();
                }

                if (!wasGenPipeline && genTracker.IsPerRequestPipelineWrite(_observedDistinctEndpoints.Count))
                {
                    newlyPromoted = true;
                }
            }

            if (!string.Equals(cmd.Operation, "INSERT", StringComparison.OrdinalIgnoreCase)
                || WriteSinkClassifier.IsExistingRowUpsertSql(cmd.CommandText))
            {
                continue;
            }

            if (!WriteSinkClassifier.TryExtractInsertStatementShape(cmd.CommandText, cmd.TableName, out string shapeKey))
            {
                continue;
            }

            PipelineInsertShapeTracker tracker = _pipelineInsertShapes.GetOrAdd(
                shapeKey,
                static _ => new PipelineInsertShapeTracker());
            bool wasPipeline = tracker.IsPerRequestPipelineWrite(totalObserved);
            if (!string.IsNullOrWhiteSpace(endpointKey))
            {
                tracker.DistinctEndpoints.TryAdd(endpointKey.Trim(), 0);
            }

            if (refusedBeforeHandler)
            {
                tracker.MarkRefusedBeforeHandler();
            }

            if (!wasPipeline && tracker.IsPerRequestPipelineWrite(_observedDistinctEndpoints.Count))
            {
                newlyPromoted = true;
            }
        }

        return newlyPromoted;
    }

    public bool HasObservedSelect(string callerKey, string normalizedTable) =>
        !string.IsNullOrWhiteSpace(normalizedTable)
        && _observedSelectTablesByCaller.TryGetValue(callerKey, out ConcurrentDictionary<string, byte>? reads)
        && reads.ContainsKey(normalizedTable);

    public bool IsPerRequestPipelineWrite(string shapeKey) =>
        !string.IsNullOrWhiteSpace(shapeKey)
        && _pipelineInsertShapes.TryGetValue(shapeKey, out PipelineInsertShapeTracker? tracker)
        && tracker.IsPerRequestPipelineWrite(_observedDistinctEndpoints.Count);

    /// <summary>
    /// GAP 135-1(b): Returns <see langword="true"/> when the same <c>(Operation, Table)</c> write shape
    /// executes across most distinct endpoints probed in the run (&gt;= 5 distinct endpoints and &gt;= 50% of
    /// all probed endpoints, or &gt;= 3 distinct endpoints including a pre-handler refusal), regardless of whether
    /// the write is an <c>INSERT</c> or an <c>UPDATE</c>/<c>MERGE</c> middleware write.
    /// </summary>
    public bool IsPerRequestPipelineWriteCommand(ObservedSqlCommand command)
    {
        if (command is null || string.IsNullOrWhiteSpace(command.TableName))
        {
            return false;
        }

        if (WriteSinkClassifier.IsForcedSubstantive(command.TableName, _options?.SubstantiveWriteTableNames))
        {
            return false;
        }

        if (string.Equals(command.Operation, "INSERT", StringComparison.OrdinalIgnoreCase)
            && !WriteSinkClassifier.IsExistingRowUpsertSql(command.CommandText)
            && WriteSinkClassifier.TryExtractInsertStatementShape(command.CommandText, command.TableName, out string insertShape)
            && IsPerRequestPipelineWrite(insertShape))
        {
            return true;
        }

        string generalShapeKey = BuildGeneralWriteShapeKey(command.Operation, command.TableName);
        return _pipelineGeneralWriteShapes.TryGetValue(generalShapeKey, out PipelineInsertShapeTracker? genTracker)
            && genTracker.IsPerRequestPipelineWrite(_observedDistinctEndpoints.Count);
    }

    private static string BuildGeneralWriteShapeKey(string? operation, string rawTableName)
    {
        string op = string.IsNullOrWhiteSpace(operation) ? "WRITE" : operation.Trim().ToUpperInvariant();
        string normTable = SecurityEntityOwnershipResolver.NormalizeIdentifier(rawTableName);
        return $"{op}:{normTable}";
    }

    public void RecordConsumerDelivery(
        string callerKey,
        string eventTypeKey,
        bool succeeded,
        bool refusedBeforeHandler,
        bool isNonValidOrPoisonDelivery,
        bool isDuplicateDelivery,
        IReadOnlyList<ObservedSqlCommand> commands)
    {
        _ = RecordCommandsAndObserve(
            endpointKey: callerKey,
            callerKey: callerKey,
            succeeded: succeeded,
            refusedBeforeHandler: refusedBeforeHandler,
            commands: commands);

        if (commands.Count == 0)
        {
            return;
        }

        bool hasAnySqlWrite = false;
        HashSet<string> pureInsertShapes = new(StringComparer.OrdinalIgnoreCase);
        foreach (ObservedSqlCommand cmd in commands)
        {
            if (ScopedEfSqlAuditListener.IsWriteOperation(cmd.Operation))
            {
                hasAnySqlWrite = true;
            }

            if (!string.Equals(cmd.Operation, "INSERT", StringComparison.OrdinalIgnoreCase)
                || WriteSinkClassifier.IsExistingRowUpsertSql(cmd.CommandText))
            {
                continue;
            }

            if (WriteSinkClassifier.TryExtractInsertStatementShape(cmd.CommandText, cmd.TableName, out string shapeKey))
            {
                pureInsertShapes.Add(shapeKey);
            }
        }

        if (!hasAnySqlWrite && pureInsertShapes.Count == 0)
        {
            return;
        }

        ConsumerProbeDeliveryTracker probeTracker = _consumerProbeDeliveries.GetOrAdd(
            callerKey,
            static _ => new ConsumerProbeDeliveryTracker());
        probeTracker.RecordDelivery(pureInsertShapes, hasAnySqlWrite, isNonValidOrPoisonDelivery);

        foreach (string shapeKey in pureInsertShapes)
        {
            MessagePipelineInsertShapeTracker hostTracker = _messagePipelineInsertShapes.GetOrAdd(
                shapeKey,
                static _ => new MessagePipelineInsertShapeTracker());
            if (!string.IsNullOrWhiteSpace(eventTypeKey))
            {
                hostTracker.DistinctEventTypes.TryAdd(eventTypeKey.Trim(), 0);
                if (isDuplicateDelivery)
                {
                    hostTracker.DistinctDuplicateEventTypes.TryAdd(eventTypeKey.Trim(), 0);
                }
            }

            if (isNonValidOrPoisonDelivery)
            {
                hostTracker.MarkNonValidOrPoisonDelivery();
            }
        }
    }

    public bool IsPerMessagePipelineWrite(string callerKey, string shapeKey)
    {
        if (string.IsNullOrWhiteSpace(shapeKey))
        {
            return false;
        }

        // Clause 1: same pure-INSERT statement shape appears across >= 3 distinct event types handled by the host
        // (and either appeared on a non-valid/poison/cross-tenant delivery OR on duplicate redelivery across >= 3 event types).
        if (_messagePipelineInsertShapes.TryGetValue(shapeKey, out MessagePipelineInsertShapeTracker? hostTracker)
            && hostTracker.DistinctEventTypes.Count >= 3
            && (hostTracker.ObservedOnNonValidOrPoisonDelivery
                || hostTracker.DistinctDuplicateEventTypes.Count >= 3))
        {
            return true;
        }

        // Clause 2: same pure-INSERT statement shape appears on every write-executing delivery of this consumer probe
        // (>= 3 deliveries including at least one non-valid/poison/cross-tenant delivery).
        if (!string.IsNullOrWhiteSpace(callerKey)
            && _consumerProbeDeliveries.TryGetValue(callerKey, out ConsumerProbeDeliveryTracker? probeTracker)
            && probeTracker.IsWrittenOnEveryDeliveryOfProbe(shapeKey))
        {
            return true;
        }

        return false;
    }

    public WriteSinkPassiveReason ClassifyWrite(string callerKey, ObservedSqlCommand command) =>
        WriteSinkClassifier.ClassifyWriteOperationAsPassive(
            operation: command.Operation,
            rawTableName: command.TableName,
            statementSql: command.CommandText,
            resolver: _resolver,
            hasObservedSelectByProbingCaller: normTable => HasObservedSelect(callerKey, normTable),
            isPerRequestPipelineWrite: IsPerRequestPipelineWrite,
            additionalPassiveWriteTablePatterns: _options?.AdditionalPassiveWriteTablePatterns,
            substantiveWriteTableNames: _options?.SubstantiveWriteTableNames,
            evaluateWriteOnlySink: _evaluateWriteOnlySink,
            isPerMessagePipelineWrite: shapeKey => IsPerMessagePipelineWrite(callerKey, shapeKey));

    /// <summary>
    /// Checks only user-configured <c>AdditionalPassiveWriteTablePatterns</c> (with <c>SubstantiveWriteTableNames</c>
    /// winning), without discarding standalone EF Core entities before runtime reads are observed.
    /// </summary>
    public WriteSinkPassiveReason IsConfiguredPassiveEntity(string? clrTypeName, string? tableName)
    {
        if (WriteSinkClassifier.IsForcedSubstantive(clrTypeName, _options?.SubstantiveWriteTableNames)
            || WriteSinkClassifier.IsForcedSubstantive(tableName, _options?.SubstantiveWriteTableNames))
        {
            return WriteSinkPassiveReason.None;
        }

        if (WriteSinkClassifier.MatchesConfiguredPassivePattern(clrTypeName, _options?.AdditionalPassiveWriteTablePatterns)
            || WriteSinkClassifier.MatchesConfiguredPassivePattern(tableName, _options?.AdditionalPassiveWriteTablePatterns))
        {
            return WriteSinkPassiveReason.ConfiguredPassivePattern;
        }

        return WriteSinkPassiveReason.None;
    }

    public ScopedSqlCommandSummary Summarize(
        string endpointKey,
        string callerKey,
        bool succeeded,
        bool refusedBeforeHandler,
        IReadOnlyList<ObservedSqlCommand> commands,
        int maxReferencedIds = 64)
    {
        _ = RecordCommandsAndObserve(endpointKey, callerKey, succeeded, refusedBeforeHandler, commands);
        return ScopedEfSqlAuditListener.SummarizeCommands(
            commands,
            cmd => ClassifyWrite(callerKey, cmd),
            maxReferencedIds);
    }

    /// <summary>
    /// Classifies an EF Core entity structurally as a passive write-only sink (zero built-in table-name lists).
    /// Used by <see cref="InsideOutDifferentialOracle"/> and entity-catalog discovery.
    /// </summary>
    public WriteSinkPassiveReason ClassifyEntityAsPassiveSink(
        string? clrTypeName,
        string? tableName,
        string? callerKey = null)
    {
        if (WriteSinkClassifier.IsForcedSubstantive(clrTypeName, _options?.SubstantiveWriteTableNames)
            || WriteSinkClassifier.IsForcedSubstantive(tableName, _options?.SubstantiveWriteTableNames))
        {
            return WriteSinkPassiveReason.None;
        }

        if (WriteSinkClassifier.MatchesConfiguredPassivePattern(clrTypeName, _options?.AdditionalPassiveWriteTablePatterns)
            || WriteSinkClassifier.MatchesConfiguredPassivePattern(tableName, _options?.AdditionalPassiveWriteTablePatterns))
        {
            return WriteSinkPassiveReason.ConfiguredPassivePattern;
        }

        if (_resolver is not { HasModelMetadata: true } || string.IsNullOrWhiteSpace(tableName))
        {
            return WriteSinkPassiveReason.None;
        }

        string normTable = SecurityEntityOwnershipResolver.NormalizeIdentifier(tableName);
        if (string.IsNullOrWhiteSpace(normTable))
        {
            return WriteSinkPassiveReason.None;
        }

        if (!_resolver.TryGetTableWriteSinkMetadata(normTable, out TableWriteSinkMetadata? sinkMeta)
            || sinkMeta is null)
        {
            return WriteSinkPassiveReason.NotInModel;
        }

        bool readByCaller = !string.IsNullOrWhiteSpace(callerKey) && HasObservedSelect(callerKey, normTable);
        if (!sinkMeta.IsUserOrRbacOrTenantTable
            && !sinkMeta.HasIncomingNavigationOrFk
            && !sinkMeta.HasFkToUserOrTenantTable
            && !readByCaller)
        {
            return WriteSinkPassiveReason.WriteOnlySink;
        }

        return WriteSinkPassiveReason.None;
    }

    public static string FormatPassiveReasons(IEnumerable<WriteSinkPassiveReason> reasons) =>
        string.Join(
            "|",
            reasons
                .Where(static r => r != WriteSinkPassiveReason.None)
                .Select(static r => r.ToString())
                .Distinct(StringComparer.Ordinal)
                .OrderBy(static s => s, StringComparer.Ordinal));

    private static void AddNormalizedTable(HashSet<string> destination, string? rawTable)
    {
        if (string.IsNullOrWhiteSpace(rawTable))
        {
            return;
        }

        string normalized = SecurityEntityOwnershipResolver.NormalizeIdentifier(rawTable);
        if (!string.IsNullOrWhiteSpace(normalized))
        {
            destination.Add(normalized);
        }
    }
}
