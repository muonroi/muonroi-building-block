using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Metadata;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Generic, statement-driven persona protection guard (Aspect 2 — Step 1c):
/// <list type="number">
/// <item>
/// <strong>Startup discovery &amp; snapshot:</strong> Discovers user/persona tables structurally from EF Core
/// <see cref="IModel"/> (<c>UserManager&lt;TUser&gt;</c>, <c>IdentityUser&lt;&gt;</c>, or PK/unique-index match
/// against authenticated persona identities), and snapshots matched persona rows plus referencing FK descendant
/// rows (up to depth 2 in topological parent-to-child order).
/// </item>
/// <item>
/// <strong>Immediate statement-driven restore (zero request blocking):</strong> Captures SQL statements executed
/// during each mutating HTTP request (<c>POST</c>/<c>PUT</c>/<c>PATCH</c>/<c>DELETE</c>). Whenever an
/// <c>UPDATE</c>, <c>DELETE</c>, <c>MERGE</c>, or <c>REPLACE</c> statement touches a snapshotted user or child
/// table, the guard immediately restores the affected persona row(s) and their referencing FK child rows from the
/// startup snapshot before the next request is sent. The request's own HTTP response, SQL evidence, and findings
/// remain completely intact.
/// </item>
/// <item>
/// <strong>Fallback canary verification (<c>PersonaLost</c>):</strong> Retains one working authenticated
/// <c>GET</c> canary per persona verified at phase boundaries and after parallel bursts. <c>PersonaLost</c> is
/// emitted only if a canary still fails after restoration or during a parallel burst.
/// </item>
/// </list>
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class SecurityPersonaProtectionGuard : IDisposable
{
    /// <summary>Canonical oracle reason emitted when a persona canary fails despite statement-driven restoration or after a parallel burst.</summary>
    public const string PersonaLostReason = "PersonaLost";

    private const int MaxChildSnapshotDepth = 2;
    private const int MaxSnapshottedRowsPerChildTable = 256;

    private static readonly SecurityPersonaDescriptor[] ProtectedPersonas =
    [
        SecurityPersonaDescriptor.AuthorizedOwner,
        SecurityPersonaDescriptor.CrossTenantAttacker,
        SecurityPersonaDescriptor.IntraTenantNonOwner,
        SecurityPersonaDescriptor.InsufficientPermissionOrRole
    ];

    private static readonly string[] JwtIdentityClaimNames =
    [
        "sub",
        "nameid",
        "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier",
        "unique_name",
        "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name",
        "preferred_username",
        "email",
        "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress",
        "name",
        "username"
    ];

    private sealed record SnapshottedRow(
        Type DbContextType,
        string TableName,
        string NormalizedTableName,
        string? SchemaName,
        int Depth,
        string RootPersonaKey,
        string? ParentForeignKeyColumnName,
        string? ParentForeignKeyValue,
        bool HasIdentityPrimaryKey,
        IReadOnlyList<string> ColumnNames,
        IReadOnlyList<object?> ColumnValues,
        IReadOnlyList<string> PrimaryKeyColumnNames,
        IReadOnlyList<object?> PrimaryKeyValues);

    private sealed record PersonaCanaryEntry(
        SecurityPersonaDescriptor Persona,
        string EndpointId,
        string RequestUri,
        SecurityAuthEnvelope Envelope);

    /// <summary>
    /// Represents an active per-request SQL statement capture opened around a single mutating HTTP probe.
    /// </summary>
    internal sealed class MutatingRequestCapture : IDisposable
    {
        private readonly IDisposable _scope;
        private readonly List<ObservedSqlCommand> _commands;
        private int _completed;

        internal MutatingRequestCapture(IDisposable scope, List<ObservedSqlCommand> commands)
        {
            _scope = scope;
            _commands = commands;
        }

        internal IReadOnlyList<ObservedSqlCommand> Complete()
        {
            if (Interlocked.Exchange(ref _completed, 1) == 0)
            {
                _scope.Dispose();
            }

            lock (_commands)
            {
                return [.. _commands];
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _completed, 1) == 0)
            {
                _scope.Dispose();
            }
        }
    }

    private readonly object _sync = new();
    private readonly SemaphoreSlim _restoreGate = new(1, 1);
    private readonly HashSet<string> _parentTableNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _snapshottedTableNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SnapshottedRow> _allSnapshots = [];
    private readonly Dictionary<SecurityPersonaDescriptor, PersonaCanaryEntry> _canaries = [];
    private readonly ConcurrentDictionary<string, SecurityOracleVerificationRecord> _guardOracleRecords =
        new(StringComparer.OrdinalIgnoreCase);

    private ScopedEfSqlAuditListener? _sqlListener;
    private int _lastGoodOracleCount;
    private int _lastGoodFindingCount;
    private int _immediateRestoredRowCount;
    private int _disposed;

    /// <summary>Gets the discovered Depth-0 user/persona table names (parent user tables only).</summary>
    public IReadOnlyCollection<string> ParentPersonaTableNames
    {
        get
        {
            lock (_sync)
            {
                return [.. _parentTableNames];
            }
        }
    }

    /// <summary>Gets the discovered user/persona table names (parent + snapshotted referencing FK child tables).</summary>
    public IReadOnlyCollection<string> UserTableNames
    {
        get
        {
            lock (_sync)
            {
                return [.. _snapshottedTableNames];
            }
        }
    }

    /// <summary>Gets the total number of snapshotted persona parent + descendant rows held for restoration.</summary>
    public int SnapshottedRowCount
    {
        get
        {
            lock (_sync)
            {
                return _allSnapshots.Count;
            }
        }
    }

    /// <summary>Gets the number of rows immediately restored from the startup snapshot after mutating requests.</summary>
    public int ImmediateRestoredRowCount => Volatile.Read(ref _immediateRestoredRowCount);

    /// <summary>Gets the number of captured per-persona canary requests.</summary>
    public int CapturedCanaryCount
    {
        get
        {
            lock (_sync)
            {
                return _canaries.Count;
            }
        }
    }

    /// <summary>Gets all <c>PersonaLost</c> oracle records emitted by this guard.</summary>
    public IReadOnlyList<SecurityOracleVerificationRecord> OracleVerifications => [.. _guardOracleRecords.Values];

    /// <summary>Retrieves the active <see cref="SecurityPersonaProtectionGuard"/> from <paramref name="hostContext"/>, if initialized.</summary>
    public static SecurityPersonaProtectionGuard? TryGet(ISecurityTestHostContext? hostContext)
    {
        if (hostContext is null)
        {
            return null;
        }

        return hostContext.Properties.TryGetValue(SimulationPropertyKeys.PersonaProtectionGuard, out object? raw)
            && raw is SecurityPersonaProtectionGuard guard
                ? guard
                : null;
    }

    /// <summary>
    /// Initializes persona row snapshots, host-scoped SQL statement listener, and working per-persona GET canaries
    /// at the start of an audit.
    /// </summary>
    public static async Task<SecurityPersonaProtectionGuard> InitializeAsync(
        ISecurityTestHostContext hostContext,
        MApiSecurityGraph graph,
        MuonroiSecurityTestOptions options,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hostContext);
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(options);

        SecurityPersonaProtectionGuard guard = new();
        hostContext.Properties[SimulationPropertyKeys.PersonaProtectionGuard] = guard;

        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        ISecurityAuthAdapter? authAdapter = options.AuthAdapter
            ?? (hostContext.Properties.TryGetValue("Muonroi.SecurityTesting.AuthAdapter", out object? propAdapter)
                ? propAdapter as ISecurityAuthAdapter
                : null)
            ?? hostContext.Services?.GetService<ISecurityAuthAdapter>();

        using HttpClient client = hostContext.CreateClient();

        // 1. Collect persona identity tokens from active auth adapter envelopes (no hardcoded usernames).
        HashSet<string> personaIdentityTokens = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<SecurityPersonaDescriptor, SecurityAuthEnvelope> authenticatedEnvelopes = [];

        MApiSecurityEndpointNode? sampleAuthEndpoint = graph.Endpoints.FirstOrDefault(
            static e => !e.EndpointAuth.HasAllowAnonymous && !e.EndpointAuth.HasPublicEndpointAttribute)
            ?? graph.Endpoints.FirstOrDefault();

        if (authAdapter is not null && hostContext.Services is not null && sampleAuthEndpoint is not null)
        {
            foreach (SecurityPersonaDescriptor persona in ProtectedPersonas)
            {
                if (!authAdapter.SupportsPersona(persona))
                {
                    continue;
                }

                try
                {
                    SecurityAuthEnvelope env = await authAdapter.AuthenticateAsync(
                            new SecurityPersonaAuthRequest
                            {
                                Persona = persona,
                                Endpoint = sampleAuthEndpoint,
                                HostServices = hostContext.Services,
                                TenantId = persona == SecurityPersonaDescriptor.CrossTenantAttacker ? "tenant-b" : "tenant-a",
                                HeaderTenantId = persona == SecurityPersonaDescriptor.CrossTenantAttacker ? "tenant-b" : "tenant-a",
                                UserId = persona is SecurityPersonaDescriptor.CrossTenantAttacker or SecurityPersonaDescriptor.IntraTenantNonOwner
                                    ? "user-b"
                                    : "user-a",
                                HttpClient = client
                            },
                            cancellationToken)
                        .ConfigureAwait(false);

                    if (!env.IsSupported)
                    {
                        continue;
                    }

                    authenticatedEnvelopes[persona] = env;
                    CollectIdentityTokensFromEnvelope(env, personaIdentityTokens);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    effectiveLogger.LogDebug(
                        ex,
                        "[SecurityPersonaProtectionGuard] Could not authenticate persona '{Persona}' during startup snapshot: {Message}",
                        persona,
                        ex.Message);
                }
            }
        }

        // 2. Discover user/persona tables from EF Core IModel and snapshot matching persona rows + child FK rows.
        if (hostContext.Services is not null)
        {
            await guard.SnapshotPersonaRowsFromDbContextsAsync(
                    hostContext.Services,
                    personaIdentityTokens,
                    effectiveLogger,
                    cancellationToken)
                .ConfigureAwait(false);

            if (guard.SnapshottedRowCount > 0)
            {
                guard._sqlListener = ScopedEfSqlAuditListener.ForHost(hostContext.Services);
            }
        }

        // 3. Capture one working authenticated GET canary per operational persona.
        if (authenticatedEnvelopes.Count > 0)
        {
            await guard.CapturePersonaCanariesAsync(
                    hostContext,
                    client,
                    graph,
                    authenticatedEnvelopes,
                    effectiveLogger,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        effectiveLogger.LogInformation(
            "[SecurityPersonaProtectionGuard] Initialized (statement-driven): SnapshottedTables={TableCount}, SnapshottedRows={RowCount}, Canaries={CanaryCount}.",
            guard.UserTableNames.Count,
            guard.SnapshottedRowCount,
            guard.CapturedCanaryCount);

        return guard;
    }

    /// <summary>Updates the last-known-good oracle/finding indices after a clean phase boundary or startup.</summary>
    public void MarkGoodCheckpoint(int oracleCount, int findingCount)
    {
        lock (_sync)
        {
            _lastGoodOracleCount = Math.Max(0, oracleCount);
            _lastGoodFindingCount = Math.Max(0, findingCount);
        }
    }

    /// <summary>Registers an additional working GET canary for <paramref name="persona"/> if none was captured yet.</summary>
    public void TryRegisterCanary(
        SecurityPersonaDescriptor persona,
        string endpointId,
        string requestUri,
        SecurityAuthEnvelope envelope)
    {
        if (string.IsNullOrWhiteSpace(endpointId) || string.IsNullOrWhiteSpace(requestUri) || envelope is null)
        {
            return;
        }

        lock (_sync)
        {
            if (!_canaries.ContainsKey(persona))
            {
                _canaries[persona] = new PersonaCanaryEntry(persona, endpointId, requestUri, envelope);
            }
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> if any table name in <paramref name="writtenTables"/> matches a snapshotted
    /// user/persona table (or its snapshotted referencing FK child tables).
    /// </summary>
    public bool TouchesUserTable(IEnumerable<string>? writtenTables)
    {
        if (writtenTables is null)
        {
            return false;
        }

        lock (_sync)
        {
            if (_snapshottedTableNames.Count == 0)
            {
                return false;
            }

            foreach (string rawTable in writtenTables)
            {
                if (!string.IsNullOrWhiteSpace(rawTable)
                    && _snapshottedTableNames.Contains(NormalizeTableName(rawTable)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Begins capturing SQL statements for a single mutating HTTP probe. Returns <see langword="null"/> when no
    /// persona rows were snapshotted for this host.
    /// </summary>
    internal MutatingRequestCapture? BeginMutatingRequestCapture()
    {
        if (Volatile.Read(ref _disposed) != 0 || _sqlListener is null)
        {
            return null;
        }

        IDisposable scope = _sqlListener.BeginCapture(
            out List<ObservedSqlCommand> commands,
            allowFallbackAcrossThreads: true);
        return new MutatingRequestCapture(scope, commands);
    }

    /// <summary>
    /// Inspects SQL statements executed by a mutating request and immediately restores any modified or deleted
    /// snapshotted persona rows (and their referencing FK child rows) from the startup snapshot before the next
    /// request is issued. Runs inside <see cref="ScopedEfSqlAuditListener.BeginSuppression"/> so restore SQL never
    /// pollutes probe telemetry.
    /// </summary>
    internal async Task<int> RestoreIfMutatedAsync(
        ISecurityTestHostContext? hostContext,
        MutatingRequestCapture? capture,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        if (capture is null || hostContext?.Services is null || Volatile.Read(ref _disposed) != 0)
        {
            capture?.Dispose();
            return 0;
        }

        IReadOnlyList<ObservedSqlCommand> commands = capture.Complete();
        if (commands.Count == 0)
        {
            return 0;
        }

        // Fast path (Step 1d): react ONLY to UPDATE/DELETE/MERGE/REPLACE statements touching a Depth-0
        // persona table. Child-only writes (business data belonging to a persona, e.g. orders, streams,
        // filters, collections) are never reverted so before/after checks and multi-step flows keep state.
        List<(string NormalizedTable, ObservedSqlCommand Command)> relevantParentWrites = [];
        lock (_sync)
        {
            if (_parentTableNames.Count == 0 || _allSnapshots.Count == 0)
            {
                return 0;
            }

            foreach (ObservedSqlCommand cmd in commands)
            {
                if (!IsModifyingOrDeletingOperation(cmd.Operation))
                {
                    continue;
                }

                string normalized = NormalizeTableName(cmd.TableName);
                if (!string.IsNullOrWhiteSpace(normalized) && _parentTableNames.Contains(normalized))
                {
                    relevantParentWrites.Add((normalized, cmd));
                }
            }
        }

        if (relevantParentWrites.Count == 0)
        {
            return 0;
        }

        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        List<SnapshottedRow> targetParentRows = ResolveRowsToVerifyAndRestore(relevantParentWrites);
        if (targetParentRows.Count == 0)
        {
            return 0;
        }

        List<SnapshottedRow> allSnapshots;
        lock (_sync)
        {
            allSnapshots = [.. _allSnapshots];
        }

        await _restoreGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using IDisposable suppressSql = ScopedEfSqlAuditListener.BeginSuppression();
            int restored = await RestoreRowsIfDifferentAsync(
                    hostContext.Services,
                    targetParentRows,
                    onlyReinsertMissingChildren: true,
                    allSnapshotsForMissingParentChildren: allSnapshots,
                    effectiveLogger,
                    cancellationToken)
                .ConfigureAwait(false);

            if (restored > 0)
            {
                Interlocked.Add(ref _immediateRestoredRowCount, restored);
                effectiveLogger.LogInformation(
                    "[SecurityPersonaProtectionGuard] Statement-driven restore repaired {RestoredCount} snapshotted persona/cascade-deleted child row(s) immediately after mutating request (TouchedPersonaTables={Tables}).",
                    restored,
                    string.Join(",", relevantParentWrites.Select(static w => w.NormalizedTable).Distinct(StringComparer.OrdinalIgnoreCase)));
            }

            return restored;
        }
        finally
        {
            _restoreGate.Release();
        }
    }

    /// <summary>
    /// Fallback canary check for phase boundaries and parallel bursts. If any captured persona canary fails:
    /// restores all differing snapshotted rows from the startup snapshot, re-verifies the failed canaries, and
    /// emits <c>NotEvaluated</c> (<see cref="PersonaLostReason"/>) + invalidates verdicts since the last good
    /// checkpoint.
    /// </summary>
    public async Task<bool> VerifyCanariesAndRestoreIfLostAsync(
        ISecurityTestHostContext hostContext,
        HttpClient client,
        List<SecurityOracleVerificationRecord>? oracleVerifications,
        List<MSecurityFinding>? findings,
        ILogger? logger = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hostContext);
        ArgumentNullException.ThrowIfNull(client);

        List<PersonaCanaryEntry> canaryList;
        lock (_sync)
        {
            canaryList = [.. _canaries.Values];
        }

        if (canaryList.Count == 0)
        {
            return true;
        }

        ILogger effectiveLogger = logger ?? NullLogger.Instance;
        List<(PersonaCanaryEntry Canary, int StatusCode)> failedCanaries = [];

        foreach (PersonaCanaryEntry canary in canaryList)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (bool alive, int statusCode) = await ProbeCanaryAsync(
                    client,
                    hostContext,
                    canary,
                    recordInTimeoutGuard: false,
                    effectiveLogger,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!alive)
            {
                failedCanaries.Add((canary, statusCode));
            }
        }

        if (failedCanaries.Count == 0)
        {
            if (oracleVerifications is not null && findings is not null)
            {
                MarkGoodCheckpoint(oracleVerifications.Count, findings.Count);
            }

            return true;
        }

        int restoredRows = 0;
        if (hostContext.Services is not null)
        {
            List<SnapshottedRow> allRows;
            lock (_sync)
            {
                allRows = [.. _allSnapshots];
            }

            if (allRows.Count > 0)
            {
                await _restoreGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    using IDisposable suppressSql = ScopedEfSqlAuditListener.BeginSuppression();
                    restoredRows = await RestoreRowsIfDifferentAsync(
                            hostContext.Services,
                            allRows,
                            onlyReinsertMissingChildren: false,
                            allSnapshotsForMissingParentChildren: null,
                            effectiveLogger,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                finally
                {
                    _restoreGate.Release();
                }
            }
        }

        string lostSummary = string.Join(
            ",",
            failedCanaries.Select(static f => $"{f.Canary.Persona}(HTTP {f.StatusCode})"));

        int startOracleIdx;
        int startFindingIdx;
        lock (_sync)
        {
            startOracleIdx = _lastGoodOracleCount;
            startFindingIdx = _lastGoodFindingCount;
        }

        int invalidatedVerdicts = 0;
        if (oracleVerifications is not null)
        {
            for (int i = Math.Clamp(startOracleIdx, 0, oracleVerifications.Count); i < oracleVerifications.Count; i++)
            {
                SecurityOracleVerificationRecord existing = oracleVerifications[i];
                if (IsTerminalInfrastructureReason(existing.Reason))
                {
                    continue;
                }

                oracleVerifications[i] = existing with
                {
                    Outcome = "NotEvaluated",
                    Reason = PersonaLostReason,
                    Details = $"{existing.Details}; PreviousOutcome={existing.Outcome}; PreviousReason={existing.Reason}; LostPersonas={lostSummary}; RestoredRows={restoredRows}"
                };
                invalidatedVerdicts++;
            }
        }

        int removedPostLossFindings = 0;
        if (findings is not null && startFindingIdx >= 0 && startFindingIdx < findings.Count)
        {
            for (int i = findings.Count - 1; i >= startFindingIdx; i--)
            {
                if (findings[i].IsRuntimeFinding)
                {
                    findings.RemoveAt(i);
                    removedPostLossFindings++;
                }
            }
        }

        foreach ((PersonaCanaryEntry canary, int statusCode) in failedCanaries)
        {
            SecurityOracleVerificationRecord lostRecord = new(
                RuleId: "MSEC000",
                Persona: canary.Persona.ToString(),
                EndpointId: canary.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: statusCode,
                Reason: PersonaLostReason,
                Details: $"CanaryUri={canary.RequestUri}; RestoredRows={restoredRows}; InvalidatedVerdicts={invalidatedVerdicts}; RemovedPostLossFindings={removedPostLossFindings}");

            string key = $"{PersonaLostReason}|{canary.Persona}|{startOracleIdx}";
            _guardOracleRecords[key] = lostRecord;
            oracleVerifications?.Add(lostRecord);
        }

        effectiveLogger.LogWarning(
            "[SecurityPersonaProtectionGuard] {Reason}: Persona canary failed ({LostSummary}); restored {RestoredRows} snapshot row(s), invalidated {InvalidatedVerdicts} verdict(s), and removed {RemovedFindings} post-loss runtime finding(s).",
            PersonaLostReason,
            lostSummary,
            restoredRows,
            invalidatedVerdicts,
            removedPostLossFindings);

        if (oracleVerifications is not null && findings is not null)
        {
            MarkGoodCheckpoint(oracleVerifications.Count, findings.Count);
        }

        return false;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _sqlListener?.Dispose();
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[SecurityPersonaProtectionGuard] Error disposing SQL statement listener: {Message}",
                ex.Message);
        }

        _restoreGate.Dispose();
    }

    private List<SnapshottedRow> ResolveRowsToVerifyAndRestore(
        List<(string NormalizedTable, ObservedSqlCommand Command)> relevantParentWrites)
    {
        List<SnapshottedRow> allSnapshots;
        lock (_sync)
        {
            allSnapshots = [.. _allSnapshots];
        }

        HashSet<SnapshottedRow> selectedParents = [];

        foreach ((string normalizedTable, ObservedSqlCommand cmd) in relevantParentWrites)
        {
            List<SnapshottedRow> parentRowsForTable = allSnapshots
                .Where(r => r.Depth == 0
                            && string.Equals(r.NormalizedTableName, normalizedTable, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (parentRowsForTable.Count == 0)
            {
                continue;
            }

            List<SnapshottedRow> keyMatchedRows = MatchRowsByStatementKeys(parentRowsForTable, cmd);
            IEnumerable<SnapshottedRow> affectedParents = keyMatchedRows.Count > 0
                ? keyMatchedRows
                : parentRowsForTable;

            foreach (SnapshottedRow parentRow in affectedParents)
            {
                selectedParents.Add(parentRow);
            }
        }

        // Only Depth-0 persona rows are returned here. Child rows are re-inserted in
        // RestoreRowsIfDifferentAsync ONLY for personas whose Depth-0 parent row was actually
        // missing in the database when compared (covering keyed DELETE, unkeyed DELETE, MERGE, etc.,
        // without reviving deleted child rows when a non-persona user row was deleted).
        return [.. selectedParents];
    }

    private static List<SnapshottedRow> MatchRowsByStatementKeys(
        List<SnapshottedRow> rowsForTable,
        ObservedSqlCommand cmd)
    {
        List<SnapshottedRow> matched = [];
        IReadOnlyList<SqlWherePredicateTerm>? predicates = cmd.Statement?.WherePredicates;

        if (predicates is { Count: > 0 })
        {
            foreach (SnapshottedRow row in rowsForTable)
            {
                if (RowMatchesWherePredicates(row, predicates))
                {
                    matched.Add(row);
                }
            }

            if (matched.Count > 0)
            {
                return matched;
            }
        }

        // Fallback to flat WHERE parameter / referenced ID tokens when predicates did not bind a named column.
        HashSet<string> candidateValues = new(StringComparer.OrdinalIgnoreCase);
        if (cmd.WhereParameterValues is not null)
        {
            foreach (string v in cmd.WhereParameterValues)
            {
                if (!string.IsNullOrWhiteSpace(v))
                {
                    candidateValues.Add(v.Trim());
                }
            }
        }

        if (cmd.ReferencedIdValues is not null)
        {
            foreach (string v in cmd.ReferencedIdValues)
            {
                if (!string.IsNullOrWhiteSpace(v))
                {
                    candidateValues.Add(v.Trim());
                }
            }
        }

        if (cmd.Statement?.ReferencedIds is not null)
        {
            foreach (string v in cmd.Statement.ReferencedIds)
            {
                if (!string.IsNullOrWhiteSpace(v))
                {
                    candidateValues.Add(v.Trim());
                }
            }
        }

        if (candidateValues.Count == 0)
        {
            return matched;
        }

        foreach (SnapshottedRow row in rowsForTable)
        {
            bool pkMatch = false;
            foreach (object? pkVal in row.PrimaryKeyValues)
            {
                string? pkStr = ConvertKeyValueToString(pkVal);
                if (!string.IsNullOrWhiteSpace(pkStr) && candidateValues.Contains(pkStr))
                {
                    pkMatch = true;
                    break;
                }
            }

            bool fkMatch = !pkMatch
                && !string.IsNullOrWhiteSpace(row.ParentForeignKeyValue)
                && candidateValues.Contains(row.ParentForeignKeyValue);

            if (pkMatch || fkMatch)
            {
                matched.Add(row);
            }
        }

        return matched;
    }

    private static bool RowMatchesWherePredicates(
        SnapshottedRow row,
        IReadOnlyList<SqlWherePredicateTerm> predicates)
    {
        foreach (SqlWherePredicateTerm term in predicates)
        {
            if (term.IsEmptyOrNull || string.IsNullOrWhiteSpace(term.Value))
            {
                continue;
            }

            string normalizedCol = NormalizeTableName(term.ColumnName);
            string val = term.Value.Trim();

            for (int i = 0; i < row.PrimaryKeyColumnNames.Count; i++)
            {
                if (string.Equals(NormalizeTableName(row.PrimaryKeyColumnNames[i]), normalizedCol, StringComparison.OrdinalIgnoreCase))
                {
                    string? pkStr = ConvertKeyValueToString(row.PrimaryKeyValues[i]);
                    if (!string.IsNullOrWhiteSpace(pkStr) && string.Equals(pkStr, val, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(row.ParentForeignKeyColumnName)
                && !string.IsNullOrWhiteSpace(row.ParentForeignKeyValue)
                && string.Equals(NormalizeTableName(row.ParentForeignKeyColumnName), normalizedCol, StringComparison.OrdinalIgnoreCase)
                && string.Equals(row.ParentForeignKeyValue, val, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsModifyingOrDeletingOperation(string? operation)
        => string.Equals(operation, "UPDATE", StringComparison.OrdinalIgnoreCase)
           || string.Equals(operation, "DELETE", StringComparison.OrdinalIgnoreCase)
           || string.Equals(operation, "MERGE", StringComparison.OrdinalIgnoreCase)
           || string.Equals(operation, "REPLACE", StringComparison.OrdinalIgnoreCase);

    private static bool IsTerminalInfrastructureReason(string? reason)
        => string.Equals(reason, SecurityEndpointTimeoutGuard.RequestTimedOutReason, StringComparison.OrdinalIgnoreCase)
           || string.Equals(reason, SecurityEndpointTimeoutGuard.OutboundEscapedReason, StringComparison.OrdinalIgnoreCase)
           || string.Equals(reason, RuntimeFailureClassifier.DependencyBlockedByScanReason, StringComparison.OrdinalIgnoreCase)
           || string.Equals(reason, PersonaLostReason, StringComparison.OrdinalIgnoreCase);

    private static async Task<(bool Alive, int StatusCode)> ProbeCanaryAsync(
        HttpClient client,
        ISecurityTestHostContext hostContext,
        PersonaCanaryEntry canary,
        bool recordInTimeoutGuard,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            using HttpRequestMessage req = new(HttpMethod.Get, canary.RequestUri);
            canary.Envelope.ApplyTo(req);

            HttpResponseMessage? resp;
            if (recordInTimeoutGuard)
            {
                bool timedOut;
                (resp, timedOut) = await SecurityEndpointTimeoutGuard
                    .SendAsync(
                        client,
                        req,
                        hostContext,
                        canary.EndpointId,
                        persona: canary.Persona.ToString(),
                        ruleId: "MSEC000",
                        outerCancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                if (timedOut || resp is null)
                {
                    return (false, StatusCodes.Status408RequestTimeout);
                }
            }
            else
            {
                TimeSpan timeout = SecurityEndpointTimeoutGuard.ResolveEffectiveTimeout(hostContext);
                TimeSpan canaryTimeout = SecurityEndpointTimeoutGuard.IsTimeoutEnabled(timeout)
                    ? TimeSpan.FromMilliseconds(Math.Min(timeout.TotalMilliseconds, 10_000))
                    : TimeSpan.FromSeconds(10);

                CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(canaryTimeout);

                Task<HttpResponseMessage> sendTask = client.SendAsync(req, cts.Token);
                Task completed = await Task.WhenAny(sendTask, Task.Delay(canaryTimeout, cancellationToken)).ConfigureAwait(false);
                if (!ReferenceEquals(completed, sendTask))
                {
                    try
                    {
                        cts.Cancel();
                    }
                    catch (ObjectDisposedException ex)
                    {
                        logger.LogDebug(
                            ex,
                            "[SecurityPersonaProtectionGuard] Canary CTS already disposed during timeout for {Persona} on '{Uri}'.",
                            canary.Persona,
                            canary.RequestUri);
                    }

                    _ = sendTask.ContinueWith(
                        static (t, state) =>
                        {
                            try
                            {
                                if (t.IsCompletedSuccessfully)
                                {
                                    t.Result.Dispose();
                                }
                                else if (t.IsFaulted)
                                {
                                    _ = t.Exception;
                                }
                            }
                            finally
                            {
                                (state as CancellationTokenSource)?.Dispose();
                            }
                        },
                        cts,
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);

                    cancellationToken.ThrowIfCancellationRequested();
                    return (false, StatusCodes.Status408RequestTimeout);
                }

                try
                {
                    resp = await sendTask.ConfigureAwait(false);
                }
                finally
                {
                    cts.Dispose();
                }
            }

            using (resp)
            {
                int code = (int)resp.StatusCode;
                if (code is < 200 or >= 300)
                {
                    return (false, code);
                }

                string body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (IsLogicalFailureEnvelope(body))
                {
                    return (false, code);
                }

                return (true, code);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[SecurityPersonaProtectionGuard] Canary probe failed for {Persona} on '{Uri}': {Message}",
                canary.Persona,
                canary.RequestUri,
                ex.Message);
            return (false, 0);
        }
    }

    private async Task CapturePersonaCanariesAsync(
        ISecurityTestHostContext hostContext,
        HttpClient client,
        MApiSecurityGraph graph,
        Dictionary<SecurityPersonaDescriptor, SecurityAuthEnvelope> envelopes,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        List<MApiSecurityEndpointNode> candidateGets = graph.Endpoints
            .Where(static e =>
                string.Equals(e.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                && !e.EndpointAuth.HasAllowAnonymous
                && !e.EndpointAuth.HasPublicEndpointAttribute
                && !string.IsNullOrWhiteSpace(e.Transport.RouteTemplate)
                && !e.Transport.RouteTemplate.Contains('{', StringComparison.Ordinal))
            .Take(12)
            .ToList();

        if (candidateGets.Count == 0)
        {
            return;
        }

        List<MApiSecurityEndpointNode> orderedCandidates = [.. candidateGets];
        HashSet<string> timedOutDuringDiscovery = new(StringComparer.OrdinalIgnoreCase);

        foreach (KeyValuePair<SecurityPersonaDescriptor, SecurityAuthEnvelope> kv in envelopes)
        {
            foreach (MApiSecurityEndpointNode ep in orderedCandidates.ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (SecurityEndpointTimeoutGuard.IsTimedOut(hostContext, ep.EndpointId)
                    || timedOutDuringDiscovery.Contains(ep.EndpointId))
                {
                    continue;
                }

                string uri = ep.Transport.RouteTemplate.StartsWith('/')
                    ? ep.Transport.RouteTemplate
                    : "/" + ep.Transport.RouteTemplate;

                PersonaCanaryEntry candidate = new(kv.Key, ep.EndpointId, uri, kv.Value);
                (bool alive, int statusCode) = await ProbeCanaryAsync(
                        client,
                        hostContext,
                        candidate,
                        recordInTimeoutGuard: true,
                        logger,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (alive)
                {
                    TryRegisterCanary(kv.Key, ep.EndpointId, uri, kv.Value);
                    int idx = orderedCandidates.IndexOf(ep);
                    if (idx > 0)
                    {
                        orderedCandidates.RemoveAt(idx);
                        orderedCandidates.Insert(0, ep);
                    }

                    break;
                }

                if (statusCode == StatusCodes.Status408RequestTimeout)
                {
                    timedOutDuringDiscovery.Add(ep.EndpointId);
                }
            }
        }
    }

    private async Task SnapshotPersonaRowsFromDbContextsAsync(
        IServiceProvider rootServices,
        HashSet<string> personaIdentityTokens,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        List<Type> dbContextTypes = DiscoverDbContextTypes(rootServices);
        if (dbContextTypes.Count == 0)
        {
            return;
        }

        Type? registeredUserClrType = DiscoverUserManagerEntityType(rootServices);
        IServiceScopeFactory? scopeFactory = rootServices.GetService<IServiceScopeFactory>();
        if (scopeFactory is null)
        {
            return;
        }

        foreach (Type dbContextType in dbContextTypes)
        {
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                if (scope.ServiceProvider.GetService(dbContextType) is not DbContext dbContext)
                {
                    continue;
                }

                IModel model = dbContext.Model;
                List<IEntityType> userEntities = DiscoverUserEntityTypes(model, registeredUserClrType);

                if (userEntities.Count == 0 && personaIdentityTokens.Count > 0)
                {
                    userEntities = await DiscoverUserEntityTypesByIdentityMatchAsync(
                            dbContext,
                            model,
                            personaIdentityTokens,
                            logger,
                            cancellationToken)
                        .ConfigureAwait(false);
                }

                foreach (IEntityType userEntity in userEntities)
                {
                    await SnapshotUserEntityAndDescendantsAsync(
                            dbContext,
                            dbContextType,
                            userEntity,
                            personaIdentityTokens,
                            logger,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogDebug(
                    ex,
                    "[SecurityPersonaProtectionGuard] Skipping DbContext '{DbContextType}' during persona snapshot: {Message}",
                    dbContextType.Name,
                    ex.Message);
            }
        }
    }

    private async Task SnapshotUserEntityAndDescendantsAsync(
        DbContext dbContext,
        Type dbContextType,
        IEntityType userEntity,
        HashSet<string> personaIdentityTokens,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        string? tableName = userEntity.GetTableName();
        if (string.IsNullOrWhiteSpace(tableName))
        {
            return;
        }

        string normalizedTable = NormalizeTableName(tableName);
        string? schemaName = userEntity.GetSchema();
        StoreObjectIdentifier storeId = StoreObjectIdentifier.Table(tableName, schemaName);
        IKey? primaryKey = userEntity.FindPrimaryKey();
        if (primaryKey is null || primaryKey.Properties.Count == 0)
        {
            return;
        }

        List<string> pkCols = primaryKey.Properties
            .Select(p => p.GetColumnName(storeId) ?? p.Name)
            .ToList();
        bool hasIdentityPk = primaryKey.Properties.Any(static p => p.ValueGenerated == ValueGenerated.OnAdd);

        HashSet<string> uniqueCols = new(pkCols, StringComparer.OrdinalIgnoreCase);
        foreach (IIndex index in userEntity.GetIndexes().Where(static i => i.IsUnique))
        {
            foreach (IProperty prop in index.Properties)
            {
                uniqueCols.Add(prop.GetColumnName(storeId) ?? prop.Name);
            }
        }

        foreach (IKey altKey in userEntity.GetKeys())
        {
            foreach (IProperty prop in altKey.Properties)
            {
                uniqueCols.Add(prop.GetColumnName(storeId) ?? prop.Name);
            }
        }

        DbConnection conn = dbContext.Database.GetDbConnection();
        bool openedHere = conn.State != ConnectionState.Open;
        if (openedHere)
        {
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            List<Dictionary<string, object?>> allUserRows = await ReadAllRowsAsync(
                    conn,
                    tableName,
                    schemaName,
                    cancellationToken)
                .ConfigureAwait(false);

            if (allUserRows.Count == 0)
            {
                return;
            }

            // Match rows belonging to authenticated personas; if no identity token matched (for example custom
            // header auth where identity tokens were not present in JWT), protect all existing seed user rows.
            List<Dictionary<string, object?>> matchedPersonaRows = [];
            if (personaIdentityTokens.Count > 0)
            {
                foreach (Dictionary<string, object?> row in allUserRows)
                {
                    if (RowMatchesAnyIdentityToken(row, uniqueCols, personaIdentityTokens))
                    {
                        matchedPersonaRows.Add(row);
                    }
                }
            }

            if (matchedPersonaRows.Count == 0)
            {
                matchedPersonaRows.AddRange(allUserRows);
            }

            // Maps current-level entity PK value -> RootPersonaKey for BFS child snapshotting.
            Dictionary<string, string> rootKeysByParentPk = new(StringComparer.OrdinalIgnoreCase);

            lock (_sync)
            {
                _parentTableNames.Add(normalizedTable);
                _snapshottedTableNames.Add(normalizedTable);
            }

            foreach (Dictionary<string, object?> row in matchedPersonaRows)
            {
                List<string> cols = [.. row.Keys];
                List<object?> vals = [.. cols.Select(c => row[c])];
                List<object?> pkVals = [.. pkCols.Select(c => row.TryGetValue(c, out object? v) ? v : null)];
                string rootKey = string.Join("|", pkVals.Select(static v => ConvertKeyValueToString(v) ?? string.Empty));

                SnapshottedRow snapshot = new(
                    dbContextType,
                    tableName,
                    normalizedTable,
                    schemaName,
                    Depth: 0,
                    RootPersonaKey: rootKey,
                    ParentForeignKeyColumnName: null,
                    ParentForeignKeyValue: null,
                    hasIdentityPk,
                    cols,
                    vals,
                    pkCols,
                    pkVals);

                lock (_sync)
                {
                    _allSnapshots.Add(snapshot);
                }

                if (pkCols.Count == 1)
                {
                    string? pkStr = ConvertKeyValueToString(pkVals[0]);
                    if (!string.IsNullOrWhiteSpace(pkStr))
                    {
                        rootKeysByParentPk[pkStr] = rootKey;
                    }
                }
            }

            // BFS over referencing foreign keys up to MaxChildSnapshotDepth so cascade-deleted child & grandchild
            // rows (e.g. AspNetUserRoles, preferences, reading lists) are restored in strict topological order.
            if (pkCols.Count == 1 && rootKeysByParentPk.Count > 0)
            {
                HashSet<string> visitedTables = new(StringComparer.OrdinalIgnoreCase) { normalizedTable };
                Queue<(IEntityType Entity, int Depth, Dictionary<string, string> ParentPkToRootKey)> frontier = new();
                frontier.Enqueue((userEntity, 0, rootKeysByParentPk));

                while (frontier.Count > 0)
                {
                    (IEntityType currentEntity, int currentDepth, Dictionary<string, string> currentPkMap) = frontier.Dequeue();
                    if (currentDepth >= MaxChildSnapshotDepth || currentPkMap.Count == 0)
                    {
                        continue;
                    }

                    foreach (IForeignKey fk in currentEntity.GetReferencingForeignKeys())
                    {
                        if (fk.Properties.Count != 1)
                        {
                            continue;
                        }

                        IEntityType childEntity = fk.DeclaringEntityType;
                        string? childTable = childEntity.GetTableName();
                        if (string.IsNullOrWhiteSpace(childTable))
                        {
                            continue;
                        }

                        string normalizedChildTable = NormalizeTableName(childTable);
                        if (!visitedTables.Add(normalizedChildTable))
                        {
                            continue;
                        }

                        string? childSchema = childEntity.GetSchema();
                        StoreObjectIdentifier childStore = StoreObjectIdentifier.Table(childTable, childSchema);
                        IKey? childPk = childEntity.FindPrimaryKey();
                        if (childPk is null || childPk.Properties.Count == 0)
                        {
                            continue;
                        }

                        string fkColName = fk.Properties[0].GetColumnName(childStore) ?? fk.Properties[0].Name;
                        List<string> childPkCols = childPk.Properties
                            .Select(p => p.GetColumnName(childStore) ?? p.Name)
                            .ToList();
                        bool childIdentityPk = childPk.Properties.Any(static p => p.ValueGenerated == ValueGenerated.OnAdd);

                        try
                        {
                            List<Dictionary<string, object?>> childRows = await ReadAllRowsAsync(
                                    conn,
                                    childTable,
                                    childSchema,
                                    cancellationToken)
                                .ConfigureAwait(false);

                            Dictionary<string, string> nextLevelPkMap = new(StringComparer.OrdinalIgnoreCase);
                            int addedForChildTable = 0;

                            foreach (Dictionary<string, object?> childRow in childRows)
                            {
                                if (addedForChildTable >= MaxSnapshottedRowsPerChildTable)
                                {
                                    break;
                                }

                                if (!childRow.TryGetValue(fkColName, out object? fkVal))
                                {
                                    continue;
                                }

                                string? fkStr = ConvertKeyValueToString(fkVal);
                                if (string.IsNullOrWhiteSpace(fkStr)
                                    || !currentPkMap.TryGetValue(fkStr, out string? rootKey))
                                {
                                    continue;
                                }

                                List<string> cCols = [.. childRow.Keys];
                                List<object?> cVals = [.. cCols.Select(c => childRow[c])];
                                List<object?> cPkVals = [.. childPkCols.Select(c => childRow.TryGetValue(c, out object? v) ? v : null)];

                                SnapshottedRow childSnapshot = new(
                                    dbContextType,
                                    childTable,
                                    normalizedChildTable,
                                    childSchema,
                                    Depth: currentDepth + 1,
                                    RootPersonaKey: rootKey,
                                    ParentForeignKeyColumnName: fkColName,
                                    ParentForeignKeyValue: fkStr,
                                    childIdentityPk,
                                    cCols,
                                    cVals,
                                    childPkCols,
                                    cPkVals);

                                lock (_sync)
                                {
                                    _snapshottedTableNames.Add(normalizedChildTable);
                                    _allSnapshots.Add(childSnapshot);
                                }

                                addedForChildTable++;

                                if (childPkCols.Count == 1)
                                {
                                    string? childPkStr = ConvertKeyValueToString(cPkVals[0]);
                                    if (!string.IsNullOrWhiteSpace(childPkStr))
                                    {
                                        nextLevelPkMap[childPkStr] = rootKey;
                                    }
                                }
                            }

                            if (nextLevelPkMap.Count > 0 && currentDepth + 1 < MaxChildSnapshotDepth)
                            {
                                frontier.Enqueue((childEntity, currentDepth + 1, nextLevelPkMap));
                            }
                        }
                        catch (Exception ex)
                        {
                            logger.LogDebug(
                                ex,
                                "[SecurityPersonaProtectionGuard] Could not snapshot referencing child table '{ChildTable}': {Message}",
                                childTable,
                                ex.Message);
                        }
                    }
                }
            }
        }
        finally
        {
            if (openedHere && conn.State == ConnectionState.Open)
            {
                await conn.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task<int> RestoreRowsIfDifferentAsync(
        IServiceProvider rootServices,
        IReadOnlyList<SnapshottedRow> targetRows,
        bool onlyReinsertMissingChildren,
        IReadOnlyList<SnapshottedRow>? allSnapshotsForMissingParentChildren,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (targetRows.Count == 0)
        {
            return 0;
        }

        IServiceScopeFactory? scopeFactory = rootServices.GetService<IServiceScopeFactory>();
        if (scopeFactory is null)
        {
            return 0;
        }

        int restoredCount = 0;
        HashSet<string> missingParentPersonaKeys = new(StringComparer.OrdinalIgnoreCase);

        IEnumerable<IGrouping<Type, SnapshottedRow>> grouped = targetRows
            .OrderBy(static r => r.Depth)
            .GroupBy(static r => r.DbContextType);

        foreach (IGrouping<Type, SnapshottedRow> group in grouped)
        {
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                if (scope.ServiceProvider.GetService(group.Key) is not DbContext dbContext)
                {
                    continue;
                }

                DbConnection conn = dbContext.Database.GetDbConnection();
                bool openedHere = conn.State != ConnectionState.Open;
                if (openedHere)
                {
                    await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                }

                try
                {
                    SqlDialect dialect = DetectDialect(conn);
                    foreach (SnapshottedRow row in group.OrderBy(static r => r.Depth))
                    {
                        bool onlyIfMissing = onlyReinsertMissingChildren && row.Depth > 0;
                        (bool restored, bool wasMissing) = await EnsureRowMatchesSnapshotAsync(
                                conn,
                                dialect,
                                row,
                                onlyIfMissing,
                                logger,
                                cancellationToken)
                            .ConfigureAwait(false);
                        if (restored)
                        {
                            restoredCount++;
                        }

                        if (row.Depth == 0 && wasMissing)
                        {
                            missingParentPersonaKeys.Add(row.RootPersonaKey);
                        }
                    }
                }
                finally
                {
                    if (openedHere && conn.State == ConnectionState.Open)
                    {
                        await conn.CloseAsync().ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "[SecurityPersonaProtectionGuard] Failed restoring persona snapshot on DbContext '{DbContextType}': {Message}",
                    group.Key.Name,
                    ex.Message);
            }
        }

        // Re-insert missing child rows ONLY for personas whose Depth-0 parent row was actually
        // missing in the database during comparison (topological Depth 1 -> Depth 2 order).
        if (onlyReinsertMissingChildren
            && missingParentPersonaKeys.Count > 0
            && allSnapshotsForMissingParentChildren is { Count: > 0 })
        {
            List<SnapshottedRow> childrenToCheck = allSnapshotsForMissingParentChildren
                .Where(r => r.Depth > 0 && missingParentPersonaKeys.Contains(r.RootPersonaKey))
                .OrderBy(static r => r.Depth)
                .ToList();

            foreach (IGrouping<Type, SnapshottedRow> childGroup in childrenToCheck.GroupBy(static r => r.DbContextType))
            {
                try
                {
                    using IServiceScope scope = scopeFactory.CreateScope();
                    if (scope.ServiceProvider.GetService(childGroup.Key) is not DbContext dbContext)
                    {
                        continue;
                    }

                    DbConnection conn = dbContext.Database.GetDbConnection();
                    bool openedHere = conn.State != ConnectionState.Open;
                    if (openedHere)
                    {
                        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                    }

                    try
                    {
                        SqlDialect dialect = DetectDialect(conn);
                        foreach (SnapshottedRow childRow in childGroup.OrderBy(static r => r.Depth))
                        {
                            (bool restored, _) = await EnsureRowMatchesSnapshotAsync(
                                    conn,
                                    dialect,
                                    childRow,
                                    onlyIfMissing: true,
                                    logger,
                                    cancellationToken)
                                .ConfigureAwait(false);
                            if (restored)
                            {
                                restoredCount++;
                            }
                        }
                    }
                    finally
                    {
                        if (openedHere && conn.State == ConnectionState.Open)
                        {
                            await conn.CloseAsync().ConfigureAwait(false);
                        }
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(
                        ex,
                        "[SecurityPersonaProtectionGuard] Failed restoring cascade-deleted child snapshot on DbContext '{DbContextType}': {Message}",
                        childGroup.Key.Name,
                        ex.Message);
                }
            }
        }

        return restoredCount;
    }

    private static async Task<(bool Restored, bool WasMissing)> EnsureRowMatchesSnapshotAsync(
        DbConnection conn,
        SqlDialect dialect,
        SnapshottedRow row,
        bool onlyIfMissing,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            string qualifiedTable = FormatQualifiedTable(row.SchemaName, row.TableName, dialect);
            bool exists = false;
            bool differs = false;

            // 1. Read current DB row by PK and compare every column against the startup snapshot.
            using (DbCommand selectCmd = conn.CreateCommand())
            {
                List<string> selectCols = [.. row.ColumnNames.Select(c => QuoteIdent(c, dialect))];
                List<string> whereParts = [];
                for (int i = 0; i < row.PrimaryKeyColumnNames.Count; i++)
                {
                    string paramName = $"@pk{i}";
                    whereParts.Add($"{QuoteIdent(row.PrimaryKeyColumnNames[i], dialect)} = {paramName}");
                    AddParameter(selectCmd, paramName, row.PrimaryKeyValues[i]);
                }

                selectCmd.CommandText = $"SELECT {string.Join(", ", selectCols)} FROM {qualifiedTable} WHERE {string.Join(" AND ", whereParts)}";
                using DbDataReader reader = await selectCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    exists = true;
                    if (!onlyIfMissing)
                    {
                        HashSet<string> pkSet = new(row.PrimaryKeyColumnNames, StringComparer.OrdinalIgnoreCase);
                        for (int i = 0; i < row.ColumnNames.Count; i++)
                        {
                            if (pkSet.Contains(row.ColumnNames[i]))
                            {
                                continue;
                            }

                            object? currentVal = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
                                ? null
                                : reader.GetValue(i);
                            if (!AreDbValuesEqual(currentVal, row.ColumnValues[i]))
                            {
                                differs = true;
                                break;
                            }
                        }
                    }
                }
            }

            if (exists && (onlyIfMissing || !differs))
            {
                return (false, false);
            }

            if (exists)
            {
                HashSet<string> pkSet = new(row.PrimaryKeyColumnNames, StringComparer.OrdinalIgnoreCase);
                List<string> setParts = [];
                using DbCommand updateCmd = conn.CreateCommand();
                int pIdx = 0;
                for (int i = 0; i < row.ColumnNames.Count; i++)
                {
                    if (pkSet.Contains(row.ColumnNames[i]))
                    {
                        continue;
                    }

                    string pName = $"@v{pIdx++}";
                    setParts.Add($"{QuoteIdent(row.ColumnNames[i], dialect)} = {pName}");
                    AddParameter(updateCmd, pName, row.ColumnValues[i]);
                }

                if (setParts.Count == 0)
                {
                    return (false, false);
                }

                List<string> whereParts = [];
                for (int i = 0; i < row.PrimaryKeyColumnNames.Count; i++)
                {
                    string pName = $"@pk{i}";
                    whereParts.Add($"{QuoteIdent(row.PrimaryKeyColumnNames[i], dialect)} = {pName}");
                    AddParameter(updateCmd, pName, row.PrimaryKeyValues[i]);
                }

                updateCmd.CommandText = $"UPDATE {qualifiedTable} SET {string.Join(", ", setParts)} WHERE {string.Join(" AND ", whereParts)}";
                _ = await updateCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return (true, false);
            }

            await InsertSnapshottedRowAsync(conn, dialect, qualifiedTable, row, overridingSystemValue: false, cancellationToken)
                .ConfigureAwait(false);
            return (true, true);
        }
        catch (Exception ex) when (dialect == SqlDialect.AnsiQuoted
            && row.HasIdentityPrimaryKey
            && ex.Message.Contains("OVERRIDING SYSTEM VALUE", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                string qualifiedTable = FormatQualifiedTable(row.SchemaName, row.TableName, dialect);
                await InsertSnapshottedRowAsync(conn, dialect, qualifiedTable, row, overridingSystemValue: true, cancellationToken)
                    .ConfigureAwait(false);
                return (true, true);
            }
            catch (Exception retryEx)
            {
                logger.LogDebug(
                    retryEx,
                    "[SecurityPersonaProtectionGuard] Failed re-inserting snapshotted row with OVERRIDING SYSTEM VALUE in '{TableName}': {Message}",
                    row.TableName,
                    retryEx.Message);
                return (false, true);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[SecurityPersonaProtectionGuard] Failed restoring snapshotted row in '{TableName}': {Message}",
                row.TableName,
                ex.Message);
            return (false, false);
        }
    }

    private static async Task InsertSnapshottedRowAsync(
        DbConnection conn,
        SqlDialect dialect,
        string qualifiedTable,
        SnapshottedRow row,
        bool overridingSystemValue,
        CancellationToken cancellationToken)
    {
        using DbCommand insertCmd = conn.CreateCommand();
        List<string> quotedCols = [];
        List<string> paramNames = [];
        for (int i = 0; i < row.ColumnNames.Count; i++)
        {
            quotedCols.Add(QuoteIdent(row.ColumnNames[i], dialect));
            string pName = $"@p{i}";
            paramNames.Add(pName);
            AddParameter(insertCmd, pName, row.ColumnValues[i]);
        }

        string overridingClause = overridingSystemValue ? " OVERRIDING SYSTEM VALUE" : string.Empty;
        string insertSql = $"INSERT INTO {qualifiedTable} ({string.Join(", ", quotedCols)}){overridingClause} VALUES ({string.Join(", ", paramNames)})";
        if (dialect == SqlDialect.SqlServer && row.HasIdentityPrimaryKey)
        {
            insertSql = $"SET IDENTITY_INSERT {qualifiedTable} ON; {insertSql}; SET IDENTITY_INSERT {qualifiedTable} OFF;";
        }

        insertCmd.CommandText = insertSql;
        _ = await insertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool AreDbValuesEqual(object? left, object? right)
    {
        bool leftNull = left is null || left == DBNull.Value;
        bool rightNull = right is null || right == DBNull.Value;
        if (leftNull && rightNull)
        {
            return true;
        }

        if (leftNull || rightNull)
        {
            return false;
        }

        if (left is byte[] lb && right is byte[] rb)
        {
            return lb.AsSpan().SequenceEqual(rb);
        }

        if (Equals(left, right))
        {
            return true;
        }

        string? ls = ConvertKeyValueToString(left);
        string? rs = ConvertKeyValueToString(right);
        return string.Equals(ls, rs, StringComparison.Ordinal);
    }

    private static bool RowMatchesAnyIdentityToken(
        Dictionary<string, object?> row,
        HashSet<string> uniqueCols,
        HashSet<string> identityTokens)
    {
        foreach (string col in uniqueCols)
        {
            if (!row.TryGetValue(col, out object? rawVal))
            {
                continue;
            }

            string? str = ConvertKeyValueToString(rawVal);
            if (!string.IsNullOrWhiteSpace(str) && identityTokens.Contains(str))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ConvertKeyValueToString(object? value)
    {
        if (value is null || value == DBNull.Value)
        {
            return null;
        }

        return value switch
        {
            string s => s.Trim(),
            Guid g => g.ToString(),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture)?.Trim(),
            _ => value.ToString()?.Trim()
        };
    }

    private static void CollectIdentityTokensFromEnvelope(
        SecurityAuthEnvelope env,
        HashSet<string> tokens)
    {
        if (!string.IsNullOrWhiteSpace(env.SubjectUserId))
        {
            tokens.Add(env.SubjectUserId.Trim());
        }

        if (!string.IsNullOrWhiteSpace(env.BearerToken))
        {
            ExtractJwtIdentityClaims(env.BearerToken, tokens);
        }

        if (env.Headers.TryGetValue("Authorization", out string? authHeader)
            && !string.IsNullOrWhiteSpace(authHeader)
            && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            ExtractJwtIdentityClaims(authHeader[7..].Trim(), tokens);
        }
    }

    private static void ExtractJwtIdentityClaims(string jwt, HashSet<string> tokens)
    {
        string[] parts = jwt.Split('.');
        if (parts.Length < 2)
        {
            return;
        }

        try
        {
            string padded = parts[1].Replace('-', '+').Replace('_', '/');
            int mod = padded.Length % 4;
            if (mod > 0)
            {
                padded += new string('=', 4 - mod);
            }

            byte[] payloadBytes = Convert.FromBase64String(padded);
            using JsonDocument doc = JsonDocument.Parse(payloadBytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (string claimName in JwtIdentityClaimNames)
            {
                if (doc.RootElement.TryGetProperty(claimName, out JsonElement val)
                    && val.ValueKind == JsonValueKind.String)
                {
                    string? text = val.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        tokens.Add(text);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[SecurityPersonaProtectionGuard] Could not decode JWT payload for identity token extraction: {Message}",
                ex.Message);
        }
    }

    private static List<Type> DiscoverDbContextTypes(IServiceProvider services)
    {
        List<Type> result = [];
        SecurityHostServiceDescriptorSnapshot? snapshot = services.GetService<SecurityHostServiceDescriptorSnapshot>();
        if (snapshot is not null)
        {
            foreach (ServiceDescriptor sd in snapshot.Descriptors)
            {
                Type? candidate = sd.ServiceType;
                if (candidate is null)
                {
                    continue;
                }

                if (typeof(DbContext).IsAssignableFrom(candidate)
                    && !candidate.IsAbstract
                    && !result.Contains(candidate))
                {
                    result.Add(candidate);
                }
                else if (candidate.IsGenericType
                    && candidate.GetGenericTypeDefinition() == typeof(DbContextOptions<>))
                {
                    Type ctxType = candidate.GetGenericArguments()[0];
                    if (typeof(DbContext).IsAssignableFrom(ctxType)
                        && !ctxType.IsAbstract
                        && !result.Contains(ctxType))
                    {
                        result.Add(ctxType);
                    }
                }
            }
        }

        return result;
    }

    private static Type? DiscoverUserManagerEntityType(IServiceProvider services)
    {
        SecurityHostServiceDescriptorSnapshot? snapshot = services.GetService<SecurityHostServiceDescriptorSnapshot>();
        if (snapshot is null)
        {
            return null;
        }

        foreach (ServiceDescriptor sd in snapshot.Descriptors)
        {
            Type? svc = sd.ServiceType;
            if (svc is not null
                && svc.IsGenericType
                && string.Equals(svc.Name, "UserManager`1", StringComparison.Ordinal)
                && svc.Namespace?.StartsWith("Microsoft.AspNetCore.Identity", StringComparison.Ordinal) == true)
            {
                return svc.GetGenericArguments()[0];
            }
        }

        return null;
    }

    private static List<IEntityType> DiscoverUserEntityTypes(IModel model, Type? registeredUserClrType)
    {
        List<IEntityType> matches = [];
        foreach (IEntityType entityType in model.GetEntityTypes())
        {
            Type clr = entityType.ClrType;
            if (registeredUserClrType is not null && clr == registeredUserClrType)
            {
                matches.Add(entityType);
                continue;
            }

            if (InheritsIdentityUser(clr))
            {
                matches.Add(entityType);
            }
        }

        return matches;
    }

    private static async Task<List<IEntityType>> DiscoverUserEntityTypesByIdentityMatchAsync(
        DbContext dbContext,
        IModel model,
        HashSet<string> identityTokens,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        List<IEntityType> matches = [];
        DbConnection conn = dbContext.Database.GetDbConnection();
        bool openedHere = conn.State != ConnectionState.Open;
        if (openedHere)
        {
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            foreach (IEntityType entityType in model.GetEntityTypes())
            {
                string? tableName = entityType.GetTableName();
                if (string.IsNullOrWhiteSpace(tableName))
                {
                    continue;
                }

                string? schemaName = entityType.GetSchema();
                StoreObjectIdentifier storeId = StoreObjectIdentifier.Table(tableName, schemaName);
                IKey? pk = entityType.FindPrimaryKey();
                if (pk is null || pk.Properties.Count == 0)
                {
                    continue;
                }

                HashSet<string> uniqueCols = new(
                    pk.Properties.Select(p => p.GetColumnName(storeId) ?? p.Name),
                    StringComparer.OrdinalIgnoreCase);
                foreach (IIndex idx in entityType.GetIndexes().Where(static i => i.IsUnique))
                {
                    foreach (IProperty prop in idx.Properties)
                    {
                        uniqueCols.Add(prop.GetColumnName(storeId) ?? prop.Name);
                    }
                }

                try
                {
                    List<Dictionary<string, object?>> rows = await ReadAllRowsAsync(
                            conn,
                            tableName,
                            schemaName,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (rows.Any(r => RowMatchesAnyIdentityToken(r, uniqueCols, identityTokens)))
                    {
                        matches.Add(entityType);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogDebug(
                        ex,
                        "[SecurityPersonaProtectionGuard] Could not inspect table '{Table}' during fallback user discovery: {Message}",
                        tableName,
                        ex.Message);
                }
            }
        }
        finally
        {
            if (openedHere && conn.State == ConnectionState.Open)
            {
                await conn.CloseAsync().ConfigureAwait(false);
            }
        }

        return matches;
    }

    private static bool InheritsIdentityUser(Type clrType)
    {
        Type? cur = clrType;
        while (cur is not null && cur != typeof(object))
        {
            if (cur.Namespace?.StartsWith("Microsoft.AspNetCore.Identity", StringComparison.Ordinal) == true)
            {
                string rawName = cur.Name;
                int genericTick = rawName.IndexOf('`');
                string simpleName = genericTick >= 0 ? rawName[..genericTick] : rawName;
                if (string.Equals(simpleName, "IdentityUser", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            cur = cur.BaseType;
        }

        return false;
    }

    private static async Task<List<Dictionary<string, object?>>> ReadAllRowsAsync(
        DbConnection conn,
        string tableName,
        string? schemaName,
        CancellationToken cancellationToken)
    {
        List<Dictionary<string, object?>> rows = [];
        SqlDialect dialect = DetectDialect(conn);
        string qualified = FormatQualifiedTable(schemaName, tableName, dialect);

        using DbCommand cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT * FROM {qualified}";
        using DbDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            Dictionary<string, object?> row = new(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < reader.FieldCount; i++)
            {
                string colName = reader.GetName(i);
                row[colName] = await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
                    ? null
                    : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }

    private static bool IsLogicalFailureEnvelope(string? body)
    {
        if (string.IsNullOrWhiteSpace(body) || !body.TrimStart().StartsWith('{'))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (doc.RootElement.TryGetProperty("isSuccess", out JsonElement isSuccess)
                && isSuccess.ValueKind == JsonValueKind.False)
            {
                return true;
            }

            if (doc.RootElement.TryGetProperty("success", out JsonElement success)
                && success.ValueKind == JsonValueKind.False)
            {
                return true;
            }
        }
        catch (JsonException ex)
        {
            NullLogger.Instance.LogDebug(
                ex,
                "[SecurityPersonaProtectionGuard] Non-JSON canary response body: {Message}",
                ex.Message);
        }

        return false;
    }

    private static string NormalizeTableName(string tableName)
    {
        string trimmed = tableName.Trim().Trim('"', '[', ']', '`');
        int dot = trimmed.LastIndexOf('.');
        return dot >= 0 ? trimmed[(dot + 1)..].Trim('"', '[', ']', '`') : trimmed;
    }

    private enum SqlDialect
    {
        AnsiQuoted,
        SqlServer,
        MySql
    }

    private static SqlDialect DetectDialect(DbConnection conn)
    {
        string typeName = conn.GetType().Name;
        if (typeName.Contains("SqlConnection", StringComparison.OrdinalIgnoreCase)
            && !typeName.Contains("Sqlite", StringComparison.OrdinalIgnoreCase)
            && !typeName.Contains("MySql", StringComparison.OrdinalIgnoreCase))
        {
            return SqlDialect.SqlServer;
        }

        if (typeName.Contains("MySql", StringComparison.OrdinalIgnoreCase))
        {
            return SqlDialect.MySql;
        }

        return SqlDialect.AnsiQuoted;
    }

    private static string QuoteIdent(string ident, SqlDialect dialect)
        => dialect switch
        {
            SqlDialect.SqlServer => $"[{ident.Replace("]", "]]", StringComparison.Ordinal)}]",
            SqlDialect.MySql => $"`{ident.Replace("`", "``", StringComparison.Ordinal)}`",
            _ => $"\"{ident.Replace("\"", "\"\"", StringComparison.Ordinal)}\""
        };

    private static string FormatQualifiedTable(string? schema, string table, SqlDialect dialect)
        => string.IsNullOrWhiteSpace(schema)
            ? QuoteIdent(table, dialect)
            : $"{QuoteIdent(schema, dialect)}.{QuoteIdent(table, dialect)}";

    private static void AddParameter(DbCommand cmd, string name, object? value)
    {
        DbParameter p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }
}
