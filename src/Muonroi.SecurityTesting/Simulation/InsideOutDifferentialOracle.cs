using System.Collections;
using System.Diagnostics;
using Muonroi.SecurityTesting.Internal;
using Muonroi.SecurityTesting.Options;

namespace Muonroi.SecurityTesting.Simulation;

/// <summary>
/// Deep runtime simulation module (<c>MSEC304</c>) implementing Inside-Out differential and REST contract checks:
/// <list type="number">
/// <item><description>Safe-Method Side-Effect Verification: detects <c>GET</c> endpoints that insert, delete, or mutate EF Core database rows (<c>CWE-650</c>).</description></item>
/// <item><description>Error Envelope &amp; Stack-Trace Leakage Verification: detects non-Development HTTP <c>500</c> responses exposing raw CLR stack traces (<c>CWE-209</c>).</description></item>
/// <item><description>Opt-in Strict REST Contract Checks: when <see cref="MuonroiSecurityTestOptions.EnableStrictRestContractChecks"/> is enabled, flags <c>4xx</c>/<c>5xx</c> responses missing a JSON or ProblemDetails content type.</description></item>
/// </list>
/// </summary>
/// <param name="options">Optional security test options governing opt-in strict REST contract checks.</param>
/// <param name="logger">Optional structured logger.</param>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001", Justification = "Standalone OSS SecurityTesting package uses standard .NET argument validation and SecurityAuditFailedException.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003", Justification = "Standalone OSS SecurityTesting package uses Microsoft.Extensions.Logging.ILogger directly with zero Muonroi.Logging dependency.")]
public sealed class InsideOutDifferentialOracle(
    MuonroiSecurityTestOptions? options = null,
    ILogger<InsideOutDifferentialOracle>? logger = null) : ISecurityDeepSimulationModule
{
    internal const string EnvironmentHealthGapsPropertyKey = "Muonroi.SecurityTesting.EnvironmentHealthGaps";

    private const string NonExistentGuidId = "00000000-0000-0000-0000-000000000000";
    private const string MalformedJsonPayload = "{\"broken\": [1, 2, ";

    private static readonly Regex RoutePlaceholderRegex = new(
        @"\{(\*{1,2})?([^}:?*=]+)(?::([^}?=]+))?(\?)?(?:=[^}]+)?\}",
        RegexOptions.Compiled);

    private static readonly MethodInfo? DbContextSetGenericMethod = typeof(DbContext)
        .GetMethods(BindingFlags.Public | BindingFlags.Instance)
        .FirstOrDefault(static m =>
            string.Equals(m.Name, nameof(DbContext.Set), StringComparison.Ordinal)
            && m.IsGenericMethodDefinition
            && m.GetParameters().Length == 0);

    private static readonly MethodInfo? AsNoTrackingGenericMethod = typeof(EntityFrameworkQueryableExtensions)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .FirstOrDefault(static m =>
            string.Equals(m.Name, nameof(EntityFrameworkQueryableExtensions.AsNoTracking), StringComparison.Ordinal)
            && m.IsGenericMethodDefinition
            && m.GetParameters().Length == 1);

    private static readonly MethodInfo? IgnoreQueryFiltersGenericMethod = typeof(EntityFrameworkQueryableExtensions)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .FirstOrDefault(static m =>
            string.Equals(m.Name, nameof(EntityFrameworkQueryableExtensions.IgnoreQueryFilters), StringComparison.Ordinal)
            && m.IsGenericMethodDefinition
            && m.GetParameters().Length == 1);

    /// <inheritdoc />
    public string Name => nameof(InsideOutDifferentialOracle);

    /// <inheritdoc />
    public async Task<SecurityDeepSimulationModuleResult> ExecuteAsync(
        SecurityScenarioContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        MuonroiSecurityTestOptions effectiveOptions = options
            ?? context.HostContext.Services.GetService<MuonroiSecurityTestOptions>()
            ?? new MuonroiSecurityTestOptions();

        ILogger effectiveLogger = logger
            ?? context.HostContext.Services.GetService<ILogger<InsideOutDifferentialOracle>>()
            ?? (ILogger)NullLogger<InsideOutDifferentialOracle>.Instance;

        string environmentName = context.HostContext.Services.GetService<IHostEnvironment>()?.EnvironmentName
            ?? context.Graph.Posture.EnvironmentName
            ?? "Production";
        bool isDevelopment = string.Equals(environmentName, "Development", StringComparison.OrdinalIgnoreCase);
        IReadOnlyList<string>? environmentHealthGaps = ExtractEnvironmentHealthGaps(context.HostContext.Properties);

        IReadOnlyList<Type> dbContextTypes = DiscoverDbContextTypes(context);
        WriteSinkRunTracker writeSinkTracker = WriteSinkRunTracker.FromServices(
            context.HostContext.Services,
            effectiveOptions);
        using ScopedEfSqlAuditListener sqlListener = ScopedEfSqlAuditListener.ForHost(
            context.HostContext.Services);
        List<MSecurityFinding> findings = [];
        List<SecurityOracleVerificationRecord> oracleVerifications = [];
        List<PendingGetSideEffectObservation> pendingGetSideEffects = [];
        HashSet<string> reportedStackTraceEndpoints = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> reportedStrictRestEndpoints = new(StringComparer.OrdinalIgnoreCase);
        int probesExecuted = 0;

        foreach (MApiSecurityEndpointNode endpoint in context.Graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
            {
                continue;
            }

            // Skip SignalR Hub / WebSocket transport routes (non-REST protocol endpoints).
            if (IsSignalRHubRoute(endpoint.Transport.RouteTemplate))
            {
                continue;
            }

            string verb = endpoint.Transport.HttpMethod;
            bool isGet = string.Equals(verb, "GET", StringComparison.OrdinalIgnoreCase);
            bool hasRoutePlaceholders = RoutePlaceholderRegex.IsMatch(endpoint.Transport.RouteTemplate ?? string.Empty);
            bool isFormOrMultipart = endpoint.Transport.Parameters.Any(static p =>
                string.Equals(p.Source, "Form", StringComparison.OrdinalIgnoreCase)
                || p.TypeName.Contains("IFormFile", StringComparison.OrdinalIgnoreCase));
            bool isBodyVerb = string.Equals(verb, "POST", StringComparison.OrdinalIgnoreCase)
                || string.Equals(verb, "PUT", StringComparison.OrdinalIgnoreCase)
                || string.Equals(verb, "PATCH", StringComparison.OrdinalIgnoreCase);

            // 1. Safe-Method Side-Effect Verification for GET endpoints
            if (isGet)
            {
                string probeUrl = BuildProbeUrl(endpoint, useNonExistentId: false);
                Dictionary<string, EntityTableSnapshot> beforeSnapshot = dbContextTypes.Count > 0
                    ? CaptureDbSnapshot(context.HostContext.Services, dbContextTypes, effectiveLogger, writeSinkTracker)
                    : [];

                try
                {
                    using HttpRequestMessage request = await CreateRequestAsync(
                            context,
                            HttpMethod.Get,
                            probeUrl,
                            endpoint,
                            jsonBody: null,
                            cancellationToken)
                        .ConfigureAwait(false);

                    HttpResponseMessage? maybeResponse;
                    bool timedOut;
                    List<ObservedSqlCommand> capturedSql;
                    string? probeTraceId;
                    using (Activity probeActivity = new Activity("Muonroi.InsideOut.SafeGet")
                        .SetIdFormat(ActivityIdFormat.W3C)
                        .Start())
                    {
                        probeTraceId = probeActivity.TraceId != default
                            ? probeActivity.TraceId.ToString()
                            : null;
                        if (!string.IsNullOrWhiteSpace(probeActivity.Id)
                            && !request.Headers.Contains("traceparent"))
                        {
                            request.Headers.TryAddWithoutValidation("traceparent", probeActivity.Id);
                        }

                        // GAP 123-1: Strict per-request SQL attribution (allowFallbackAcrossThreads: false +
                        // W3C traceparent/TraceId binding) so background/hosted-service SQL running concurrently
                        // never bleeds into this GET probe while handler SQL across TestServer/Kestrel IS attributed.
                        using (sqlListener.BeginCapture(out capturedSql, allowFallbackAcrossThreads: false))
                        {
                            (maybeResponse, timedOut) = await SecurityEndpointTimeoutGuard
                                .SendAsync(
                                    context.Client,
                                    request,
                                    context.HostContext,
                                    endpoint.EndpointId,
                                    MSecurityRuleIds.MSEC304,
                                    "AuthorizedOwner",
                                    timeoutOverride: null,
                                    outerCancellationToken: cancellationToken,
                                    logger: effectiveLogger)
                                .ConfigureAwait(false);
                        }
                    }

                    if (timedOut || maybeResponse is null)
                    {
                        continue;
                    }

                    using HttpResponseMessage response = maybeResponse;

                    probesExecuted++;
                    string responseBody = await response.Content
                        .ReadAsStringAsync(cancellationToken)
                        .ConfigureAwait(false);

                    int statusCode = (int)response.StatusCode;
                    bool refusedBeforeHandler = statusCode is 401 or 403
                        || (statusCode == 404
                            && !capturedSql.Any(static c => string.Equals(c.Operation, "SELECT", StringComparison.OrdinalIgnoreCase)));
                    _ = writeSinkTracker.RecordCommandsAndObserve(
                        endpointKey: endpoint.EndpointId,
                        callerKey: "AuthorizedOwner",
                        succeeded: response.IsSuccessStatusCode,
                        refusedBeforeHandler: refusedBeforeHandler,
                        commands: capturedSql);

                    List<EntitySnapshotChange> dbChanges = [];
                    if (dbContextTypes.Count > 0)
                    {
                        Dictionary<string, EntityTableSnapshot> afterSnapshot = CaptureDbSnapshot(
                            context.HostContext.Services,
                            dbContextTypes,
                            effectiveLogger,
                            writeSinkTracker);

                        dbChanges = DiffSnapshots(beforeSnapshot, afterSnapshot);
                    }

                    bool hasAttributedMutatingSql = capturedSql.Any(IsAttributedMutatingSqlCommand);
                    if (dbChanges.Count > 0 || hasAttributedMutatingSql)
                    {
                        pendingGetSideEffects.Add(new PendingGetSideEffectObservation(
                            endpoint,
                            probeUrl,
                            statusCode,
                            probeTraceId,
                            dbChanges,
                            capturedSql));
                    }

                    EvaluateErrorEnvelopeAndContract(
                        endpoint,
                        probeKind: "SafeGet",
                        probeUrl,
                        response,
                        responseBody,
                        isDevelopment,
                        environmentName,
                        effectiveOptions.EnableStrictRestContractChecks,
                        environmentHealthGaps,
                        effectiveLogger,
                        findings,
                        reportedStackTraceEndpoints,
                        reportedStrictRestEndpoints);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    effectiveLogger.LogWarning(
                        ex,
                        "[InsideOutDifferentialOracle] GET side-effect probe failed for {EndpointId} ({ProbeUrl}): {Message}",
                        endpoint.EndpointId,
                        probeUrl,
                        ex.Message);
                }
            }

            // 2a. Non-existent ID probe (00000000-0000-0000-0000-000000000000) for parameterized routes
            // Skip multipart/form upload endpoints where sending application/json {} only yields expected HTTP 415.
            if (hasRoutePlaceholders && !isFormOrMultipart && !SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
            {
                string nonExistentUrl = BuildProbeUrl(endpoint, useNonExistentId: true);
                string? body = isBodyVerb ? "{}" : null;

                try
                {
                    using HttpRequestMessage request = await CreateRequestAsync(
                            context,
                            new HttpMethod(verb),
                            nonExistentUrl,
                            endpoint,
                            body,
                            cancellationToken)
                        .ConfigureAwait(false);

                    (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                        .SendAsync(
                            context.Client,
                            request,
                            context.HostContext,
                            endpoint.EndpointId,
                            MSecurityRuleIds.MSEC304,
                            "AuthorizedOwner",
                            timeoutOverride: null,
                            outerCancellationToken: cancellationToken,
                            logger: effectiveLogger)
                        .ConfigureAwait(false);

                    if (timedOut || maybeResponse is null)
                    {
                        continue;
                    }

                    using HttpResponseMessage response = maybeResponse;

                    probesExecuted++;
                    string responseBody = await response.Content
                        .ReadAsStringAsync(cancellationToken)
                        .ConfigureAwait(false);

                    EvaluateErrorEnvelopeAndContract(
                        endpoint,
                        probeKind: "NonExistentId",
                        nonExistentUrl,
                        response,
                        responseBody,
                        isDevelopment,
                        environmentName,
                        effectiveOptions.EnableStrictRestContractChecks,
                        environmentHealthGaps,
                        effectiveLogger,
                        findings,
                        reportedStackTraceEndpoints,
                        reportedStrictRestEndpoints);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    effectiveLogger.LogWarning(
                        ex,
                        "[InsideOutDifferentialOracle] Non-existent ID probe failed for {EndpointId} ({ProbeUrl}): {Message}",
                        endpoint.EndpointId,
                        nonExistentUrl,
                        ex.Message);
                }
            }

            // 2b. Malformed JSON probe for body-bearing endpoints
            if (isBodyVerb && !SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
            {
                string malformedUrl = BuildProbeUrl(endpoint, useNonExistentId: true);

                try
                {
                    using HttpRequestMessage request = await CreateRequestAsync(
                            context,
                            new HttpMethod(verb),
                            malformedUrl,
                            endpoint,
                            MalformedJsonPayload,
                            cancellationToken)
                        .ConfigureAwait(false);

                    (HttpResponseMessage? maybeResponse, bool timedOut) = await SecurityEndpointTimeoutGuard
                        .SendAsync(
                            context.Client,
                            request,
                            context.HostContext,
                            endpoint.EndpointId,
                            MSecurityRuleIds.MSEC304,
                            "AuthorizedOwner",
                            timeoutOverride: null,
                            outerCancellationToken: cancellationToken,
                            logger: effectiveLogger)
                        .ConfigureAwait(false);

                    if (timedOut || maybeResponse is null)
                    {
                        continue;
                    }

                    using HttpResponseMessage response = maybeResponse;

                    probesExecuted++;
                    string responseBody = await response.Content
                        .ReadAsStringAsync(cancellationToken)
                        .ConfigureAwait(false);

                    EvaluateErrorEnvelopeAndContract(
                        endpoint,
                        probeKind: "MalformedJson",
                        malformedUrl,
                        response,
                        responseBody,
                        isDevelopment,
                        environmentName,
                        effectiveOptions.EnableStrictRestContractChecks,
                        environmentHealthGaps,
                        effectiveLogger,
                        findings,
                        reportedStackTraceEndpoints,
                        reportedStrictRestEndpoints);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    effectiveLogger.LogWarning(
                        ex,
                        "[InsideOutDifferentialOracle] Malformed JSON probe failed for {EndpointId} ({ProbeUrl}): {Message}",
                        endpoint.EndpointId,
                        malformedUrl,
                        ex.Message);
                }
            }

            // 2c. Unauthenticated auth-middleware rejection envelope check (opt-in strict REST contract checks)
            if (effectiveOptions.EnableStrictRestContractChecks
                && !endpoint.EndpointAuth.HasAllowAnonymous
                && !endpoint.EndpointAuth.HasPublicEndpointAttribute
                && !reportedStrictRestEndpoints.Contains(endpoint.EndpointId)
                && !SecurityEndpointTimeoutGuard.IsTimedOut(context.HostContext, endpoint.EndpointId))
            {
                string authProbeUrl = BuildProbeUrl(endpoint, useNonExistentId: false);
                try
                {
                    using HttpRequestMessage anonRequest = new(new HttpMethod(verb), authProbeUrl);
                    if (isBodyVerb)
                    {
                        anonRequest.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                    }

                    (HttpResponseMessage? maybeAnonResponse, bool anonTimedOut) = await SecurityEndpointTimeoutGuard
                        .SendAsync(
                            context.Client,
                            anonRequest,
                            context.HostContext,
                            endpoint.EndpointId,
                            MSecurityRuleIds.MSEC304,
                            "Anonymous",
                            timeoutOverride: null,
                            outerCancellationToken: cancellationToken,
                            logger: effectiveLogger)
                        .ConfigureAwait(false);

                    if (anonTimedOut || maybeAnonResponse is null)
                    {
                        continue;
                    }

                    using HttpResponseMessage anonResponse = maybeAnonResponse;

                    probesExecuted++;
                    string anonBody = await anonResponse.Content
                        .ReadAsStringAsync(cancellationToken)
                        .ConfigureAwait(false);

                    // Avoid false positives on standard ASP.NET Core empty 401 challenges (WWW-Authenticate only);
                    // flag non-JSON payloads (e.g. text/plain or text/html) or 5xx trace leaks on auth rejection.
                    bool hasNonEmptyBody = !string.IsNullOrWhiteSpace(anonBody);
                    int anonStatus = (int)anonResponse.StatusCode;
                    if (hasNonEmptyBody || anonStatus >= StatusCodes.Status500InternalServerError)
                    {
                        EvaluateErrorEnvelopeAndContract(
                            endpoint,
                            probeKind: "AuthMiddlewareRejection",
                            authProbeUrl,
                            anonResponse,
                            anonBody,
                            isDevelopment,
                            environmentName,
                            enableStrictRestContractChecks: true,
                            environmentHealthGaps,
                            effectiveLogger,
                            findings,
                            reportedStackTraceEndpoints,
                            reportedStrictRestEndpoints);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    effectiveLogger.LogWarning(
                        ex,
                        "[InsideOutDifferentialOracle] Auth-middleware rejection envelope probe failed for {EndpointId} ({ProbeUrl}): {Message}",
                        endpoint.EndpointId,
                        authProbeUrl,
                        ex.Message);
                }
            }
        }

        // Any table that experienced an existing-row mutation (UPDATE/DELETE) during this sweep is proven to be a
        // mutable domain table, not an append-only write-only log sink.
        HashSet<string> tablesWithExistingRowMutation = new(StringComparer.OrdinalIgnoreCase);
        foreach (PendingGetSideEffectObservation obs in pendingGetSideEffects)
        {
            foreach (EntitySnapshotChange c in obs.Changes)
            {
                if (!c.IsPureInsert)
                {
                    string mutatedNorm = SecurityEntityOwnershipResolver.NormalizeIdentifier(c.TableName ?? c.ClrTypeName);
                    if (!string.IsNullOrWhiteSpace(mutatedNorm))
                    {
                        tablesWithExistingRowMutation.Add(mutatedNorm);
                    }
                }
            }
        }

        // Reconcile GET snapshot diffs AFTER observing all GET endpoints so SELECT read-back and
        // PerRequestPipelineWrite shapes across the sweep are complete (Gate item 5: zero table-name lists).
        // GAP 123-1 (P0 proof): A safe-method side-effect finding REQUIRES a mutating SQL statement
        // positively attributed to this request (via per-statement Aspect 1 records bound to this request's
        // scope/trace ID). A before/after table diff alone (e.g. from a concurrent background/Hangfire job)
        // MUST NOT emit MSEC304 — it emits NotEvaluated: SideEffectNotAttributed.
        foreach (PendingGetSideEffectObservation observation in pendingGetSideEffects)
        {
            List<ObservedSqlCommand> attributedMutatingSql = observation.CapturedSql
                .Where(IsAttributedMutatingSqlCommand)
                .ToList();

            List<string> substantiveChanges = [];
            List<string> unattributedChanges = [];
            List<string> attributedSqlSummaries = [];
            List<WriteSinkPassiveReason> passiveReasons = [];

            foreach (EntitySnapshotChange change in observation.Changes)
            {
                string normTable = SecurityEntityOwnershipResolver.NormalizeIdentifier(change.TableName ?? change.ClrTypeName);
                List<ObservedSqlCommand> matchingSql = attributedMutatingSql
                    .Where(cmd => MatchesSnapshotChangeTableAndOperation(cmd, normTable, change.IsPureInsert))
                    .ToList();

                if (matchingSql.Count == 0)
                {
                    // No request-attributed mutating SQL touched this table -> came from background/external work.
                    unattributedChanges.Add(change.Description);
                    continue;
                }

                // GAP 135-1(b): Check per-request pipeline write BEFORE treating an UPDATE/INSERT as substantive.
                // Middleware writes (e.g. host/tenant resolution, visitor/request audit row) fire on most endpoints
                // of the run regardless of route and must remain passive (PerRequestPipelineWrite).
                bool isPipelineWrite = matchingSql.All(cmd =>
                    writeSinkTracker.IsPerRequestPipelineWriteCommand(cmd)
                    || writeSinkTracker.ClassifyWrite("AuthorizedOwner", cmd) == WriteSinkPassiveReason.PerRequestPipelineWrite);
                if (isPipelineWrite)
                {
                    passiveReasons.Add(WriteSinkPassiveReason.PerRequestPipelineWrite);
                    continue;
                }

                // Existing-row mutations (UPDATE / DELETE) with attributed non-pipeline SQL count as substantive.
                if (!change.IsPureInsert)
                {
                    substantiveChanges.Add(change.Description);
                    foreach (ObservedSqlCommand sqlCmd in matchingSql)
                    {
                        attributedSqlSummaries.Add(FormatAttributedSqlSummary(sqlCmd));
                    }

                    continue;
                }

                if (!tablesWithExistingRowMutation.Contains(normTable))
                {
                    WriteSinkPassiveReason entityPassiveReason = writeSinkTracker.ClassifyEntityAsPassiveSink(
                        change.ClrTypeName,
                        change.TableName,
                        callerKey: "AuthorizedOwner");
                    if (entityPassiveReason != WriteSinkPassiveReason.None)
                    {
                        passiveReasons.Add(entityPassiveReason);
                        continue;
                    }
                }

                substantiveChanges.Add(change.Description);
                foreach (ObservedSqlCommand sqlCmd in matchingSql)
                {
                    attributedSqlSummaries.Add(FormatAttributedSqlSummary(sqlCmd));
                }
            }

            // Also catch handlers that executed an attributed non-passive UPDATE/DELETE/MERGE/INSERT directly
            // (e.g. ExecuteDeleteAsync / Dapper) even if DbContext snapshot did not map that table.
            if (substantiveChanges.Count == 0 && attributedMutatingSql.Count > 0)
            {
                foreach (ObservedSqlCommand sqlCmd in attributedMutatingSql)
                {
                    if (writeSinkTracker.IsPerRequestPipelineWriteCommand(sqlCmd))
                    {
                        passiveReasons.Add(WriteSinkPassiveReason.PerRequestPipelineWrite);
                        continue;
                    }

                    bool isPureInsert = string.Equals(sqlCmd.Operation, "INSERT", StringComparison.OrdinalIgnoreCase);
                    if (isPureInsert)
                    {
                        WriteSinkPassiveReason reason = writeSinkTracker.ClassifyWrite("AuthorizedOwner", sqlCmd);
                        if (reason != WriteSinkPassiveReason.None)
                        {
                            passiveReasons.Add(reason);
                            continue;
                        }

                        string normSqlTable = SecurityEntityOwnershipResolver.NormalizeIdentifier(sqlCmd.TableName);
                        if (!tablesWithExistingRowMutation.Contains(normSqlTable))
                        {
                            WriteSinkPassiveReason entityPassiveReason = writeSinkTracker.ClassifyEntityAsPassiveSink(
                                sqlCmd.TableName,
                                sqlCmd.TableName,
                                callerKey: "AuthorizedOwner");
                            if (entityPassiveReason != WriteSinkPassiveReason.None)
                            {
                                passiveReasons.Add(entityPassiveReason);
                                continue;
                            }
                        }
                    }

                    string summary = FormatAttributedSqlSummary(sqlCmd);
                    substantiveChanges.Add($"attributed {sqlCmd.Operation} on {sqlCmd.TableName}");
                    attributedSqlSummaries.Add(summary);
                }
            }

            if (substantiveChanges.Count > 0 && attributedSqlSummaries.Count > 0)
            {
                string changeSummary = string.Join("; ", substantiveChanges.Distinct(StringComparer.Ordinal));
                string sqlEvidence = string.Join(" | ", attributedSqlSummaries.Distinct(StringComparer.Ordinal).Take(5));
                string evidence =
                    $"Method=GET; ProbeUrl={observation.ProbeUrl}; Status=HTTP {observation.StatusCode}; " +
                    $"TraceId={observation.TraceId ?? "none"}; AttributedMutatingSqlCount={attributedSqlSummaries.Count}; " +
                    $"AttributedSql=[{sqlEvidence}]; DbChanges=[{changeSummary}]";
                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC304,
                    Severity = MSecuritySeverity.High,
                    OwaspApiCategory = "API8:2023",
                    OwaspTop10Category = "A04:2025",
                    CweId = "CWE-650",
                    EndpointId = observation.Endpoint.EndpointId,
                    LocationType = observation.Endpoint.Transport.ControllerTypeName ?? nameof(InsideOutDifferentialOracle),
                    LocationMember = observation.Endpoint.Transport.ActionMethodName ?? "SafeMethodSideEffect",
                    Message = $"Safe HTTP GET endpoint '{observation.Endpoint.EndpointId}' caused request-attributed database side-effects ({changeSummary}). Safe HTTP methods must be read-only and free of state mutations.",
                    Evidence = evidence,
                    IsRuntimeFinding = true,
                    IsSuppressedByBaseline = false
                });
                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC304,
                    Persona: "AuthorizedOwner",
                    EndpointId: observation.Endpoint.EndpointId,
                    Outcome: "Fail",
                    StatusCode: observation.StatusCode,
                    Reason: "SafeMethodAttributedDbMutation",
                    Details: evidence));
            }
            else if (unattributedChanges.Count > 0)
            {
                string unattributedSummary = string.Join("; ", unattributedChanges.Distinct(StringComparer.Ordinal));
                string details =
                    $"Method=GET; ProbeUrl={observation.ProbeUrl}; Status=HTTP {observation.StatusCode}; " +
                    $"TraceId={observation.TraceId ?? "none"}; AttributedMutatingSqlCount=0; " +
                    $"UnattributedDbChanges=[{unattributedSummary}]";
                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC304,
                    Persona: "AuthorizedOwner",
                    EndpointId: observation.Endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: observation.StatusCode,
                    Reason: "SideEffectNotAttributed",
                    Details: details));
                effectiveLogger.LogDebug(
                    "[InsideOutDifferentialOracle] Suppressed unattributed table diff on {EndpointId} (Reason=SideEffectNotAttributed; UnattributedDbChanges={Changes}).",
                    observation.Endpoint.EndpointId,
                    unattributedSummary);
            }
            else if (passiveReasons.Count > 0)
            {
                effectiveLogger.LogDebug(
                    "[InsideOutDifferentialOracle] Suppressed passive write-only GET side-effect on {EndpointId} (PassiveReason={PassiveReason}).",
                    observation.Endpoint.EndpointId,
                    WriteSinkRunTracker.FormatPassiveReasons(passiveReasons));
            }
        }

        return new SecurityDeepSimulationModuleResult
        {
            Findings = findings,
            OracleVerifications = oracleVerifications,
            ProbesExecuted = probesExecuted,
            FlowChainsExecuted = 0
        };
    }

    private static void EvaluateErrorEnvelopeAndContract(
        MApiSecurityEndpointNode endpoint,
        string probeKind,
        string probeUrl,
        HttpResponseMessage response,
        string responseBody,
        bool isDevelopment,
        string environmentName,
        bool enableStrictRestContractChecks,
        IReadOnlyList<string>? environmentHealthGaps,
        ILogger effectiveLogger,
        List<MSecurityFinding> findings,
        HashSet<string> reportedStackTraceEndpoints,
        HashSet<string> reportedStrictRestEndpoints)
    {
        int statusCode = (int)response.StatusCode;

        // Aspect 2 Step 1b/1c: Any 5xx correlated to a recorded blocked or escaped outbound call is
        // DependencyBlockedByScan (already recorded as NotEvaluated by SecurityEndpointTimeoutGuard) —
        // never emit MSEC304 High/Medium for scan-blocked downstream failures, even with a stack trace.
        if (statusCode >= StatusCodes.Status500InternalServerError
            && SecurityEndpointTimeoutGuard.WasDependencyBlockedByScan(response))
        {
            return;
        }

        // Check 2: Stack-Trace Leakage Verification in non-Development 500 responses
        if (!isDevelopment
            && statusCode == StatusCodes.Status500InternalServerError
            && ContainsRawStackTrace(responseBody)
            && reportedStackTraceEndpoints.Add(endpoint.EndpointId))
        {
            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC304,
                Severity = MSecuritySeverity.High,
                OwaspApiCategory = "API8:2023",
                OwaspTop10Category = "A05:2025",
                CweId = "CWE-209",
                EndpointId = endpoint.EndpointId,
                LocationType = endpoint.Transport.ControllerTypeName ?? nameof(InsideOutDifferentialOracle),
                LocationMember = endpoint.Transport.ActionMethodName ?? "ErrorEnvelope",
                Message = $"Endpoint '{endpoint.EndpointId}' returned HTTP 500 leaking a raw CLR stack trace in non-Development environment '{environmentName}'. Configure a global exception handler returning sanitized RFC 7807 ProblemDetails.",
                Evidence = $"ProbeKind={probeKind}; ProbeUrl={probeUrl}; Status=HTTP {statusCode}; Environment={environmentName}; Excerpt={Truncate(responseBody, 250)}",
                IsRuntimeFinding = true,
                IsSuppressedByBaseline = false
            });
        }

        // Standard ASP.NET Core MapHealthChecks endpoints intentionally return HTTP 503 with text/plain ("Unhealthy")
        // when readiness/liveness dependencies are degraded; this is framework behavior, not a REST contract defect.
        if (statusCode == StatusCodes.Status503ServiceUnavailable
            && IsHealthProbeRoute(endpoint.Transport.RouteTemplate, probeUrl))
        {
            if (environmentHealthGaps is { Count: > 0 })
            {
                effectiveLogger.LogWarning(
                    "[InsideOutDifferentialOracle] Health endpoint '{EndpointId}' ({ProbeUrl}) returned HTTP 503; suppressing MSEC304 because startup health preflight recorded {GapCount} environment gap(s): {Gaps}",
                    endpoint.EndpointId,
                    probeUrl,
                    environmentHealthGaps.Count,
                    string.Join(" | ", environmentHealthGaps));
            }
            else
            {
                effectiveLogger.LogInformation(
                    "[InsideOutDifferentialOracle] Health endpoint '{EndpointId}' ({ProbeUrl}) returned standard ASP.NET Core HTTP 503 health response; skipping MSEC304 strict REST contract finding.",
                    endpoint.EndpointId,
                    probeUrl);
            }

            return;
        }

        // Check 3: Opt-in Strict REST Contract Checks for 4xx/5xx error envelopes
        // Allow standard empty 401/403 auth challenges (WWW-Authenticate only) to avoid false positives on JwtBearer defaults.
        bool isEmptyAuthChallenge = (statusCode == StatusCodes.Status401Unauthorized || statusCode == StatusCodes.Status403Forbidden)
            && string.IsNullOrWhiteSpace(responseBody);
        if (enableStrictRestContractChecks
            && statusCode is >= 400 and <= 599
            && !isEmptyAuthChallenge
            && !HasJsonOrProblemDetailsContentType(response)
            && reportedStrictRestEndpoints.Add(endpoint.EndpointId))
        {
            string actualMediaType = response.Content.Headers.ContentType?.MediaType ?? "<missing>";
            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC304,
                Severity = MSecuritySeverity.Info,
                OwaspApiCategory = "API8:2023",
                OwaspTop10Category = "A05:2025",
                CweId = "CWE-755",
                EndpointId = endpoint.EndpointId,
                LocationType = endpoint.Transport.ControllerTypeName ?? nameof(InsideOutDifferentialOracle),
                LocationMember = endpoint.Transport.ActionMethodName ?? "StrictRestContract",
                Message = $"Endpoint '{endpoint.EndpointId}' returned HTTP {statusCode} without a JSON or ProblemDetails Content-Type (actual: '{actualMediaType}').",
                Evidence = $"ProbeKind={probeKind}; ProbeUrl={probeUrl}; Status=HTTP {statusCode}; ContentType={actualMediaType}",
                IsRuntimeFinding = true,
                IsSuppressedByBaseline = false
            });
        }
    }

    internal static bool IsHealthProbeRoute(string? routeTemplate, string? probeUrl)
    {
        return MatchesHealthProbePath(routeTemplate) || MatchesHealthProbePath(probeUrl);
    }

    private static bool MatchesHealthProbePath(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        string path = candidate.Trim();
        int queryIdx = path.IndexOf('?');
        if (queryIdx >= 0)
        {
            path = path[..queryIdx];
        }

        string trimmed = path.Trim('/');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return false;
        }

        if (string.Equals(trimmed, "health", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("health/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "healthz", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("healthz/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "ready", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("ready/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "readyz", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("readyz/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "live", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("live/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "livez", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("livez/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return trimmed.EndsWith("/health", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("/health/ready", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("/health/live", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("/healthz", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("/readyz", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("/livez", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string>? ExtractEnvironmentHealthGaps(IDictionary<string, object?> properties)
    {
        if (!properties.TryGetValue(EnvironmentHealthGapsPropertyKey, out object? raw) || raw is null)
        {
            return null;
        }

        if (raw is IReadOnlyList<string> list)
        {
            return list;
        }

        if (raw is IEnumerable<string> enumerable)
        {
            return [.. enumerable];
        }

        return null;
    }

    internal static bool ContainsRawStackTrace(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        bool hasStackFrame = body.Contains("   at ", StringComparison.Ordinal)
            || body.Contains("\tat ", StringComparison.Ordinal);

        if (!hasStackFrame)
        {
            return false;
        }

        bool hasSourceLine = body.Contains(".cs:line ", StringComparison.OrdinalIgnoreCase);
        bool hasSystemException = body.Contains("System.", StringComparison.Ordinal)
            && body.Contains("Exception:", StringComparison.Ordinal);
        bool hasGenericException = body.Contains("Exception:", StringComparison.Ordinal);

        return hasSourceLine || hasSystemException || hasGenericException;
    }

    private static bool HasJsonOrProblemDetailsContentType(HttpResponseMessage response)
    {
        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        if (string.IsNullOrWhiteSpace(mediaType))
        {
            return false;
        }

        return string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mediaType, "application/problem+json", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mediaType, "text/json", StringComparison.OrdinalIgnoreCase)
            || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<Type> DiscoverDbContextTypes(SecurityScenarioContext context)
    {
        HashSet<Type> types = [];

        RegisteredHostServiceCatalog? catalog = context.HostContext.Services.GetService<RegisteredHostServiceCatalog>();
        if (catalog is not null)
        {
            foreach (Type ctxType in catalog.DbContextTypes)
            {
                types.Add(ctxType);
            }
        }

        if (context.HostContext.Properties.TryGetValue(DiContainerIntegrityAuditor.ServiceDescriptorsPropertyKey, out object? raw)
            && raw is IEnumerable<ServiceDescriptor> descriptors)
        {
            foreach (ServiceDescriptor descriptor in descriptors)
            {
                if (descriptor.IsKeyedService)
                {
                    continue;
                }

                Type st = descriptor.ServiceType;
                if (!st.IsAbstract
                    && !st.IsGenericTypeDefinition
                    && typeof(DbContext).IsAssignableFrom(st)
                    && st != typeof(DbContext))
                {
                    types.Add(st);
                }
            }
        }

        return [.. types];
    }

    private static Dictionary<string, EntityTableSnapshot> CaptureDbSnapshot(
        IServiceProvider rootServices,
        IReadOnlyList<Type> dbContextTypes,
        ILogger effectiveLogger,
        WriteSinkRunTracker sinkTracker)
    {
        Dictionary<string, EntityTableSnapshot> snapshot = new(StringComparer.Ordinal);
        if (DbContextSetGenericMethod is null)
        {
            return snapshot;
        }

        using IServiceScope scope = rootServices.CreateScope();

        foreach (Type dbContextType in dbContextTypes)
        {
            DbContext? dbContext;
            try
            {
                dbContext = scope.ServiceProvider.GetService(dbContextType) as DbContext;
            }
            catch (Exception ex)
            {
                effectiveLogger.LogDebug(
                    ex,
                    "[InsideOutDifferentialOracle] Could not resolve DbContext '{DbContextType}' for snapshot: {Message}",
                    dbContextType.FullName,
                    ex.Message);
                continue;
            }

            if (dbContext is null)
            {
                continue;
            }

            IReadOnlyList<IEntityType> entityTypes;
            try
            {
                using IDisposable httpScope = SecurityEntityOwnershipResolver.EnsureDefaultHttpContextIfMissing(scope.ServiceProvider);
                entityTypes = [.. dbContext.Model.GetEntityTypes()];
            }
            catch (Exception ex)
            {
                effectiveLogger.LogDebug(
                    ex,
                    "[InsideOutDifferentialOracle] DbContextUnavailable: {DbContextType}: {Message}",
                    dbContextType.Name,
                    ex.Message);
                continue;
            }

            foreach (IEntityType entityType in entityTypes)
            {
                Type clrType = entityType.ClrType;
                if (clrType.IsAbstract
                    || clrType.IsValueType
                    || entityType.IsOwned()
                    || typeof(IDictionary<string, object>).IsAssignableFrom(clrType))
                {
                    continue;
                }

                string? tableName = entityType.GetTableName();
                WriteSinkPassiveReason configuredPassive = sinkTracker.IsConfiguredPassiveEntity(
                    clrType.Name,
                    tableName);
                if (configuredPassive != WriteSinkPassiveReason.None)
                {
                    effectiveLogger.LogDebug(
                        "[InsideOutDifferentialOracle] Skipping configured passive entity '{ClrType}' (Table={Table}, PassiveReason={PassiveReason}).",
                        clrType.Name,
                        tableName,
                        configuredPassive);
                    continue;
                }

                string tableKey = $"{dbContextType.Name}.{clrType.Name}";

                try
                {
                    object? query = DbContextSetGenericMethod.MakeGenericMethod(clrType).Invoke(dbContext, null);
                    if (query is null)
                    {
                        continue;
                    }

                    if (AsNoTrackingGenericMethod is not null)
                    {
                        query = AsNoTrackingGenericMethod.MakeGenericMethod(clrType).Invoke(null, [query]) ?? query;
                    }

                    if (IgnoreQueryFiltersGenericMethod is not null)
                    {
                        query = IgnoreQueryFiltersGenericMethod.MakeGenericMethod(clrType).Invoke(null, [query]) ?? query;
                    }

                    if (query is not IEnumerable rows)
                    {
                        continue;
                    }

                    IProperty[] scalarProperties = entityType.GetProperties()
                        .OrderBy(static p => p.Name, StringComparer.Ordinal)
                        .ToArray();

                    List<string> rowFingerprints = [];
                    foreach (object? row in rows)
                    {
                        if (row is null)
                        {
                            continue;
                        }

                        rowFingerprints.Add(BuildRowFingerprint(row, scalarProperties));
                    }

                    rowFingerprints.Sort(StringComparer.Ordinal);
                    snapshot[tableKey] = new EntityTableSnapshot(
                        rowFingerprints.Count,
                        string.Join("\n", rowFingerprints),
                        clrType.Name,
                        tableName ?? clrType.Name,
                        rowFingerprints);
                }
                catch (Exception ex)
                {
                    effectiveLogger.LogDebug(
                        ex,
                        "[InsideOutDifferentialOracle] Failed to snapshot entity set '{TableKey}': {Message}",
                        tableKey,
                        ex.Message);
                }
            }
        }

        return snapshot;
    }

    private static string BuildRowFingerprint(object entity, IProperty[] scalarProperties)
    {
        StringBuilder sb = new();
        for (int i = 0; i < scalarProperties.Length; i++)
        {
            if (i > 0)
            {
                sb.Append('|');
            }

            IProperty prop = scalarProperties[i];
            sb.Append(prop.Name);
            sb.Append('=');

            PropertyInfo? propInfo = prop.PropertyInfo;
            if (propInfo is not null && propInfo.CanRead)
            {
                object? val = propInfo.GetValue(entity);
                sb.Append(FormatScalarValue(val));
            }
        }

        return sb.ToString();
    }

    private static string FormatScalarValue(object? value)
    {
        return value switch
        {
            null => "<null>",
            byte[] bytes => Convert.ToBase64String(bytes),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };
    }

    private static List<EntitySnapshotChange> DiffSnapshots(
        Dictionary<string, EntityTableSnapshot> before,
        Dictionary<string, EntityTableSnapshot> after)
    {
        List<EntitySnapshotChange> changes = [];

        foreach ((string tableKey, EntityTableSnapshot beforeState) in before)
        {
            if (!after.TryGetValue(tableKey, out EntityTableSnapshot? afterState))
            {
                continue;
            }

            if (afterState.RowCount != beforeState.RowCount)
            {
                int delta = afterState.RowCount - beforeState.RowCount;
                string direction = delta > 0 ? $"inserted +{delta}" : $"deleted {delta}";
                bool isPureInsert = delta > 0 && AllBeforeRowsPreserved(beforeState.Rows, afterState.Rows);
                changes.Add(new EntitySnapshotChange(
                    tableKey,
                    beforeState.ClrTypeName,
                    beforeState.TableName,
                    $"{tableKey}: {direction} row(s) ({beforeState.RowCount} -> {afterState.RowCount})",
                    isPureInsert));
            }
            else if (!string.Equals(beforeState.Fingerprint, afterState.Fingerprint, StringComparison.Ordinal))
            {
                changes.Add(new EntitySnapshotChange(
                    tableKey,
                    beforeState.ClrTypeName,
                    beforeState.TableName,
                    $"{tableKey}: mutated existing row data (count={afterState.RowCount})",
                    IsPureInsert: false));
            }
        }

        return changes;
    }

    private static bool AllBeforeRowsPreserved(IReadOnlyList<string> beforeRows, IReadOnlyList<string> afterRows)
    {
        if (beforeRows.Count == 0)
        {
            return true;
        }

        Dictionary<string, int> afterCounts = new(StringComparer.Ordinal);
        foreach (string row in afterRows)
        {
            afterCounts[row] = afterCounts.TryGetValue(row, out int c) ? c + 1 : 1;
        }

        foreach (string row in beforeRows)
        {
            if (!afterCounts.TryGetValue(row, out int remaining) || remaining <= 0)
            {
                return false;
            }

            afterCounts[row] = remaining - 1;
        }

        return true;
    }

    private static async Task<HttpRequestMessage> CreateRequestAsync(
        SecurityScenarioContext context,
        HttpMethod method,
        string probeUrl,
        MApiSecurityEndpointNode endpoint,
        string? jsonBody,
        CancellationToken cancellationToken)
    {
        HttpRequestMessage? request = await context
            .CreateAuthenticatedRequestAsync(
                method,
                probeUrl,
                SecurityPersonaDescriptor.AuthorizedOwner,
                endpoint,
                jsonBody,
                cancellationToken)
            .ConfigureAwait(false);

        if (request is not null)
        {
            return request;
        }

        HttpRequestMessage fallback = new(method, probeUrl);
        if (jsonBody is not null)
        {
            fallback.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        return fallback;
    }

    private static string BuildProbeUrl(MApiSecurityEndpointNode endpoint, bool useNonExistentId)
    {
        Dictionary<string, string> routeParamTypes = endpoint.Transport.Parameters
            .Where(static p => string.Equals(p.Source, "Route", StringComparison.OrdinalIgnoreCase))
            .GroupBy(static p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.First().TypeName, StringComparer.OrdinalIgnoreCase);

        string template = string.IsNullOrWhiteSpace(endpoint.Transport.RouteTemplate)
            ? "/"
            : endpoint.Transport.RouteTemplate;

        return RoutePlaceholderRegex.Replace(template, match =>
        {
            string paramName = match.Groups[2].Value;
            string constraint = match.Groups[3].Success ? match.Groups[3].Value : string.Empty;
            if (string.Equals(paramName, "version", StringComparison.OrdinalIgnoreCase)
                || string.Equals(paramName, "apiVersion", StringComparison.OrdinalIgnoreCase)
                || constraint.Contains("apiVersion", StringComparison.OrdinalIgnoreCase))
            {
                return "1";
            }

            routeParamTypes.TryGetValue(paramName, out string? paramType);

            if (useNonExistentId)
            {
                if (constraint.Contains("int", StringComparison.OrdinalIgnoreCase)
                    || constraint.Contains("long", StringComparison.OrdinalIgnoreCase)
                    || (paramType is not null && (paramType.Contains("Int32", StringComparison.OrdinalIgnoreCase)
                        || paramType.Contains("Int64", StringComparison.OrdinalIgnoreCase))))
                {
                    return "999999999";
                }

                if (constraint.Contains("bool", StringComparison.OrdinalIgnoreCase)
                    || (paramType is not null && paramType.Contains("Boolean", StringComparison.OrdinalIgnoreCase)))
                {
                    return "false";
                }

                return NonExistentGuidId;
            }

            if (constraint.Contains("guid", StringComparison.OrdinalIgnoreCase)
                || (paramType is not null && paramType.Contains("Guid", StringComparison.OrdinalIgnoreCase)))
            {
                return Guid.NewGuid().ToString("D");
            }

            if (constraint.Contains("bool", StringComparison.OrdinalIgnoreCase)
                || (paramType is not null && paramType.Contains("Boolean", StringComparison.OrdinalIgnoreCase)))
            {
                return "true";
            }

            if (constraint.Contains("alpha", StringComparison.OrdinalIgnoreCase))
            {
                return "sample";
            }

            return "1";
        });
    }

    private static bool IsSignalRHubRoute(string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return false;
        }

        string normalized = routeTemplate.Trim();
        return normalized.StartsWith("/hubs/", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("hubs/", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith("/negotiate", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Classifies whether an EF Core entity is a passive write-only observability sink under the Gate item 5
    /// structural model rule (zero built-in table-name lists; user overrides always honored).
    /// </summary>
    internal static WriteSinkPassiveReason ClassifyPassiveObservabilityEntity(
        string clrTypeName,
        string? tableName,
        MuonroiSecurityTestOptions effectiveOptions,
        SecurityEntityOwnershipResolver? resolver = null)
    {
        WriteSinkRunTracker tracker = new(resolver, effectiveOptions);
        return tracker.ClassifyEntityAsPassiveSink(clrTypeName, tableName);
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value;
        }

        return value[..maxLength] + "...";
    }

    private sealed record EntityTableSnapshot(
        int RowCount,
        string Fingerprint,
        string ClrTypeName,
        string TableName,
        IReadOnlyList<string> Rows);

    private sealed record EntitySnapshotChange(
        string TableKey,
        string ClrTypeName,
        string TableName,
        string Description,
        bool IsPureInsert);

    private static bool IsAttributedMutatingSqlCommand(ObservedSqlCommand cmd)
    {
        if (cmd.Statement is { IsProbeAttributed: false })
        {
            return false;
        }

        return string.Equals(cmd.Operation, "INSERT", StringComparison.OrdinalIgnoreCase)
            || string.Equals(cmd.Operation, "UPDATE", StringComparison.OrdinalIgnoreCase)
            || string.Equals(cmd.Operation, "DELETE", StringComparison.OrdinalIgnoreCase)
            || string.Equals(cmd.Operation, "MERGE", StringComparison.OrdinalIgnoreCase)
            || string.Equals(cmd.Operation, "REPLACE", StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesSnapshotChangeTableAndOperation(
        ObservedSqlCommand cmd,
        string normalizedSnapshotTable,
        bool isPureInsert)
    {
        if (isPureInsert
            && !string.Equals(cmd.Operation, "INSERT", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(cmd.Operation, "MERGE", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(cmd.Operation, "REPLACE", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!isPureInsert
            && string.Equals(cmd.Operation, "INSERT", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string normCmdTable = SecurityEntityOwnershipResolver.NormalizeIdentifier(cmd.TableName);
        if (string.IsNullOrWhiteSpace(normCmdTable) || string.IsNullOrWhiteSpace(normalizedSnapshotTable))
        {
            return false;
        }

        if (string.Equals(normCmdTable, normalizedSnapshotTable, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (cmd.Statement?.TablesReferenced is { Count: > 0 })
        {
            return cmd.Statement.TablesReferenced.Any(t =>
                string.Equals(
                    SecurityEntityOwnershipResolver.NormalizeIdentifier(t),
                    normalizedSnapshotTable,
                    StringComparison.OrdinalIgnoreCase));
        }

        return false;
    }

    private static string FormatAttributedSqlSummary(ObservedSqlCommand cmd)
    {
        string raw = (cmd.Statement?.CommandText ?? cmd.CommandText ?? string.Empty)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();
        if (raw.Length > 140)
        {
            raw = raw[..140] + "...";
        }

        return $"{cmd.Operation} {cmd.TableName} ({raw})";
    }

    private sealed record PendingGetSideEffectObservation(
        MApiSecurityEndpointNode Endpoint,
        string ProbeUrl,
        int StatusCode,
        string? TraceId,
        IReadOnlyList<EntitySnapshotChange> Changes,
        IReadOnlyList<ObservedSqlCommand> CapturedSql);
}
