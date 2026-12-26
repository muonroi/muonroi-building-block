using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Metadata;
using Muonroi.SecurityTesting.Hosting;
using Muonroi.SecurityTesting.Options;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Generic, zero-hardcoded-name persona protection guard for security audits:
/// <list type="number">
/// <item>
/// <strong>Pre-request protection (<c>WouldDestroyPersona</c>):</strong> Discovers user/persona tables and rows
/// structurally from EF Core <see cref="IModel"/> (<c>IdentityUser&lt;&gt;</c>, <c>UserManager&lt;TUser&gt;</c>,
/// or PK/unique-index match against authenticated persona identities), snapshots each persona row plus its
/// referencing FK child rows, and blocks mutating requests whose route, query, or JSON body values aim at a
/// protected persona's primary key or unique column values (substituting a disposable row when available or
/// recording <c>NotEvaluated</c> with reason <see cref="WouldDestroyPersonaReason"/>).
/// </item>
/// <item>
/// <strong>Canary &amp; snapshot restoration (<c>PersonaLost</c>):</strong> Captures one working authenticated
/// <c>GET</c> request per persona at audit start, re-verifies after successful mutating requests that touch a
/// user table and at the end of each audit phase, restores deleted/mutated persona rows (and referencing FK child
/// rows) from the startup snapshot if any canary fails, and marks verdicts since the last good canary as
/// <c>NotEvaluated</c> with reason <see cref="PersonaLostReason"/>.
/// </item>
/// </list>
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class SecurityPersonaProtectionGuard
{
    /// <summary>Canonical oracle reason emitted when a mutating probe would target a protected persona row.</summary>
    public const string WouldDestroyPersonaReason = "WouldDestroyPersona";

    /// <summary>Canonical oracle reason emitted when a persona canary fails and verdicts since the last good canary are invalidated.</summary>
    public const string PersonaLostReason = "PersonaLost";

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
        string? SchemaName,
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

    private readonly object _sync = new();
    private readonly HashSet<string> _userTableNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _userEntityTypeNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _userKeyAndUniqueColumnNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _protectedUniqueStringValues = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _protectedPrimaryKeyValues = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SnapshottedRow> _parentRowSnapshots = [];
    private readonly List<SnapshottedRow> _childRowSnapshots = [];
    private readonly Dictionary<SecurityPersonaDescriptor, PersonaCanaryEntry> _canaries = [];
    private readonly ConcurrentDictionary<string, SecurityOracleVerificationRecord> _guardOracleRecords =
        new(StringComparer.OrdinalIgnoreCase);

    private int _lastGoodOracleCount;
    private int _lastGoodFindingCount;

    /// <summary>Gets the discovered user/persona table names (parent + referencing FK child tables).</summary>
    public IReadOnlyCollection<string> UserTableNames
    {
        get
        {
            lock (_sync)
            {
                return [.. _userTableNames];
            }
        }
    }

    /// <summary>Gets the number of snapshotted persona parent + child rows held for restoration.</summary>
    public int SnapshottedRowCount
    {
        get
        {
            lock (_sync)
            {
                return _parentRowSnapshots.Count + _childRowSnapshots.Count;
            }
        }
    }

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

    /// <summary>Gets all <c>WouldDestroyPersona</c> and <c>PersonaLost</c> oracle records emitted by this guard.</summary>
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
    /// Initializes persona row snapshots and working per-persona canary requests at the start of an audit.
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
            "[SecurityPersonaProtectionGuard] Initialized: UserTables={UserTableCount}, SnapshottedRows={RowCount}, ProtectedUniqueValues={UniqueCount}, ProtectedPkValues={PkCount}, Canaries={CanaryCount}.",
            guard.UserTableNames.Count,
            guard.SnapshottedRowCount,
            guard._protectedUniqueStringValues.Count,
            guard._protectedPrimaryKeyValues.Count,
            guard.CapturedCanaryCount);

        return guard;
    }

    /// <summary>
    /// Updates the last-known-good oracle/finding indices after a clean phase boundary or startup.
    /// </summary>
    public void MarkGoodCheckpoint(int oracleCount, int findingCount)
    {
        lock (_sync)
        {
            _lastGoodOracleCount = Math.Max(0, oracleCount);
            _lastGoodFindingCount = Math.Max(0, findingCount);
        }
    }

    /// <summary>
    /// Registers an additional working GET canary for <paramref name="persona"/> if none was captured yet.
    /// </summary>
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
    /// Returns <see langword="true"/> if any table name in <paramref name="writtenTables"/> matches a discovered
    /// user/persona table (or its referencing FK child tables).
    /// </summary>
    public bool TouchesUserTable(IEnumerable<string>? writtenTables)
    {
        if (writtenTables is null)
        {
            return false;
        }

        lock (_sync)
        {
            if (_userTableNames.Count == 0)
            {
                return false;
            }

            foreach (string table in writtenTables)
            {
                if (string.IsNullOrWhiteSpace(table))
                {
                    continue;
                }

                string normalized = NormalizeTableName(table);
                if (_userTableNames.Contains(normalized))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Checks whether a mutating HTTP request (<c>DELETE</c>, <c>PUT</c>, <c>PATCH</c>, <c>POST</c>) aims at any
    /// protected persona's primary key or unique column values across route segments, query parameters, and JSON body.
    /// When matched, records <c>NotEvaluated</c> (<see cref="WouldDestroyPersonaReason"/>) and returns <see langword="true"/>.
    /// </summary>
    public bool ShouldBlockMutatingRequest(
        HttpRequestMessage request,
        string? endpointId,
        string ruleId,
        string persona,
        string? rawJsonBodyHint = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!IsMutatingMethod(request.Method))
        {
            return false;
        }

        bool hasProtectedValues;
        lock (_sync)
        {
            hasProtectedValues = _protectedUniqueStringValues.Count > 0 || _protectedPrimaryKeyValues.Count > 0;
        }

        if (!hasProtectedValues)
        {
            return false;
        }

        bool isDelete = request.Method == HttpMethod.Delete;
        bool isUserTargetedEndpoint = IsUserTargetedEndpoint(endpointId, request.RequestUri);

        if (TryFindMatchedPersonaValue(request, rawJsonBodyHint, isDelete, isUserTargetedEndpoint, out string? matchedValue, out string? matchLocation))
        {
            string effectiveEndpoint = !string.IsNullOrWhiteSpace(endpointId)
                ? endpointId.Trim()
                : $"{request.Method.Method} {request.RequestUri?.AbsolutePath ?? "/"}";
            string effectiveRule = string.IsNullOrWhiteSpace(ruleId) ? "MSEC000" : ruleId.Trim();
            string key = $"{effectiveRule}|{effectiveEndpoint}|{matchedValue}";

            SecurityOracleVerificationRecord record = new(
                RuleId: effectiveRule,
                Persona: string.IsNullOrWhiteSpace(persona) ? "Unknown" : persona.Trim(),
                EndpointId: effectiveEndpoint,
                Outcome: "NotEvaluated",
                StatusCode: 0,
                Reason: WouldDestroyPersonaReason,
                Details: $"MatchedPersonaValue={matchedValue}; Location={matchLocation}; Method={request.Method.Method}");
            _guardOracleRecords.TryAdd(key, record);

            (logger ?? NullLogger.Instance).LogWarning(
                "[SecurityPersonaProtectionGuard] Blocked mutating probe ({RuleId}) on '{EndpointId}' ({Persona}) targeting protected persona value '{Value}' at {Location} -> NotEvaluated ({Reason}).",
                effectiveRule,
                effectiveEndpoint,
                persona,
                matchedValue,
                matchLocation,
                WouldDestroyPersonaReason);

            return true;
        }

        return false;
    }

    /// <summary>
    /// Re-sends every captured per-persona canary request. If any canary fails (non-2xx or structured error envelope),
    /// restores all snapshotted persona rows (and referencing FK child rows) from the startup snapshot and converts
    /// all verdicts recorded since the last good canary to <c>NotEvaluated</c> (<see cref="PersonaLostReason"/>).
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
            restoredRows = await RestorePersonaSnapshotAsync(hostContext.Services, effectiveLogger, cancellationToken)
                .ConfigureAwait(false);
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

    private static bool IsTerminalInfrastructureReason(string? reason)
        => string.Equals(reason, SecurityEndpointTimeoutGuard.RequestTimedOutReason, StringComparison.OrdinalIgnoreCase)
           || string.Equals(reason, SecurityEndpointTimeoutGuard.OutboundEscapedReason, StringComparison.OrdinalIgnoreCase)
           || string.Equals(reason, RuntimeFailureClassifier.DependencyBlockedByScanReason, StringComparison.OrdinalIgnoreCase)
           || string.Equals(reason, WouldDestroyPersonaReason, StringComparison.OrdinalIgnoreCase)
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

        // Prioritize any endpoint that already succeeded as a fast canary for an earlier persona,
        // and avoid re-probing endpoints that already timed out during startup canary discovery.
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

                // Structural fallback for non-Identity apps: scan entity types that have unique indexes/PKs
                // matching authenticated persona identity tokens.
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
                    await SnapshotUserEntityAndChildrenAsync(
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

    private async Task SnapshotUserEntityAndChildrenAsync(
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
                string col = prop.GetColumnName(storeId) ?? prop.Name;
                uniqueCols.Add(col);
            }
        }

        foreach (IKey altKey in userEntity.GetKeys())
        {
            foreach (IProperty prop in altKey.Properties)
            {
                string col = prop.GetColumnName(storeId) ?? prop.Name;
                uniqueCols.Add(col);
            }
        }

        lock (_sync)
        {
            _userTableNames.Add(NormalizeTableName(tableName));
            _userEntityTypeNames.Add(userEntity.ClrType.Name);
            foreach (string col in uniqueCols)
            {
                _userKeyAndUniqueColumnNames.Add(col);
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
            // header auth where identity tokens were not present in JWT), protect ALL existing seed user rows
            // so startup users are never deleted.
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

            HashSet<string> protectedSinglePkStrings = new(StringComparer.OrdinalIgnoreCase);

            foreach (Dictionary<string, object?> row in matchedPersonaRows)
            {
                List<string> cols = [.. row.Keys];
                List<object?> vals = [.. cols.Select(c => row[c])];
                List<object?> pkVals = [.. pkCols.Select(c => row.TryGetValue(c, out object? v) ? v : null)];

                SnapshottedRow snapshot = new(
                    dbContextType,
                    tableName,
                    schemaName,
                    hasIdentityPk,
                    cols,
                    vals,
                    pkCols,
                    pkVals);

                lock (_sync)
                {
                    _parentRowSnapshots.Add(snapshot);
                    foreach (object? pkVal in pkVals)
                    {
                        string? str = ConvertKeyValueToString(pkVal);
                        if (!string.IsNullOrWhiteSpace(str))
                        {
                            _protectedPrimaryKeyValues.Add(str);
                            protectedSinglePkStrings.Add(str);
                            if (IsUnambiguousUniqueString(str))
                            {
                                _protectedUniqueStringValues.Add(str);
                            }
                        }
                    }

                    foreach (string uniqueCol in uniqueCols)
                    {
                        if (!row.TryGetValue(uniqueCol, out object? rawVal))
                        {
                            continue;
                        }

                        string? str = ConvertKeyValueToString(rawVal);
                        if (!string.IsNullOrWhiteSpace(str) && IsUnambiguousUniqueString(str))
                        {
                            _protectedUniqueStringValues.Add(str);
                        }
                    }
                }
            }

            // Snapshot immediate referencing FK child tables (e.g., AspNetUserRoles, AspNetUserClaims, preferences)
            // discovered generically from EF Core IModel.GetReferencingForeignKeys().
            if (pkCols.Count == 1 && protectedSinglePkStrings.Count > 0)
            {
                foreach (IForeignKey fk in userEntity.GetReferencingForeignKeys())
                {
                    if (fk.Properties.Count != 1)
                    {
                        continue;
                    }

                    IEntityType childEntity = fk.DeclaringEntityType;
                    string? childTable = childEntity.GetTableName();
                    if (string.IsNullOrWhiteSpace(childTable)
                        || string.Equals(childTable, tableName, StringComparison.OrdinalIgnoreCase))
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

                    lock (_sync)
                    {
                        _userTableNames.Add(NormalizeTableName(childTable));
                    }

                    try
                    {
                        List<Dictionary<string, object?>> childRows = await ReadAllRowsAsync(
                                conn,
                                childTable,
                                childSchema,
                                cancellationToken)
                            .ConfigureAwait(false);

                        foreach (Dictionary<string, object?> childRow in childRows)
                        {
                            if (!childRow.TryGetValue(fkColName, out object? fkVal))
                            {
                                continue;
                            }

                            string? fkStr = ConvertKeyValueToString(fkVal);
                            if (string.IsNullOrWhiteSpace(fkStr) || !protectedSinglePkStrings.Contains(fkStr))
                            {
                                continue;
                            }

                            List<string> cCols = [.. childRow.Keys];
                            List<object?> cVals = [.. cCols.Select(c => childRow[c])];
                            List<object?> cPkVals = [.. childPkCols.Select(c => childRow.TryGetValue(c, out object? v) ? v : null)];

                            lock (_sync)
                            {
                                _childRowSnapshots.Add(new SnapshottedRow(
                                    dbContextType,
                                    childTable,
                                    childSchema,
                                    childIdentityPk,
                                    cCols,
                                    cVals,
                                    childPkCols,
                                    cPkVals));
                            }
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
        finally
        {
            if (openedHere && conn.State == ConnectionState.Open)
            {
                await conn.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<int> RestorePersonaSnapshotAsync(
        IServiceProvider rootServices,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        List<SnapshottedRow> parents;
        List<SnapshottedRow> children;
        lock (_sync)
        {
            parents = [.. _parentRowSnapshots];
            children = [.. _childRowSnapshots];
        }

        if (parents.Count == 0 && children.Count == 0)
        {
            return 0;
        }

        IServiceScopeFactory? scopeFactory = rootServices.GetService<IServiceScopeFactory>();
        if (scopeFactory is null)
        {
            return 0;
        }

        int restoredCount = 0;
        IEnumerable<IGrouping<Type, SnapshottedRow>> allByContext = parents.Concat(children)
            .GroupBy(static r => r.DbContextType);

        foreach (IGrouping<Type, SnapshottedRow> group in allByContext)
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
                    foreach (SnapshottedRow row in group)
                    {
                        bool restored = await UpsertSnapshottedRowAsync(conn, dialect, row, logger, cancellationToken)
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
                    "[SecurityPersonaProtectionGuard] Failed restoring persona snapshot on DbContext '{DbContextType}': {Message}",
                    group.Key.Name,
                    ex.Message);
            }
        }

        return restoredCount;
    }

    private static async Task<bool> UpsertSnapshottedRowAsync(
        DbConnection conn,
        SqlDialect dialect,
        SnapshottedRow row,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            string qualifiedTable = FormatQualifiedTable(row.SchemaName, row.TableName, dialect);
            bool exists;

            using (DbCommand checkCmd = conn.CreateCommand())
            {
                List<string> whereParts = [];
                for (int i = 0; i < row.PrimaryKeyColumnNames.Count; i++)
                {
                    string paramName = $"@pk{i}";
                    whereParts.Add($"{QuoteIdent(row.PrimaryKeyColumnNames[i], dialect)} = {paramName}");
                    AddParameter(checkCmd, paramName, row.PrimaryKeyValues[i]);
                }

                checkCmd.CommandText = $"SELECT COUNT(1) FROM {qualifiedTable} WHERE {string.Join(" AND ", whereParts)}";
                object? scalar = await checkCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                exists = scalar is not null && Convert.ToInt64(scalar, CultureInfo.InvariantCulture) > 0;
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
                    return false;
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
                return true;
            }
            else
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

                string insertSql = $"INSERT INTO {qualifiedTable} ({string.Join(", ", quotedCols)}) VALUES ({string.Join(", ", paramNames)})";
                if (dialect == SqlDialect.SqlServer && row.HasIdentityPrimaryKey)
                {
                    insertSql = $"SET IDENTITY_INSERT {qualifiedTable} ON; {insertSql}; SET IDENTITY_INSERT {qualifiedTable} OFF;";
                }

                insertCmd.CommandText = insertSql;
                _ = await insertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(
                ex,
                "[SecurityPersonaProtectionGuard] Failed upserting snapshotted row in '{TableName}': {Message}",
                row.TableName,
                ex.Message);
            return false;
        }
    }

    private bool TryFindMatchedPersonaValue(
        HttpRequestMessage request,
        string? rawJsonBodyHint,
        bool isDelete,
        bool isUserTargetedEndpoint,
        out string? matchedValue,
        out string? matchLocation)
    {
        matchedValue = null;
        matchLocation = null;

        Uri? uri = request.RequestUri;
        if (uri is not null)
        {
            string pathAndQuery = uri.IsAbsoluteUri ? uri.PathAndQuery : uri.OriginalString;
            string[] split = pathAndQuery.Split('?', 2);
            string path = split[0];
            string query = split.Length > 1 ? split[1] : string.Empty;

            // 1. Route segments
            string[] segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < segments.Length; i++)
            {
                string decoded = Uri.UnescapeDataString(segments[i]).Trim();
                if (MatchesProtectedValue(decoded, keyName: null, allowPrimaryKeyMatch: isDelete || isUserTargetedEndpoint))
                {
                    matchedValue = decoded;
                    matchLocation = $"route[{i}]";
                    return true;
                }
            }

            // 2. Query string parameters
            if (!string.IsNullOrWhiteSpace(query))
            {
                foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] kv = pair.Split('=', 2);
                    string key = Uri.UnescapeDataString(kv[0]).Trim();
                    string val = kv.Length > 1 ? Uri.UnescapeDataString(kv[1]).Trim() : string.Empty;
                    bool allowPk = isDelete || isUserTargetedEndpoint || IsUserKeyParameterName(key);
                    if (MatchesProtectedValue(val, key, allowPk))
                    {
                        matchedValue = val;
                        matchLocation = $"query:{key}";
                        return true;
                    }
                }
            }
        }

        // 3. JSON body values
        string? jsonBody = rawJsonBodyHint;
        if (jsonBody is null && request.Content is StringContent sc)
        {
            try
            {
                jsonBody = sc.ReadAsStringAsync().GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[SecurityPersonaProtectionGuard] Could not inspect StringContent body for persona protection: {Message}",
                    ex.Message);
            }
        }

        if (!string.IsNullOrWhiteSpace(jsonBody) && jsonBody.TrimStart().StartsWith('{'))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(jsonBody);
                if (TryFindMatchInJsonElement(
                        doc.RootElement,
                        parentKey: null,
                        isDelete,
                        isUserTargetedEndpoint,
                        out matchedValue,
                        out matchLocation))
                {
                    return true;
                }
            }
            catch (JsonException ex)
            {
                NullLogger.Instance.LogDebug(
                    ex,
                    "[SecurityPersonaProtectionGuard] Skipping non-JSON body during persona check: {Message}",
                    ex.Message);
            }
        }

        return false;
    }

    private bool TryFindMatchInJsonElement(
        JsonElement element,
        string? parentKey,
        bool isDelete,
        bool isUserTargetedEndpoint,
        out string? matchedValue,
        out string? matchLocation)
    {
        matchedValue = null;
        matchLocation = null;

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    if (TryFindMatchInJsonElement(
                            prop.Value,
                            prop.Name,
                            isDelete,
                            isUserTargetedEndpoint,
                            out matchedValue,
                            out matchLocation))
                    {
                        return true;
                    }
                }

                break;

            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    if (TryFindMatchInJsonElement(
                            item,
                            parentKey,
                            isDelete,
                            isUserTargetedEndpoint,
                            out matchedValue,
                            out matchLocation))
                    {
                        return true;
                    }
                }

                break;

            case JsonValueKind.String:
                string? sVal = element.GetString()?.Trim();
                bool allowPkStr = isDelete || isUserTargetedEndpoint || IsUserKeyParameterName(parentKey);
                if (!string.IsNullOrWhiteSpace(sVal) && MatchesProtectedValue(sVal, parentKey, allowPkStr))
                {
                    matchedValue = sVal;
                    matchLocation = $"body:{parentKey ?? "$"}";
                    return true;
                }

                break;

            case JsonValueKind.Number:
                string numStr = element.GetRawText().Trim();
                bool allowPkNum = isDelete || isUserTargetedEndpoint || IsUserKeyParameterName(parentKey);
                if (MatchesProtectedValue(numStr, parentKey, allowPkNum))
                {
                    matchedValue = numStr;
                    matchLocation = $"body:{parentKey ?? "$"}";
                    return true;
                }

                break;
        }

        return false;
    }

    private bool MatchesProtectedValue(string? value, string? keyName, bool allowPrimaryKeyMatch)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string trimmed = value.Trim();
        lock (_sync)
        {
            if (_protectedUniqueStringValues.Contains(trimmed))
            {
                return true;
            }

            if (allowPrimaryKeyMatch && _protectedPrimaryKeyValues.Contains(trimmed))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(keyName)
                && _userKeyAndUniqueColumnNames.Contains(keyName.Trim())
                && _protectedPrimaryKeyValues.Contains(trimmed))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsUserTargetedEndpoint(string? endpointId, Uri? requestUri)
    {
        string target = !string.IsNullOrWhiteSpace(endpointId)
            ? endpointId
            : (requestUri?.IsAbsoluteUri == true ? requestUri.AbsolutePath : (requestUri?.OriginalString ?? string.Empty));
        if (string.IsNullOrWhiteSpace(target))
        {
            return false;
        }

        string[] segments = target.Split(['/', ' ', '-', '_', '?'], StringSplitOptions.RemoveEmptyEntries);
        lock (_sync)
        {
            foreach (string seg in segments)
            {
                string singular = seg.EndsWith("s", StringComparison.OrdinalIgnoreCase) && seg.Length > 3
                    ? seg[..^1]
                    : seg;

                foreach (string entityName in _userEntityTypeNames)
                {
                    if (entityName.Contains(singular, StringComparison.OrdinalIgnoreCase) && singular.Length >= 4)
                    {
                        return true;
                    }
                }

                foreach (string tableName in _userTableNames)
                {
                    if (tableName.Contains(singular, StringComparison.OrdinalIgnoreCase) && singular.Length >= 4)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private bool IsUserKeyParameterName(string? keyName)
    {
        if (string.IsNullOrWhiteSpace(keyName))
        {
            return false;
        }

        string normalized = keyName.Trim();
        lock (_sync)
        {
            if (_userKeyAndUniqueColumnNames.Contains(normalized))
            {
                return true;
            }

            foreach (string entityName in _userEntityTypeNames)
            {
                if (normalized.Equals(entityName + "Id", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return normalized.Equals("userId", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("targetUserId", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMutatingMethod(HttpMethod method)
        => method == HttpMethod.Delete
           || method == HttpMethod.Put
           || method == HttpMethod.Patch
           || method == HttpMethod.Post;

    private static bool IsUnambiguousUniqueString(string value)
    {
        if (value.Length < 3)
        {
            return false;
        }

        // Pure small integers (e.g. 0..999) are matched only via PK/user-targeted context so unrelated
        // numeric fields like pageSize=1 or quantity=1 are never false-blocked.
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num)
            && num >= 0 && num < 1000)
        {
            return false;
        }

        return true;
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
            if (cur.Namespace?.StartsWith("Microsoft.AspNetCore.Identity", StringComparison.Ordinal) == true
                && cur.Name.StartsWith("IdentityUser", StringComparison.Ordinal))
            {
                return true;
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
