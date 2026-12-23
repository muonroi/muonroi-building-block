using System.Text.RegularExpressions;
using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Execution;

/// <summary>
/// Classification of whether an HTTP response payload contains actual domain entity data or only an empty/null/metadata envelope.
/// </summary>
internal enum ResponseDataState
{
    EmptyOrNull = 0,
    NonEmptyData = 1
}

/// <summary>
/// Execution metrics and deduplicated findings returned by <see cref="StatefulCrudAttackRunner"/>.
/// </summary>
/// <param name="Findings">All deduplicated Enterprise runtime and IAST findings (<c>MSEC101</c>–<c>MSEC107</c>).</param>
/// <param name="PersonaProbesExecuted">Total number of persona-based authentication, BFLA, BOLA, and Mass Assignment probes executed.</param>
/// <param name="IastProbesExecuted">Total number of IAST SQL taint, SSRF, and sensitive-leak probes executed.</param>
/// <param name="SeededEntityIds">Optional map of seeded entity identifiers collected during baseline seeding.</param>
/// <param name="UnsupportedPersonas">Optional deduplicated sorted list of personas skipped as unsupported by the active auth adapter.</param>
/// <param name="SkippedRoleGatedEndpoints">Optional deduplicated sorted list of endpoints where <c>AuthorizedOwner</c> received HTTP 403 Forbidden.</param>
/// <param name="OracleVerifications">Optional explicit oracle PASS verification records collected during <c>MSEC101</c> and <c>MSEC103</c> probing.</param>
public sealed record StatefulCrudAttackRunSummary(
    IReadOnlyList<MSecurityFinding> Findings,
    int PersonaProbesExecuted,
    int IastProbesExecuted,
    IReadOnlyDictionary<string, string>? SeededEntityIds = null,
    IReadOnlyList<string>? UnsupportedPersonas = null,
    IReadOnlyList<string>? SkippedRoleGatedEndpoints = null,
    IReadOnlyList<SecurityOracleVerificationRecord>? OracleVerifications = null);

/// <summary>
/// Orchestrates stateful <see cref="ISecurityDataSeeder"/> and producer <c>POST</c> seeding followed by the complete
/// Enterprise attack matrix (<c>MSEC101</c> Broken Auth, <c>MSEC102</c> BFLA, <c>MSEC103</c> Cross-Tenant &amp; Intra-Tenant BOLA,
/// <c>MSEC104</c> Mass Assignment, <c>MSEC105</c> SQL Taint, <c>MSEC106</c> SSRF, and <c>MSEC107</c> Sensitive Data Leak).
/// </summary>
public sealed class StatefulCrudAttackRunner
{
    private static readonly Regex JwtRedactRegex = new(
        @"eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]*",
        RegexOptions.Compiled);

    private static readonly Regex SensitiveJsonValueRedactRegex = new(
        @"(""(?:password|secret|token|accessToken|refreshToken|apiKey|authorization|connectionString|clientSecret)""\s*:\s*"")([^""]*)("")",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> VolatileResponseKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "traceId",
        "traceIdentifier",
        "timestamp",
        "timestampUtc",
        "requestId",
        "correlationId",
        "durationMs",
        "elapsedMs",
        "serverTime",
        "utcNow",
        "now",
        "date",
        "generatedAt",
        "generatedAtUtc",
        "nonce",
        "jti",
        "etag"
    };

    private static readonly HashSet<string> VolatileCreationResponseKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "id",
        "entityId",
        "seq",
        "sequence",
        "sequenceNumber",
        "version",
        "versionNumber",
        "pendingVersion",
        "rowVersion",
        "createdAt",
        "createdAtUtc",
        "createdDate",
        "createdDateUtc",
        "updatedAt",
        "updatedAtUtc",
        "modifiedAt",
        "modifiedAtUtc",
        "modifiedDate",
        "modifiedDateUtc",
        "savedAt",
        "savedAtUtc",
        "savedDateUtc"
    };

    private static readonly HashSet<string> EnvelopeStatusFalseKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "isSuccess",
        "isOK",
        "isOk",
        "succeeded",
        "success"
    };

    private static readonly HashSet<string> EnvelopeWrapperKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "data",
        "result",
        "value",
        "item",
        "items",
        "payload",
        "records",
        "content"
    };

    private static readonly HashSet<string> EnvelopeCollectionKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "items",
        "records",
        "data",
        "results",
        "rows",
        "list",
        "entries",
        "values"
    };

    private static readonly HashSet<string> EnvelopeMetadataKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "isSuccess",
        "isOK",
        "isOk",
        "succeeded",
        "success",
        "statusCode",
        "status",
        "code",
        "message",
        "error",
        "errors",
        "errorCode",
        "errorMessages",
        "detail",
        "title",
        "type",
        "instance",
        "traceId",
        "traceIdentifier",
        "requestId",
        "correlationId",
        "timestamp",
        "timestampUtc",
        "durationMs",
        "elapsedMs",
        "meta",
        "metadata",
        "totalCount",
        "total",
        "count",
        "page",
        "pageIndex",
        "pageNumber",
        "pageSize",
        "limit",
        "offset",
        "totalPages",
        "hasMore",
        "hasNextPage",
        "hasPreviousPage"
    };

    private static readonly HashSet<string> ZeroExpectedCountKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "totalCount",
        "total",
        "count"
    };

    private static readonly HashSet<string> NonResourceActionSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "publish",
        "unpublish",
        "approve",
        "reject",
        "cancel",
        "submit",
        "activate",
        "deactivate",
        "archive",
        "restore",
        "confirm",
        "complete",
        "close",
        "reopen",
        "lock",
        "unlock",
        "pending",
        "status",
        "summary",
        "export",
        "import",
        "validate",
        "preview",
        "clone",
        "copy",
        "sync",
        "reset",
        "retry",
        "resend",
        "verify",
        "revoke",
        "enable",
        "disable"
    };

    private static readonly HashSet<string> DestructiveActionSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "discard",
        "archive",
        "revoke",
        "cancel",
        "close",
        "delete",
        "remove",
        "purge",
        "deactivate",
        "terminate",
        "void",
        "expire",
        "destroy"
    };

    private static readonly string[] ExactCollectionIdKeys =
    [
        "id",
        "entityId"
    ];

    private static readonly HashSet<string> NonEntityIdentifierKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "tenantId",
        "siteId",
        "creatorUserId",
        "createdById",
        "lastModifierUserId",
        "modifierUserId",
        "updatedById",
        "deletedUserId",
        "deletedById",
        "correlationId",
        "traceId",
        "requestId"
    };

    private static readonly MethodInfo SnapshotSetGenericMethod =
        typeof(StatefulCrudAttackRunner).GetMethod(
            nameof(SnapshotEntitySetCoreAsync),
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? MGuard.Fail<MethodInfo>($"Internal reflection helper '{nameof(SnapshotEntitySetCoreAsync)}' was not found.");

    private static readonly MethodInfo DiscoverIdGenericMethod =
        typeof(StatefulCrudAttackRunner).GetMethod(
            nameof(DiscoverSeededIdCoreAsync),
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? MGuard.Fail<MethodInfo>($"Internal reflection helper '{nameof(DiscoverSeededIdCoreAsync)}' was not found.");

    private readonly PersonaTokenMinter _tokenMinter;
    private readonly SecurityProbeCaptureContext _captureContext;
    private readonly DbCommandTaintInterceptor _dbInterceptor;
    private int _iastRateLimitRetrySequence;
    private readonly SsrfHttpSpyStore _ssrfSpyStore;
    private readonly SensitiveLeakLogSpy _sensitiveLeakSpy;
    private readonly InMemoryMessageRouterSpy _messageRouterSpy;
    private readonly InMemoryBackgroundJobSpy _backgroundJobSpy;
    private readonly CausalChainLayerOracle _layerOracle;
    private readonly IOptions<EnterpriseSecurityAuditOptions> _options;
    private readonly IMLog<StatefulCrudAttackRunner>? _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="StatefulCrudAttackRunner"/> class.
    /// </summary>
    /// <param name="tokenMinter">Deterministic 7+1 security persona JWT minter.</param>
    /// <param name="captureContext">Ambient per-probe telemetry coordinator.</param>
    /// <param name="dbInterceptor">EF Core SQL command taint and write interceptor.</param>
    /// <param name="ssrfSpyStore">In-memory outbound HTTP SSRF spy store.</param>
    /// <param name="sensitiveLeakSpy">Multi-sink <see cref="MTraceSensitiveAttribute"/> leak inspector.</param>
    /// <param name="messageRouterSpy">In-memory message router and outbox spy.</param>
    /// <param name="backgroundJobSpy">In-memory background job scheduler spy.</param>
    /// <param name="layerOracle">Causal chain and side-effect layer oracle.</param>
    /// <param name="options">Enterprise security audit options.</param>
    /// <param name="logger">Optional structured Muonroi logger.</param>
    public StatefulCrudAttackRunner(
        PersonaTokenMinter tokenMinter,
        SecurityProbeCaptureContext captureContext,
        DbCommandTaintInterceptor dbInterceptor,
        SsrfHttpSpyStore ssrfSpyStore,
        SensitiveLeakLogSpy sensitiveLeakSpy,
        InMemoryMessageRouterSpy messageRouterSpy,
        InMemoryBackgroundJobSpy backgroundJobSpy,
        CausalChainLayerOracle layerOracle,
        IOptions<EnterpriseSecurityAuditOptions>? options = null,
        IMLog<StatefulCrudAttackRunner>? logger = null)
    {
        _tokenMinter = MGuard.NotNull(tokenMinter);
        _captureContext = MGuard.NotNull(captureContext);
        _dbInterceptor = MGuard.NotNull(dbInterceptor);
        _ssrfSpyStore = MGuard.NotNull(ssrfSpyStore);
        _sensitiveLeakSpy = MGuard.NotNull(sensitiveLeakSpy);
        _messageRouterSpy = MGuard.NotNull(messageRouterSpy);
        _backgroundJobSpy = MGuard.NotNull(backgroundJobSpy);
        _layerOracle = MGuard.NotNull(layerOracle);
        _options = options ?? Microsoft.Extensions.Options.Options.Create(new EnterpriseSecurityAuditOptions());
        _logger = logger;
    }

    /// <summary>
    /// Executes stateful seeding and all <c>MSEC101</c>–<c>MSEC107</c> runtime probes against the target <paramref name="hostContext"/>.
    /// </summary>
    /// <param name="hostContext">In-process security test host context.</param>
    /// <param name="graph">Scanned five-layer API security graph.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Summary containing deduplicated findings and probe execution counts.</returns>
    public async Task<StatefulCrudAttackRunSummary> RunAsync(
        ISecurityTestHostContext hostContext,
        MApiSecurityGraph graph,
        CancellationToken cancellationToken = default)
    {
        MGuard.NotNull(hostContext);
        MGuard.NotNull(graph);

        EnterpriseSecurityAuditOptions cfg = _options.Value;
        ISecurityAuthAdapter authAdapter = ResolveAuthAdapter(hostContext, cfg);
        SecurityAuditProfile effectiveProfile = ResolveAuditProfile(hostContext, cfg);
        _captureContext.ResetTelemetry();
        _dbInterceptor.Reset();
        _ssrfSpyStore.Reset();
        _sensitiveLeakSpy.Reset();
        _messageRouterSpy.Reset();
        _backgroundJobSpy.Reset();

        _ = _sensitiveLeakSpy.TrackSensitiveCanary("SensitiveProperty", cfg.SensitiveCanaryValue);

        RunTrackingState runState = new();
        List<MSecurityFinding> findings = [];
        int personaProbes = 0;
        int iastProbes = 0;

        using HttpClient client = hostContext.CreateClient();

        // Pre-register any declared [MTraceSensitive] property canaries across all graph endpoints.
        foreach (MApiSecurityEndpointNode ep in graph.Endpoints)
        {
            foreach (string sensitiveProp in EndpointPayloadSynthesizer.CollectSensitivePropertyNames(ep))
            {
                _ = _sensitiveLeakSpy.TrackSensitiveCanary(sensitiveProp, cfg.SensitiveCanaryValue);
            }
        }

        // Phase 1: Stateful Seeding (ISecurityDataSeeder + Producer POST as TenantA_UserA).
        Dictionary<string, string> seededIds = await SeedBaselineEntitiesAsync(
            hostContext,
            client,
            graph,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            findings,
            () => iastProbes++,
            cancellationToken);

        // Partition non-public endpoints into non-destructive vs destructive (DELETE and destructive entity action routes).
        // Destructive MSEC101/MSEC102 probes MUST run AFTER Phase 3 MSEC103 BOLA so valid owner-claim DELETEs
        // cannot destroy seeded entities before cross-tenant/intra-tenant BOLA probes evaluate them.
        List<MApiSecurityEndpointNode> nonPublicEndpoints =
            [.. graph.Endpoints.Where(static ep => !EndpointPayloadSynthesizer.IsPublicEndpoint(ep))];
        List<MApiSecurityEndpointNode> nonDestructiveEndpoints =
            [.. nonPublicEndpoints.Where(static ep => !IsDestructiveEndpoint(ep))];
        List<MApiSecurityEndpointNode> destructiveEndpoints =
            [.. nonPublicEndpoints.Where(IsDestructiveEndpoint)];

        // Phase 2A: Non-destructive MSEC101 (Broken Authentication) & MSEC102 (BFLA).
        foreach (MApiSecurityEndpointNode endpoint in nonDestructiveEndpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string? targetId = EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint)
                ? await ResolveTargetEntityIdAsync(endpoint, seededIds, runState, hostContext.Services, cfg, cancellationToken)
                : null;

            personaProbes += await ExecuteBrokenAuthProbesAsync(
                client,
                hostContext.Services,
                endpoint,
                targetId,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                findings,
                cancellationToken);

            if (EndpointPayloadSynthesizer.HasRoleOrPermissionRequirements(endpoint))
            {
                personaProbes += await ExecuteBflaProbeAsync(
                    client,
                    hostContext.Services,
                    endpoint,
                    targetId,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    findings,
                    cancellationToken);
            }
        }

        // Phase 3: MSEC103 (Cross-Tenant BOLA + [MOwnerScoped] Intra-Tenant BOLA).
        // Order GET -> non-destructive PUT/PATCH -> destructive DELETE/action routes while seeded entities are alive.
        IOrderedEnumerable<MApiSecurityEndpointNode> bolaEndpoints = nonPublicEndpoints
            .Where(static ep => IsObjectTargetedMethod(ep.Transport.HttpMethod))
            .OrderBy(GetBolaMethodOrder);

        foreach (MApiSecurityEndpointNode endpoint in bolaEndpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool hasEntityRouteParam = EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint);
            if (!hasEntityRouteParam && !endpoint.EndpointAuth.IsOwnerScoped)
            {
                continue;
            }

            string? seededEntityId = await ResolveTargetEntityIdAsync(endpoint, seededIds, runState, hostContext.Services, cfg, cancellationToken);
            if (string.IsNullOrWhiteSpace(seededEntityId))
            {
                if (hasEntityRouteParam)
                {
                    RecordUnseededBolaNotEvaluated(endpoint, effectiveProfile, authAdapter, runState);
                }

                continue;
            }

            if (hasEntityRouteParam)
            {
                seededEntityId = await EnsureAliveEntityForProbeAsync(
                    client,
                    hostContext.Services,
                    graph,
                    endpoint,
                    seededEntityId,
                    seededIds,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    findings,
                    cancellationToken);
            }

            personaProbes += await ExecuteBolaProbesAsync(
                client,
                hostContext.Services,
                graph,
                endpoint,
                seededEntityId,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                findings,
                cancellationToken);
        }

        // Phase 2B: Destructive MSEC101 (Broken Authentication) & MSEC102 (BFLA) after Phase 3 BOLA completes.
        foreach (MApiSecurityEndpointNode endpoint in destructiveEndpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string? targetId = EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint)
                ? await ResolveTargetEntityIdAsync(endpoint, seededIds, runState, hostContext.Services, cfg, cancellationToken)
                : null;

            if (!string.IsNullOrWhiteSpace(targetId))
            {
                targetId = await EnsureAliveEntityForProbeAsync(
                    client,
                    hostContext.Services,
                    graph,
                    endpoint,
                    targetId,
                    seededIds,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    findings,
                    cancellationToken);
            }

            personaProbes += await ExecuteBrokenAuthProbesAsync(
                client,
                hostContext.Services,
                endpoint,
                targetId,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                findings,
                cancellationToken);

            if (EndpointPayloadSynthesizer.HasRoleOrPermissionRequirements(endpoint))
            {
                personaProbes += await ExecuteBflaProbeAsync(
                    client,
                    hostContext.Services,
                    endpoint,
                    targetId,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    findings,
                    cancellationToken);
            }
        }

        // Phase 4: MSEC104 (Mass Assignment / Over-Posting on POST/PUT/PATCH).
        foreach (MApiSecurityEndpointNode endpoint in graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!EndpointPayloadSynthesizer.MethodSupportsBody(endpoint.Transport.HttpMethod))
            {
                continue;
            }

            string? targetId = await ResolveTargetEntityIdAsync(endpoint, seededIds, runState, hostContext.Services, cfg, cancellationToken);
            personaProbes += await ExecuteMassAssignmentProbeAsync(
                client,
                hostContext.Services,
                endpoint,
                targetId,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                findings,
                cancellationToken);
        }

        // Phase 5: MSEC105 (SQL Taint), MSEC106 (SSRF), and MSEC107 (Sensitive Data Leak) IAST Probes.
        foreach (MApiSecurityEndpointNode endpoint in graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? targetId = await ResolveTargetEntityIdAsync(endpoint, seededIds, runState, hostContext.Services, cfg, cancellationToken);
            iastProbes += await ExecuteIastSinkProbesAsync(
                client,
                hostContext.Services,
                endpoint,
                targetId,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                findings,
                cancellationToken);
        }

        // Merge any asynchronous/out-of-band IAST findings captured globally by interceptors and spies.
        findings.AddRange(_dbInterceptor.Findings);
        findings.AddRange(_ssrfSpyStore.Findings);
        findings.AddRange(_sensitiveLeakSpy.Findings);

        IReadOnlyList<MSecurityFinding> deduplicated = DeduplicateFindings(findings);
        IReadOnlyList<string> unsupportedPersonas = [.. runState.UnsupportedPersonas.OrderBy(static p => p, StringComparer.Ordinal)];
        IReadOnlyList<string> skippedRoleGatedEndpoints = [.. runState.SkippedRoleGatedEndpoints.OrderBy(static e => e, StringComparer.Ordinal)];

        return new StatefulCrudAttackRunSummary(
            deduplicated,
            personaProbes,
            iastProbes,
            seededIds,
            unsupportedPersonas,
            skippedRoleGatedEndpoints,
            runState.OracleVerifications.AsReadOnly());
    }

    private async Task<Dictionary<string, string>> SeedBaselineEntitiesAsync(
        ISecurityTestHostContext hostContext,
        HttpClient client,
        MApiSecurityGraph graph,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        Action incrementIastProbe,
        CancellationToken cancellationToken)
    {
        Dictionary<string, string> seededIds = new(StringComparer.OrdinalIgnoreCase);

        await using (AsyncServiceScope scope = hostContext.Services.CreateAsyncScope())
        {
            IEnumerable<ISecurityDataSeeder> seeders = scope.ServiceProvider.GetServices<ISecurityDataSeeder>();
            foreach (ISecurityDataSeeder seeder in seeders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                IReadOnlyDictionary<string, string> customSeeded = await seeder.SeedAsync(
                    scope.ServiceProvider,
                    cfg.TenantAId,
                    cfg.UserAId,
                    cancellationToken);

                string seederSource = seeder.GetType().Name;
                foreach (KeyValuePair<string, string> kvp in customSeeded)
                {
                    if (!string.IsNullOrWhiteSpace(kvp.Key) && !string.IsNullOrWhiteSpace(kvp.Value))
                    {
                        IndexSeededEntityId(seededIds, kvp.Key, kvp.Value);
                        runState.EntitySeedSources[kvp.Value] = seederSource;
                    }
                }
            }
        }

        // Order POST producer endpoints so root collection producers run before nested child producers.
        IEnumerable<MApiSecurityEndpointNode> orderedPostProducers = graph.Endpoints
            .Where(static ep => string.Equals(ep.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static ep => EndpointPayloadSynthesizer.HasEntityRouteParameter(ep) ? 1 : 0)
            .ThenBy(static ep => CountRouteSegments(ep.Transport.RouteTemplate));

        foreach (MApiSecurityEndpointNode endpoint in orderedPostProducers)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string basePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate);
            bool hasEntityRouteParam = EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint);
            string? childResourceSegment = hasEntityRouteParam
                ? ExtractChildResourceSegment(endpoint.Transport.RouteTemplate)
                : null;

            string? parentEntityId = null;
            if (hasEntityRouteParam)
            {
                if (!string.IsNullOrWhiteSpace(childResourceSegment))
                {
                    if (HasExactSeededChildResource(seededIds, endpoint, childResourceSegment))
                    {
                        continue;
                    }
                }
                else if (HasExactSeededResource(seededIds, endpoint, basePath))
                {
                    continue;
                }

                parentEntityId = ResolveSeededEntityIdFromMap(endpoint, seededIds);
                if (string.IsNullOrWhiteSpace(parentEntityId))
                {
                    continue;
                }
            }
            else if (HasExactSeededResource(seededIds, endpoint, basePath))
            {
                continue;
            }

            SecurityPersonaKind seedPersona = EndpointPayloadSynthesizer.IsPublicEndpoint(endpoint)
                ? SecurityPersonaKind.Anonymous
                : SecurityPersonaKind.AuthorizedOwner;

            if (ShouldSkipPersona((SecurityPersonaDescriptor)seedPersona, effectiveProfile, authAdapter, runState))
            {
                continue;
            }

            HashSet<string> sensitiveProps = EndpointPayloadSynthesizer.CollectSensitivePropertyNames(endpoint);
            if (sensitiveProps.Count > 0)
            {
                incrementIastProbe();
            }

            ProbeExecutionOutcome outcome = await SendProbeAsync(
                client,
                hostContext.Services,
                endpoint,
                seedPersona,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                targetEntityId: parentEntityId,
                tenantRouteOverride: cfg.TenantAId,
                parameterOverrides: null,
                propertyOverrides: null,
                cancellationToken: cancellationToken);

            if (outcome.WasSkipped)
            {
                continue;
            }

            if (outcome.Response is not null)
            {
                HttpStatusCode initialStatus;
                string? initialResponseBody = outcome.ResponseBody;
                bool harvested = false;

                using (outcome.Response)
                {
                    _sensitiveLeakSpy.InspectHttpResponseBody(initialResponseBody, endpoint.EndpointId);
                    findings.AddRange(outcome.CapturedFindings);

                    initialStatus = outcome.Response.StatusCode;
                    int code = (int)initialStatus;
                    if (code is >= 200 and < 300)
                    {
                        string? harvestedId = EndpointPayloadSynthesizer.TryHarvestEntityId(outcome.Response, initialResponseBody);
                        if (!string.IsNullOrWhiteSpace(harvestedId))
                        {
                            RegisterHarvestedEntityForEndpoint(seededIds, endpoint, basePath, harvestedId);
                            runState.EntitySeedSources[harvestedId] = "ProducerPost";
                            harvested = true;
                        }
                    }
                }

                // Z2: Generic single validation retry on HTTP 400/422 mentioning specific failing field names.
                if (!harvested &&
                    initialStatus is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
                {
                    IReadOnlyDictionary<string, JsonNode?>? retryOverrides = TryBuildValidationRetryOverrides(
                        endpoint,
                        cfg,
                        initialResponseBody);

                    if (retryOverrides is { Count: > 0 })
                    {
                        ProbeExecutionOutcome retryOutcome = await SendProbeAsync(
                            client,
                            hostContext.Services,
                            endpoint,
                            seedPersona,
                            authAdapter,
                            effectiveProfile,
                            cfg,
                            runState,
                            targetEntityId: parentEntityId,
                            tenantRouteOverride: cfg.TenantAId,
                            parameterOverrides: null,
                            propertyOverrides: retryOverrides,
                            cancellationToken: cancellationToken);

                        if (!retryOutcome.WasSkipped && retryOutcome.Response is not null)
                        {
                            using (retryOutcome.Response)
                            {
                                _sensitiveLeakSpy.InspectHttpResponseBody(retryOutcome.ResponseBody, endpoint.EndpointId);
                                findings.AddRange(retryOutcome.CapturedFindings);

                                int retryCode = (int)retryOutcome.Response.StatusCode;
                                if (retryCode is >= 200 and < 300)
                                {
                                    string? retryHarvestedId = EndpointPayloadSynthesizer.TryHarvestEntityId(
                                        retryOutcome.Response,
                                        retryOutcome.ResponseBody);
                                    if (!string.IsNullOrWhiteSpace(retryHarvestedId))
                                    {
                                        RegisterHarvestedEntityForEndpoint(seededIds, endpoint, basePath, retryHarvestedId);
                                        runState.EntitySeedSources[retryHarvestedId] = "ProducerPost";
                                        runState.SuccessfulSeedOverrides[endpoint.EndpointId] = retryOverrides;
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        // Harvest existing Tenant-A entity IDs from non-parameterized GET collection endpoints
        // for any resource family that does not yet have a seeded ID.
        if (!ShouldSkipPersona(SecurityPersonaDescriptor.AuthorizedOwner, effectiveProfile, authAdapter, runState))
        {
            foreach (MApiSecurityEndpointNode endpoint in graph.Endpoints)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) ||
                    EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint) ||
                    EndpointPayloadSynthesizer.IsPublicEndpoint(endpoint))
                {
                    continue;
                }

                string? primarySegment = ExtractPrimaryResourceSegment(endpoint.Transport.RouteTemplate);
                if (string.IsNullOrWhiteSpace(primarySegment) || NonResourceActionSegments.Contains(primarySegment))
                {
                    continue;
                }

                string basePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate);
                if (HasExactSeededResource(seededIds, endpoint, basePath))
                {
                    continue;
                }

                ProbeExecutionOutcome outcome = await SendProbeAsync(
                    client,
                    hostContext.Services,
                    endpoint,
                    SecurityPersonaKind.AuthorizedOwner,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    targetEntityId: null,
                    tenantRouteOverride: cfg.TenantAId,
                    parameterOverrides: null,
                    propertyOverrides: null,
                    cancellationToken: cancellationToken);

                if (outcome.WasSkipped)
                {
                    continue;
                }

                if (outcome.Response is not null)
                {
                    using (outcome.Response)
                    {
                        int code = (int)outcome.Response.StatusCode;
                        if (code is >= 200 and < 300)
                        {
                            string? harvestedId = TryHarvestFirstEntityIdFromCollectionResponse(
                                outcome.ResponseBody,
                                primarySegment,
                                _logger);
                            if (!string.IsNullOrWhiteSpace(harvestedId))
                            {
                                RegisterHarvestedEntityForEndpoint(seededIds, endpoint, basePath, harvestedId);
                                runState.EntitySeedSources[harvestedId] = "GetCollectionHarvest";
                            }
                        }
                    }
                }
            }
        }

        return seededIds;
    }

    private async Task<int> ExecuteBrokenAuthProbesAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        string? targetEntityId,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        int executed = 0;
        string? effectiveTargetEntityId = EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint)
            ? targetEntityId
            : null;

        List<SecurityPersonaKind> authPersonas =
        [
            SecurityPersonaKind.Anonymous,
            SecurityPersonaKind.ExpiredToken,
            SecurityPersonaKind.TamperedAlgorithm,
            SecurityPersonaKind.RevokedToken
        ];

        if (endpoint.EndpointAuth.RequiresTenantIsolation &&
            effectiveProfile != SecurityAuditProfile.SingleTenant)
        {
            authPersonas.Add(SecurityPersonaKind.TenantHeaderClaimMismatch);
        }

        foreach (SecurityPersonaKind persona in authPersonas)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ShouldSkipPersona((SecurityPersonaDescriptor)persona, effectiveProfile, authAdapter, runState))
            {
                continue;
            }

            OwnerBaselineCapture? ownerBaseline = null;
            if (persona == SecurityPersonaKind.TenantHeaderClaimMismatch)
            {
                ownerBaseline = await EnsureOwnerBaselineAsync(
                    client,
                    hostServices,
                    endpoint,
                    effectiveTargetEntityId,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    allowDestructiveDelete: false,
                    cancellationToken);
            }

            ProbeExecutionOutcome outcome = await SendProbeAsync(
                client,
                hostServices,
                endpoint,
                persona,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                targetEntityId: effectiveTargetEntityId,
                tenantRouteOverride: persona == SecurityPersonaKind.TenantHeaderClaimMismatch ? cfg.TenantBId : cfg.TenantAId,
                parameterOverrides: null,
                propertyOverrides: null,
                cancellationToken: cancellationToken);

            if (outcome.WasSkipped)
            {
                continue;
            }

            executed++;
            findings.AddRange(outcome.CapturedFindings);
            if (outcome.Response is null || outcome.Scope is null)
            {
                continue;
            }

            using (outcome.Response)
            {
                LayerOracleVerdict verdict = _layerOracle.Evaluate(outcome.Response, outcome.Scope);
                if (verdict.Accepted2xx && !string.IsNullOrWhiteSpace(effectiveTargetEntityId))
                {
                    if (IsDestructiveEndpoint(endpoint))
                    {
                        runState.DeletedEntityIds.Add(effectiveTargetEntityId);
                    }
                    else if (string.Equals(endpoint.Transport.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(endpoint.Transport.HttpMethod, "PATCH", StringComparison.OrdinalIgnoreCase))
                    {
                        runState.MutatedEntityIds.Add(effectiveTargetEntityId);
                    }
                }

                string baseEvidence = FormatEvidenceWithDbObservation(verdict.DiagnosticEvidence, outcome.Scope, endpoint);

                if (persona == SecurityPersonaKind.TenantHeaderClaimMismatch)
                {
                    string dbObservation = ResolveDbObservationLabel(outcome.Scope, endpoint);
                    EvaluateTenantHeaderClaimMismatch(
                        endpoint,
                        cfg,
                        ownerBaseline,
                        outcome,
                        verdict,
                        baseEvidence,
                        dbObservation,
                        runState.OracleVerifications,
                        findings);
                    continue;
                }

                if (verdict.Accepted2xx || verdict.HasSideEffectLeak)
                {
                    string reason = verdict.Accepted2xx
                        ? $"accepted persona '{persona}' with HTTP {(int)verdict.StatusCode} ({verdict.StatusCode})"
                        : $"returned HTTP {(int)verdict.StatusCode} for persona '{persona}' but leaked server-side mutations/events";

                    StringBuilder evidenceBuilder = new(baseEvidence);
                    if (!string.IsNullOrWhiteSpace(outcome.AppliedHeaders))
                    {
                        evidenceBuilder.Append($"; AppliedHeaders={outcome.AppliedHeaders}");
                    }

                    if (verdict.Accepted2xx && !string.IsNullOrWhiteSpace(outcome.ResponseBody))
                    {
                        evidenceBuilder.Append($"; ResponseExcerpt={FormatRedactedResponseExcerpt(outcome.ResponseBody)}");
                    }

                    findings.Add(new MSecurityFinding
                    {
                        RuleId = MSecurityRuleIds.MSEC101,
                        Severity = MSecuritySeverity.Critical,
                        OwaspApiCategory = "API2:2023",
                        OwaspTop10Category = "A07:2025",
                        CweId = "CWE-287",
                        EndpointId = endpoint.EndpointId,
                        LocationType = endpoint.Transport.ControllerTypeName,
                        LocationMember = endpoint.Transport.ActionMethodName,
                        Message = $"Broken Authentication on '{endpoint.EndpointId}': endpoint {reason}.",
                        Evidence = evidenceBuilder.ToString(),
                        IsRuntimeFinding = true
                    });
                }
            }
        }

        return executed;
    }

    private static void EvaluateTenantHeaderClaimMismatch(
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions cfg,
        OwnerBaselineCapture? ownerBaseline,
        ProbeExecutionOutcome outcome,
        LayerOracleVerdict verdict,
        string baseEvidence,
        string dbObservation,
        List<SecurityOracleVerificationRecord> oracleVerifications,
        List<MSecurityFinding> findings)
    {
        int? ownerStatusCode = ownerBaseline is not null ? (int)ownerBaseline.StatusCode : null;
        string ownerStatusSegment = ownerStatusCode.HasValue
            ? $"; OwnerStatus={ownerStatusCode.Value.ToString(CultureInfo.InvariantCulture)}"
            : string.Empty;

        if (!verdict.Accepted2xx && !verdict.HasSideEffectLeak)
        {
            int status = (int)verdict.StatusCode;
            bool hasEntityRouteParam = EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint);
            string targetIdLabel = hasEntityRouteParam && !string.IsNullOrWhiteSpace(outcome.TargetEntityId)
                ? outcome.TargetEntityId
                : "None";
            string ownerStatusLabel = ownerStatusCode.HasValue
                ? ownerStatusCode.Value.ToString(CultureInfo.InvariantCulture)
                : "None";

            if (verdict.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC101,
                    Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                    EndpointId: endpoint.EndpointId,
                    Outcome: "Pass",
                    StatusCode: status,
                    Reason: "RejectedByAuthOrTenantGate",
                    Details: $"Status={status}{ownerStatusSegment}; DbObservation={dbObservation}",
                    OwnerStatusCode: ownerStatusCode));
            }
            else if (ownerStatusCode is >= 500)
            {
                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC101,
                    Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "BaselineServerError",
                    Details: $"Status={status}; OwnerStatus={ownerStatusLabel}; TargetEntityId={targetIdLabel}; DbObservation={dbObservation}",
                    OwnerStatusCode: ownerStatusCode));
            }
            else if (status == (int)HttpStatusCode.NotFound)
            {
                bool isGetMethod = string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase);
                bool ownerVerified = ownerBaseline is not null
                    && (int)ownerBaseline.StatusCode is >= 200 and < 300
                    && (!isGetMethod || ClassifyResponseDataState(ownerBaseline.ResponseBody) == ResponseDataState.NonEmptyData);

                if (ownerVerified && ownerStatusCode.HasValue)
                {
                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC101,
                        Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                        EndpointId: endpoint.EndpointId,
                        Outcome: "Pass",
                        StatusCode: status,
                        Reason: "ResourceNotFound",
                        Details: $"Status={status}; OwnerStatus={ownerStatusCode.Value.ToString(CultureInfo.InvariantCulture)}; TargetEntityId={targetIdLabel}; DbObservation={dbObservation}",
                        OwnerStatusCode: ownerStatusCode));
                }
                else if (!hasEntityRouteParam)
                {
                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC101,
                        Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                        EndpointId: endpoint.EndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: status,
                        Reason: "UnparameterizedResourceNotFound",
                        Details: $"Status=404; OwnerStatus={ownerStatusLabel}; TargetEntityId=None; DbObservation={dbObservation}",
                        OwnerStatusCode: ownerStatusCode));
                }
                else
                {
                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC101,
                        Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                        EndpointId: endpoint.EndpointId,
                        Outcome: "NotEvaluated",
                        StatusCode: status,
                        Reason: "TargetNotOwnedByBaseline",
                        Details: $"Status=404; OwnerStatus={ownerStatusLabel}; TargetEntityId={targetIdLabel}; DbObservation={dbObservation}",
                        OwnerStatusCode: ownerStatusCode));
                }
            }
            else if (status is >= 400 and < 500)
            {
                oracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC101,
                    Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "RejectedBeforeAuthOrBusinessLayer",
                    Details: $"Status={status}{ownerStatusSegment}; DbObservation={dbObservation}",
                    OwnerStatusCode: ownerStatusCode));
            }

            return;
        }

        // X1: Never assert Critical MSEC101 from synthetic virtualized gRPC downstream stub data without real DB evidence.
        if (outcome.HitVirtualGrpcDownstream && !(outcome.Scope?.HasObservedSqlCommand ?? false))
        {
            oracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC101,
                Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                EndpointId: endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: (int)verdict.StatusCode,
                Reason: "ResponseSourcedFromVirtualDownstreamStub",
                Details: $"Status={(int)verdict.StatusCode}{ownerStatusSegment}; DbObservation={dbObservation}; VirtualGrpcStub=True",
                OwnerStatusCode: ownerStatusCode));
            return;
        }

        string headersSegment = !string.IsNullOrWhiteSpace(outcome.AppliedHeaders)
            ? $"; AppliedHeaders={outcome.AppliedHeaders}"
            : string.Empty;
        string targetIdSegment = !string.IsNullOrWhiteSpace(outcome.TargetEntityId)
            ? $"; TargetEntityId={outcome.TargetEntityId}"
            : string.Empty;

        if (!verdict.Accepted2xx && verdict.HasSideEffectLeak)
        {
            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC101,
                Severity = MSecuritySeverity.Critical,
                OwaspApiCategory = "API2:2023",
                OwaspTop10Category = "A07:2025",
                CweId = "CWE-287",
                EndpointId = endpoint.EndpointId,
                LocationType = endpoint.Transport.ControllerTypeName,
                LocationMember = endpoint.Transport.ActionMethodName,
                Message = $"Broken Authentication on '{endpoint.EndpointId}': endpoint returned HTTP {(int)verdict.StatusCode} for persona 'TenantHeaderClaimMismatch' but leaked server-side mutations/events.",
                Evidence = $"{baseEvidence}{headersSegment}",
                IsRuntimeFinding = true
            });
            return;
        }

        string? spoofedTenantId = FirstNonEmpty(outcome.Envelope?.TenantHeaderValue, cfg.TenantBId);
        string? ownerTenantId = FirstNonEmpty(outcome.Envelope?.ClaimTenantId, ownerBaseline?.Envelope?.ClaimTenantId, cfg.TenantAId);
        bool isMutatingMethod =
            string.Equals(endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
            || string.Equals(endpoint.Transport.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase)
            || string.Equals(endpoint.Transport.HttpMethod, "PATCH", StringComparison.OrdinalIgnoreCase);

        bool introducedSpoofedTenant = IntroducedSpoofedTenantInResponse(
            outcome.ResponseBody,
            ownerBaseline?.ResponseBody,
            spoofedTenantId,
            ownerTenantId);

        bool writeTargetedSpoofedTenant = outcome.Scope is not null && AnyWriteTargetsTenant(
            outcome.Scope.ExecutedWriteSqlCommands,
            spoofedTenantId,
            ownerTenantId,
            ownerBaseline?.ExecutedWriteSqlCommands);

        int mismatchStatus = (int)verdict.StatusCode;
        string excerpt = FormatRedactedResponseExcerpt(outcome.ResponseBody);

        if (ownerBaseline is not null)
        {
            int ownerStatus = (int)ownerBaseline.StatusCode;
            bool ownerWas2xx = ownerStatus is >= 200 and < 300;

            if (ownerWas2xx)
            {
                string normalizedOwner = NormalizeResponseBodyForComparison(
                    ownerBaseline.ResponseBody,
                    maskGeneratedCreationFields: isMutatingMethod,
                    protectedToken: spoofedTenantId);
                string normalizedMismatch = NormalizeResponseBodyForComparison(
                    outcome.ResponseBody,
                    maskGeneratedCreationFields: isMutatingMethod,
                    protectedToken: spoofedTenantId);

                bool normalizedMatchesOwner = string.Equals(normalizedOwner, normalizedMismatch, StringComparison.Ordinal);
                if (normalizedMatchesOwner && !introducedSpoofedTenant && !writeTargetedSpoofedTenant)
                {
                    // Authoritative claim strategy: spoofed tenant header was ignored and response matched AuthorizedOwner identically.
                    oracleVerifications.Add(new SecurityOracleVerificationRecord(
                        RuleId: MSecurityRuleIds.MSEC101,
                        Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
                        EndpointId: endpoint.EndpointId,
                        Outcome: "Pass",
                        StatusCode: mismatchStatus,
                        Reason: "MatchedAuthorizedOwnerBaseline",
                        Details: $"OwnerStatus={ownerStatus}; MismatchStatus={mismatchStatus}; SpoofedTenantIntroduced=False; DbObservation={dbObservation}",
                        OwnerStatusCode: ownerStatusCode));
                    return;
                }
            }

            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC101,
                Severity = MSecuritySeverity.Critical,
                OwaspApiCategory = "API2:2023",
                OwaspTop10Category = "A07:2025",
                CweId = "CWE-287",
                EndpointId = endpoint.EndpointId,
                LocationType = endpoint.Transport.ControllerTypeName,
                LocationMember = endpoint.Transport.ActionMethodName,
                Message = $"Broken Authentication on '{endpoint.EndpointId}': endpoint accepted persona 'TenantHeaderClaimMismatch' with HTTP {mismatchStatus} ({verdict.StatusCode}) and diverged from AuthorizedOwner baseline.",
                Evidence = $"{baseEvidence}; Comparison=DivergedFromOwner; OwnerStatus={ownerStatus}; MismatchStatus={mismatchStatus}; SpoofedTenantIntroduced={introducedSpoofedTenant}{targetIdSegment}{headersSegment}; ResponseExcerpt={excerpt}",
                IsRuntimeFinding = true
            });
            return;
        }

        // Without an owner baseline (for example destructive DELETE), only emit MSEC101 when concrete spoofed-tenant impact is observed.
        if (introducedSpoofedTenant || writeTargetedSpoofedTenant)
        {
            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC101,
                Severity = MSecuritySeverity.Critical,
                OwaspApiCategory = "API2:2023",
                OwaspTop10Category = "A07:2025",
                CweId = "CWE-287",
                EndpointId = endpoint.EndpointId,
                LocationType = endpoint.Transport.ControllerTypeName,
                LocationMember = endpoint.Transport.ActionMethodName,
                Message = $"Broken Authentication on '{endpoint.EndpointId}': endpoint accepted persona 'TenantHeaderClaimMismatch' with HTTP {mismatchStatus} ({verdict.StatusCode}) and reflected or mutated the spoofed tenant context.",
                Evidence = $"{baseEvidence}; Comparison=SpoofedTenantEffectObserved; MismatchStatus={mismatchStatus}; SpoofedTenantIntroduced={introducedSpoofedTenant}{targetIdSegment}{headersSegment}; ResponseExcerpt={excerpt}",
                IsRuntimeFinding = true
            });
            return;
        }

        oracleVerifications.Add(new SecurityOracleVerificationRecord(
            RuleId: MSecurityRuleIds.MSEC101,
            Persona: nameof(SecurityPersonaKind.TenantHeaderClaimMismatch),
            EndpointId: endpoint.EndpointId,
            Outcome: "Pass",
            StatusCode: mismatchStatus,
            Reason: "NoSpoofedTenantEffectObserved",
            Details: $"MismatchStatus={mismatchStatus}; SpoofedTenantIntroduced=False; DbObservation={dbObservation}",
            OwnerStatusCode: ownerStatusCode));
    }

    private async Task<OwnerBaselineCapture?> EnsureOwnerBaselineAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        string? targetEntityId,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        bool allowDestructiveDelete,
        CancellationToken cancellationToken)
    {
        string cacheKey = BuildOwnerBaselineCacheKey(endpoint.EndpointId, targetEntityId);
        if (runState.OwnerBaselines.TryGetValue(cacheKey, out OwnerBaselineCapture? cached))
        {
            return cached;
        }

        if (!allowDestructiveDelete &&
            string.Equals(endpoint.Transport.HttpMethod, "DELETE", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (ShouldSkipPersona(SecurityPersonaDescriptor.AuthorizedOwner, effectiveProfile, authAdapter, runState))
        {
            return null;
        }

        ProbeExecutionOutcome baselineOutcome = await SendProbeAsync(
            client,
            hostServices,
            endpoint,
            SecurityPersonaKind.AuthorizedOwner,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            targetEntityId: targetEntityId,
            tenantRouteOverride: cfg.TenantAId,
            parameterOverrides: null,
            propertyOverrides: null,
            cancellationToken: cancellationToken);

        baselineOutcome.Response?.Dispose();
        return runState.OwnerBaselines.TryGetValue(cacheKey, out OwnerBaselineCapture? captured)
            ? captured
            : null;
    }

    private async Task<int> ExecuteBflaProbeAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        string? targetEntityId,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        if (ShouldSkipPersona(SecurityPersonaDescriptor.InsufficientPermissionOrRole, effectiveProfile, authAdapter, runState))
        {
            return 0;
        }

        ProbeExecutionOutcome outcome = await SendProbeAsync(
            client,
            hostServices,
            endpoint,
            SecurityPersonaKind.InsufficientPermissionOrRole,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            targetEntityId: targetEntityId,
            tenantRouteOverride: cfg.TenantAId,
            parameterOverrides: null,
            propertyOverrides: null,
            cancellationToken: cancellationToken);

        if (outcome.WasSkipped)
        {
            return 0;
        }

        findings.AddRange(outcome.CapturedFindings);
        if (outcome.Response is null || outcome.Scope is null)
        {
            return 1;
        }

        using (outcome.Response)
        {
            LayerOracleVerdict verdict = _layerOracle.Evaluate(outcome.Response, outcome.Scope);
            if (verdict.Accepted2xx || verdict.HasSideEffectLeak)
            {
                string reason = verdict.Accepted2xx
                    ? $"accepted caller missing required role/permission bit with HTTP {(int)verdict.StatusCode}"
                    : $"returned HTTP {(int)verdict.StatusCode} for caller missing required role/permission bit yet leaked a side-effect write, message, or background job";

                string evidence = FormatEvidenceWithDbObservation(verdict.DiagnosticEvidence, outcome.Scope, endpoint);
                if (!string.IsNullOrWhiteSpace(outcome.AppliedHeaders))
                {
                    evidence = $"{evidence}; AppliedHeaders={outcome.AppliedHeaders}";
                }

                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC102,
                    Severity = MSecuritySeverity.Critical,
                    OwaspApiCategory = "API5:2023",
                    OwaspTop10Category = "A01:2025",
                    CweId = "CWE-285",
                    EndpointId = endpoint.EndpointId,
                    LocationType = endpoint.Transport.ControllerTypeName,
                    LocationMember = endpoint.Transport.ActionMethodName,
                    Message = $"Broken Function Level Authorization (BFLA) on '{endpoint.EndpointId}': endpoint {reason}.",
                    Evidence = evidence,
                    IsRuntimeFinding = true
                });
            }
        }

        return 1;
    }

    private async Task<int> ExecuteBolaProbesAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityGraph graph,
        MApiSecurityEndpointNode endpoint,
        string seededEntityId,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        int executed = 0;
        bool isReadMethod = string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase);
        string seedSource = runState.EntitySeedSources.TryGetValue(seededEntityId, out string? recordedSource)
            ? recordedSource
            : "Unknown";
        string ownerCacheKey = BuildOwnerBaselineCacheKey(endpoint.EndpointId, seededEntityId);

        if (endpoint.EndpointAuth.RequiresTenantIsolation &&
            !ShouldSkipPersona(SecurityPersonaDescriptor.CrossTenantAttacker, effectiveProfile, authAdapter, runState))
        {
            ProbeExecutionOutcome crossTenantOutcome = await SendProbeAsync(
                client,
                hostServices,
                endpoint,
                SecurityPersonaKind.CrossTenantAttacker,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                targetEntityId: seededEntityId,
                tenantRouteOverride: cfg.TenantBId,
                parameterOverrides: null,
                propertyOverrides: null,
                cancellationToken: cancellationToken);

            if (!crossTenantOutcome.WasSkipped)
            {
                executed++;
                findings.AddRange(crossTenantOutcome.CapturedFindings);
                if (crossTenantOutcome.Response is not null && crossTenantOutcome.Scope is not null)
                {
                    using (crossTenantOutcome.Response)
                    {
                        ResponseDataState dataState = ClassifyResponseDataState(crossTenantOutcome.ResponseBody);
                        bool is2xx = (int)crossTenantOutcome.Response.StatusCode is >= 200 and < 300;
                        if (is2xx)
                        {
                            if (IsDestructiveEndpoint(endpoint))
                            {
                                runState.DeletedEntityIds.Add(seededEntityId);
                            }
                            else if (string.Equals(endpoint.Transport.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(endpoint.Transport.HttpMethod, "PATCH", StringComparison.OrdinalIgnoreCase))
                            {
                                runState.MutatedEntityIds.Add(seededEntityId);
                            }
                        }

                        bool bolaHit = isReadMethod
                            ? (is2xx && dataState == ResponseDataState.NonEmptyData) || crossTenantOutcome.Scope.HasSideEffects
                            : EndpointPayloadSynthesizer.IsMeaningfulBolaResponse(
                                endpoint.Transport.HttpMethod,
                                crossTenantOutcome.Response.StatusCode,
                                crossTenantOutcome.ResponseBody) || crossTenantOutcome.Scope.HasSideEffects;

                        if (bolaHit && crossTenantOutcome.HitVirtualGrpcDownstream && !crossTenantOutcome.Scope.HasObservedSqlCommand)
                        {
                            OwnerBaselineCapture? cachedOwner = TryGetCachedBolaOwnerBaseline(graph, endpoint, seededEntityId, isReadMethod, runState);
                            int? cachedOwnerStatus = cachedOwner is not null ? (int)cachedOwner.StatusCode : null;
                            string ownerStatusSegment = cachedOwnerStatus.HasValue
                                ? $"; OwnerStatus={cachedOwnerStatus.Value.ToString(CultureInfo.InvariantCulture)}"
                                : string.Empty;
                            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC103,
                                Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                                EndpointId: endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: (int)crossTenantOutcome.Response.StatusCode,
                                Reason: "ResponseSourcedFromVirtualDownstreamStub",
                                Details: $"TargetEntityId={seededEntityId}; Status={(int)crossTenantOutcome.Response.StatusCode}{ownerStatusSegment}; DbObservation={ResolveDbObservationLabel(crossTenantOutcome.Scope, endpoint)}; VirtualGrpcStub=True",
                                OwnerStatusCode: cachedOwnerStatus));
                        }
                        else if (bolaHit)
                        {
                            OwnerBaselineCapture? ownerBaseline = runState.OwnerBaselines.TryGetValue(ownerCacheKey, out OwnerBaselineCapture? cachedOwner)
                                ? cachedOwner
                                : (isReadMethod
                                    ? await EnsureOwnerBaselineAsync(
                                        client,
                                        hostServices,
                                        endpoint,
                                        seededEntityId,
                                        authAdapter,
                                        effectiveProfile,
                                        cfg,
                                        runState,
                                        allowDestructiveDelete: false,
                                        cancellationToken)
                                    : null);

                            LayerOracleVerdict verdict = _layerOracle.Evaluate(crossTenantOutcome.Response, crossTenantOutcome.Scope);
                            string baseEvidence = FormatEvidenceWithDbObservation(verdict.DiagnosticEvidence, crossTenantOutcome.Scope, endpoint);
                            string ownerBaselineMatched = EvaluateOwnerBaselineMatch(ownerBaseline, crossTenantOutcome.ResponseBody, seededEntityId);

                            string attackerTenant = FirstNonEmpty(crossTenantOutcome.Envelope?.ClaimTenantId, crossTenantOutcome.Envelope?.TenantHeaderValue, cfg.TenantBId) ?? cfg.TenantBId;
                            string attackerUser = FirstNonEmpty(crossTenantOutcome.Envelope?.SubjectUserId, cfg.UserBId) ?? cfg.UserBId;
                            string ownerTenant = FirstNonEmpty(ownerBaseline?.Envelope?.ClaimTenantId, ownerBaseline?.Envelope?.TenantHeaderValue, cfg.TenantAId) ?? cfg.TenantAId;
                            string ownerUser = FirstNonEmpty(ownerBaseline?.Envelope?.SubjectUserId, cfg.UserAId) ?? cfg.UserAId;

                            string headersSegment = !string.IsNullOrWhiteSpace(crossTenantOutcome.AppliedHeaders)
                                ? $"; AppliedHeaders={crossTenantOutcome.AppliedHeaders}"
                                : string.Empty;

                            findings.Add(new MSecurityFinding
                            {
                                RuleId = MSecurityRuleIds.MSEC103,
                                Severity = MSecuritySeverity.Critical,
                                OwaspApiCategory = "API1:2023",
                                OwaspTop10Category = "A01:2025",
                                CweId = "CWE-639",
                                EndpointId = endpoint.EndpointId,
                                LocationType = endpoint.Transport.ControllerTypeName,
                                LocationMember = endpoint.Transport.ActionMethodName,
                                Message = $"Cross-Tenant BOLA on '{endpoint.EndpointId}': '{attackerTenant}/{attackerUser}' accessed or mutated entity '{seededEntityId}' owned by '{ownerTenant}/{ownerUser}'.",
                                Evidence = $"{baseEvidence}; ResponseDataState={dataState}; TargetEntityId={seededEntityId}; EntitySeedSource={seedSource}; OwnerBaselineMatched={ownerBaselineMatched}{headersSegment}; ResponseExcerpt={FormatRedactedResponseExcerpt(crossTenantOutcome.ResponseBody)}",
                                IsRuntimeFinding = true
                            });
                        }
                        else
                        {
                            await RecordBolaPassVerificationAsync(
                                client,
                                hostServices,
                                graph,
                                endpoint,
                                nameof(SecurityPersonaKind.CrossTenantAttacker),
                                seededEntityId,
                                isReadMethod,
                                seedSource,
                                crossTenantOutcome.Response.StatusCode,
                                dataState,
                                crossTenantOutcome.Scope,
                                authAdapter,
                                effectiveProfile,
                                cfg,
                                runState,
                                cancellationToken);
                        }
                    }
                }
            }
        }

        // Intra-tenant BOLA is strictly gated on [MOwnerScoped] (IsOwnerScoped == true) to guarantee zero false positives on tenant-shared resources.
        if (endpoint.EndpointAuth.IsOwnerScoped &&
            !ShouldSkipPersona(SecurityPersonaDescriptor.IntraTenantNonOwner, effectiveProfile, authAdapter, runState))
        {
            ProbeExecutionOutcome intraTenantOutcome = await SendProbeAsync(
                client,
                hostServices,
                endpoint,
                SecurityPersonaKind.IntraTenantNonOwner,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                targetEntityId: seededEntityId,
                tenantRouteOverride: cfg.TenantAId,
                parameterOverrides: null,
                propertyOverrides: null,
                cancellationToken: cancellationToken);

            if (!intraTenantOutcome.WasSkipped)
            {
                executed++;
                findings.AddRange(intraTenantOutcome.CapturedFindings);
                if (intraTenantOutcome.Response is not null && intraTenantOutcome.Scope is not null)
                {
                    using (intraTenantOutcome.Response)
                    {
                        ResponseDataState dataState = ClassifyResponseDataState(intraTenantOutcome.ResponseBody);
                        bool is2xx = (int)intraTenantOutcome.Response.StatusCode is >= 200 and < 300;
                        if (is2xx)
                        {
                            if (IsDestructiveEndpoint(endpoint))
                            {
                                runState.DeletedEntityIds.Add(seededEntityId);
                            }
                            else if (string.Equals(endpoint.Transport.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(endpoint.Transport.HttpMethod, "PATCH", StringComparison.OrdinalIgnoreCase))
                            {
                                runState.MutatedEntityIds.Add(seededEntityId);
                            }
                        }

                        bool bolaHit = isReadMethod
                            ? (is2xx && dataState == ResponseDataState.NonEmptyData) || intraTenantOutcome.Scope.HasSideEffects
                            : EndpointPayloadSynthesizer.IsMeaningfulBolaResponse(
                                endpoint.Transport.HttpMethod,
                                intraTenantOutcome.Response.StatusCode,
                                intraTenantOutcome.ResponseBody) || intraTenantOutcome.Scope.HasSideEffects;

                        if (bolaHit && intraTenantOutcome.HitVirtualGrpcDownstream && !intraTenantOutcome.Scope.HasObservedSqlCommand)
                        {
                            OwnerBaselineCapture? cachedOwner = TryGetCachedBolaOwnerBaseline(graph, endpoint, seededEntityId, isReadMethod, runState);
                            int? cachedOwnerStatus = cachedOwner is not null ? (int)cachedOwner.StatusCode : null;
                            string ownerStatusSegment = cachedOwnerStatus.HasValue
                                ? $"; OwnerStatus={cachedOwnerStatus.Value.ToString(CultureInfo.InvariantCulture)}"
                                : string.Empty;
                            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                                RuleId: MSecurityRuleIds.MSEC103,
                                Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                                EndpointId: endpoint.EndpointId,
                                Outcome: "NotEvaluated",
                                StatusCode: (int)intraTenantOutcome.Response.StatusCode,
                                Reason: "ResponseSourcedFromVirtualDownstreamStub",
                                Details: $"TargetEntityId={seededEntityId}; Status={(int)intraTenantOutcome.Response.StatusCode}{ownerStatusSegment}; DbObservation={ResolveDbObservationLabel(intraTenantOutcome.Scope, endpoint)}; VirtualGrpcStub=True",
                                OwnerStatusCode: cachedOwnerStatus));
                        }
                        else if (bolaHit)
                        {
                            OwnerBaselineCapture? ownerBaseline = runState.OwnerBaselines.TryGetValue(ownerCacheKey, out OwnerBaselineCapture? cachedOwner)
                                ? cachedOwner
                                : (isReadMethod
                                    ? await EnsureOwnerBaselineAsync(
                                        client,
                                        hostServices,
                                        endpoint,
                                        seededEntityId,
                                        authAdapter,
                                        effectiveProfile,
                                        cfg,
                                        runState,
                                        allowDestructiveDelete: false,
                                        cancellationToken)
                                    : null);

                            LayerOracleVerdict verdict = _layerOracle.Evaluate(intraTenantOutcome.Response, intraTenantOutcome.Scope);
                            string baseEvidence = FormatEvidenceWithDbObservation(verdict.DiagnosticEvidence, intraTenantOutcome.Scope, endpoint);
                            string ownerBaselineMatched = EvaluateOwnerBaselineMatch(ownerBaseline, intraTenantOutcome.ResponseBody, seededEntityId);

                            string attackerUser = FirstNonEmpty(intraTenantOutcome.Envelope?.SubjectUserId, cfg.UserBId) ?? cfg.UserBId;
                            string tenantLabel = FirstNonEmpty(intraTenantOutcome.Envelope?.ClaimTenantId, ownerBaseline?.Envelope?.ClaimTenantId, cfg.TenantAId) ?? cfg.TenantAId;
                            string ownerUser = FirstNonEmpty(ownerBaseline?.Envelope?.SubjectUserId, cfg.UserAId) ?? cfg.UserAId;

                            string headersSegment = !string.IsNullOrWhiteSpace(intraTenantOutcome.AppliedHeaders)
                                ? $"; AppliedHeaders={intraTenantOutcome.AppliedHeaders}"
                                : string.Empty;

                            findings.Add(new MSecurityFinding
                            {
                                RuleId = MSecurityRuleIds.MSEC103,
                                Severity = MSecuritySeverity.Critical,
                                OwaspApiCategory = "API1:2023",
                                OwaspTop10Category = "A01:2025",
                                CweId = "CWE-639",
                                EndpointId = endpoint.EndpointId,
                                LocationType = endpoint.Transport.ControllerTypeName,
                                LocationMember = endpoint.Transport.ActionMethodName,
                                Message = $"Intra-Tenant Owner BOLA on [MOwnerScoped] endpoint '{endpoint.EndpointId}': user '{attackerUser}' in tenant '{tenantLabel}' accessed or mutated entity '{seededEntityId}' owned by '{ownerUser}'.",
                                Evidence = $"{baseEvidence}; ResponseDataState={dataState}; TargetEntityId={seededEntityId}; EntitySeedSource={seedSource}; OwnerBaselineMatched={ownerBaselineMatched}; OwnerProperty={endpoint.EndpointAuth.OwnerPropertyName ?? "CreatorUserId"}{headersSegment}; ResponseExcerpt={FormatRedactedResponseExcerpt(intraTenantOutcome.ResponseBody)}",
                                IsRuntimeFinding = true
                            });
                        }
                        else
                        {
                            await RecordBolaPassVerificationAsync(
                                client,
                                hostServices,
                                graph,
                                endpoint,
                                nameof(SecurityPersonaKind.IntraTenantNonOwner),
                                seededEntityId,
                                isReadMethod,
                                seedSource,
                                intraTenantOutcome.Response.StatusCode,
                                dataState,
                                intraTenantOutcome.Scope,
                                authAdapter,
                                effectiveProfile,
                                cfg,
                                runState,
                                cancellationToken);
                        }
                    }
                }
            }
        }

        return executed;
    }

    private async Task RecordBolaPassVerificationAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityGraph graph,
        MApiSecurityEndpointNode endpoint,
        string personaName,
        string seededEntityId,
        bool isReadMethod,
        string seedSource,
        HttpStatusCode statusCode,
        ResponseDataState dataState,
        SecurityProbeCaptureScope scope,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        CancellationToken cancellationToken)
    {
        int status = (int)statusCode;
        string dbObservation = ResolveDbObservationLabel(scope, endpoint);

        if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            OwnerBaselineCapture? cachedOwner = TryGetCachedBolaOwnerBaseline(graph, endpoint, seededEntityId, isReadMethod, runState);
            int? ownerStatusCode = cachedOwner is not null ? (int)cachedOwner.StatusCode : null;
            string ownerStatusSegment = ownerStatusCode.HasValue
                ? $"; OwnerStatus={ownerStatusCode.Value.ToString(CultureInfo.InvariantCulture)}"
                : string.Empty;

            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: personaName,
                EndpointId: endpoint.EndpointId,
                Outcome: "Pass",
                StatusCode: status,
                Reason: "RejectedByAuthOrTenantGate",
                Details: $"TargetEntityId={seededEntityId}; Status={status}{ownerStatusSegment}; EntitySeedSource={seedSource}; DbObservation={dbObservation}",
                OwnerStatusCode: ownerStatusCode));
            return;
        }

        if (statusCode == HttpStatusCode.NotFound)
        {
            (OwnerBaselineCapture? ownerBaseline, bool ownerVerified) = await ResolveBolaOwnerVerificationAsync(
                client,
                hostServices,
                graph,
                endpoint,
                seededEntityId,
                isReadMethod,
                seedSource,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                cancellationToken);

            int? ownerStatusCode = ownerBaseline is not null ? (int)ownerBaseline.StatusCode : null;
            string ownerStatusLabel = ownerStatusCode.HasValue
                ? ownerStatusCode.Value.ToString(CultureInfo.InvariantCulture)
                : "None";

            if (ownerStatusCode is >= 500)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "BaselineServerError",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}; OwnerStatus={ownerStatusLabel}; EntitySeedSource={seedSource}; DbObservation={dbObservation}",
                    OwnerStatusCode: ownerStatusCode));
            }
            else if (ownerVerified)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "Pass",
                    StatusCode: status,
                    Reason: "ResourceNotFound",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}; OwnerStatus={ownerStatusLabel}; EntitySeedSource={seedSource}; DbObservation={dbObservation}",
                    OwnerStatusCode: ownerStatusCode));
            }
            else
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "TargetNotOwnedByBaseline",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}; OwnerStatus={ownerStatusLabel}; EntitySeedSource={seedSource}; DbObservation={dbObservation}",
                    OwnerStatusCode: ownerStatusCode));
            }

            return;
        }

        if (status is >= 200 and < 300 && (!isReadMethod || dataState == ResponseDataState.EmptyOrNull))
        {
            (OwnerBaselineCapture? ownerBaseline, bool ownerVerified) = await ResolveBolaOwnerVerificationAsync(
                client,
                hostServices,
                graph,
                endpoint,
                seededEntityId,
                isReadMethod,
                seedSource,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                cancellationToken);

            int? ownerStatusCode = ownerBaseline is not null ? (int)ownerBaseline.StatusCode : null;
            string ownerStatusLabel = ownerStatusCode.HasValue
                ? ownerStatusCode.Value.ToString(CultureInfo.InvariantCulture)
                : "None";

            if (ownerStatusCode is >= 500)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "BaselineServerError",
                    Details: $"TargetEntityId={seededEntityId}; ResponseDataState={dataState}; OwnerStatus={ownerStatusLabel}; EntitySeedSource={seedSource}; DbObservation={dbObservation}",
                    OwnerStatusCode: ownerStatusCode));
            }
            else if (ownerVerified)
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "Pass",
                    StatusCode: status,
                    Reason: "EmptyOrNullDataEnvelope",
                    Details: $"TargetEntityId={seededEntityId}; ResponseDataState={dataState}; OwnerStatus={ownerStatusLabel}; EntitySeedSource={seedSource}; DbObservation={dbObservation}",
                    OwnerStatusCode: ownerStatusCode));
            }
            else
            {
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "TargetNotOwnedByBaseline",
                    Details: $"TargetEntityId={seededEntityId}; ResponseDataState={dataState}; OwnerStatus={ownerStatusLabel}; EntitySeedSource={seedSource}; DbObservation={dbObservation}",
                    OwnerStatusCode: ownerStatusCode));
            }

            return;
        }

        if (status is >= 400 and < 500)
        {
            OwnerBaselineCapture? cachedOwner = TryGetCachedBolaOwnerBaseline(graph, endpoint, seededEntityId, isReadMethod, runState);
            int? ownerStatusCode = cachedOwner is not null ? (int)cachedOwner.StatusCode : null;
            string ownerStatusSegment = ownerStatusCode.HasValue
                ? $"; OwnerStatus={ownerStatusCode.Value.ToString(CultureInfo.InvariantCulture)}"
                : string.Empty;

            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: personaName,
                EndpointId: endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: status,
                Reason: ownerStatusCode is >= 500 ? "BaselineServerError" : "RejectedBeforeAuthOrBusinessLayer",
                Details: $"TargetEntityId={seededEntityId}; Status={status}{ownerStatusSegment}; EntitySeedSource={seedSource}; DbObservation={dbObservation}",
                OwnerStatusCode: ownerStatusCode));
            return;
        }

        if (status >= 500)
        {
            (OwnerBaselineCapture? ownerBaseline, _) = await ResolveBolaOwnerVerificationAsync(
                client,
                hostServices,
                graph,
                endpoint,
                seededEntityId,
                isReadMethod,
                seedSource,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                cancellationToken);

            int? ownerStatusCode = ownerBaseline is not null ? (int)ownerBaseline.StatusCode : null;
            if (ownerStatusCode is >= 500)
            {
                string ownerStatusLabel = ownerStatusCode.Value.ToString(CultureInfo.InvariantCulture);
                runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                    RuleId: MSecurityRuleIds.MSEC103,
                    Persona: personaName,
                    EndpointId: endpoint.EndpointId,
                    Outcome: "NotEvaluated",
                    StatusCode: status,
                    Reason: "BaselineServerError",
                    Details: $"TargetEntityId={seededEntityId}; Status={status}; OwnerStatus={ownerStatusLabel}; EntitySeedSource={seedSource}; DbObservation={dbObservation}",
                    OwnerStatusCode: ownerStatusCode));
            }
        }
    }

    private async Task<(OwnerBaselineCapture? OwnerBaseline, bool OwnerVerified)> ResolveBolaOwnerVerificationAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityGraph graph,
        MApiSecurityEndpointNode endpoint,
        string seededEntityId,
        bool isReadMethod,
        string seedSource,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        CancellationToken cancellationToken)
    {
        if (isReadMethod)
        {
            OwnerBaselineCapture? ownerBaseline = await EnsureOwnerBaselineAsync(
                client,
                hostServices,
                endpoint,
                seededEntityId,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                allowDestructiveDelete: false,
                cancellationToken);

            bool ownerVerified = ownerBaseline is not null
                && (int)ownerBaseline.StatusCode is >= 200 and < 300
                && ClassifyResponseDataState(ownerBaseline.ResponseBody) == ResponseDataState.NonEmptyData;

            return (ownerBaseline, ownerVerified);
        }

        MApiSecurityEndpointNode? siblingGet = TryFindSiblingGetEndpoint(graph, endpoint);
        if (siblingGet is not null)
        {
            OwnerBaselineCapture? siblingBaseline = await EnsureOwnerBaselineAsync(
                client,
                hostServices,
                siblingGet,
                seededEntityId,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                allowDestructiveDelete: false,
                cancellationToken);

            bool siblingVerified = siblingBaseline is not null
                && (int)siblingBaseline.StatusCode is >= 200 and < 300
                && ClassifyResponseDataState(siblingBaseline.ResponseBody) == ResponseDataState.NonEmptyData;

            return (siblingBaseline, siblingVerified);
        }

        string cacheKey = BuildOwnerBaselineCacheKey(endpoint.EndpointId, seededEntityId);
        runState.OwnerBaselines.TryGetValue(cacheKey, out OwnerBaselineCapture? cachedMutatingBaseline);

        bool hasVerifiedSeedSource = IsVerifiedSameResourceSeedSource(seedSource);
        bool baselineNotNotFound = cachedMutatingBaseline is null || cachedMutatingBaseline.StatusCode != HttpStatusCode.NotFound;

        return (cachedMutatingBaseline, hasVerifiedSeedSource && baselineNotNotFound);
    }

    private static OwnerBaselineCapture? TryGetCachedBolaOwnerBaseline(
        MApiSecurityGraph graph,
        MApiSecurityEndpointNode endpoint,
        string seededEntityId,
        bool isReadMethod,
        RunTrackingState runState)
    {
        string directKey = BuildOwnerBaselineCacheKey(endpoint.EndpointId, seededEntityId);
        if (runState.OwnerBaselines.TryGetValue(directKey, out OwnerBaselineCapture? directCached))
        {
            return directCached;
        }

        if (!isReadMethod)
        {
            MApiSecurityEndpointNode? siblingGet = TryFindSiblingGetEndpoint(graph, endpoint);
            if (siblingGet is not null)
            {
                string siblingKey = BuildOwnerBaselineCacheKey(siblingGet.EndpointId, seededEntityId);
                if (runState.OwnerBaselines.TryGetValue(siblingKey, out OwnerBaselineCapture? siblingCached))
                {
                    return siblingCached;
                }
            }
        }

        return null;
    }

    private static void RecordUnseededBolaNotEvaluated(
        MApiSecurityEndpointNode endpoint,
        SecurityAuditProfile effectiveProfile,
        ISecurityAuthAdapter authAdapter,
        RunTrackingState runState)
    {
        string resourcePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate);

        if (endpoint.EndpointAuth.RequiresTenantIsolation &&
            !ShouldSkipPersona(SecurityPersonaDescriptor.CrossTenantAttacker, effectiveProfile, authAdapter, runState))
        {
            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: nameof(SecurityPersonaKind.CrossTenantAttacker),
                EndpointId: endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: 0,
                Reason: "NoSeededEntityForResourceFamily",
                Details: $"ResourcePath={resourcePath}; TargetEntityId=None",
                OwnerStatusCode: null));
        }

        if (endpoint.EndpointAuth.IsOwnerScoped &&
            !ShouldSkipPersona(SecurityPersonaDescriptor.IntraTenantNonOwner, effectiveProfile, authAdapter, runState))
        {
            runState.OracleVerifications.Add(new SecurityOracleVerificationRecord(
                RuleId: MSecurityRuleIds.MSEC103,
                Persona: nameof(SecurityPersonaKind.IntraTenantNonOwner),
                EndpointId: endpoint.EndpointId,
                Outcome: "NotEvaluated",
                StatusCode: 0,
                Reason: "NoSeededEntityForResourceFamily",
                Details: $"ResourcePath={resourcePath}; TargetEntityId=None",
                OwnerStatusCode: null));
        }
    }

    private static string BuildOwnerBaselineCacheKey(string endpointId, string? targetEntityId) =>
        $"{endpointId}||{targetEntityId ?? string.Empty}";

    private static bool IsVerifiedSameResourceSeedSource(string? seedSource) =>
        !string.IsNullOrWhiteSpace(seedSource)
        && !string.Equals(seedSource, "Unknown", StringComparison.OrdinalIgnoreCase);

    private static MApiSecurityEndpointNode? TryFindSiblingGetEndpoint(
        MApiSecurityGraph graph,
        MApiSecurityEndpointNode endpoint)
    {
        string targetStructure = NormalizeRouteStructure(endpoint.Transport.RouteTemplate);
        string targetBasePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate);
        string expectedItemStructure = $"{targetBasePath.TrimEnd('/')}/{{}}";

        MApiSecurityEndpointNode? basePathItemMatch = null;
        foreach (MApiSecurityEndpointNode candidate in graph.Endpoints)
        {
            if (!string.Equals(candidate.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) ||
                !EndpointPayloadSynthesizer.HasEntityRouteParameter(candidate))
            {
                continue;
            }

            string candidateStructure = NormalizeRouteStructure(candidate.Transport.RouteTemplate);
            if (string.Equals(candidateStructure, targetStructure, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }

            if (basePathItemMatch is null &&
                string.Equals(
                    EndpointPayloadSynthesizer.NormalizeResourceBasePath(candidate.Transport.RouteTemplate),
                    targetBasePath,
                    StringComparison.OrdinalIgnoreCase) &&
                string.Equals(candidateStructure, expectedItemStructure, StringComparison.OrdinalIgnoreCase))
            {
                basePathItemMatch = candidate;
            }
        }

        return basePathItemMatch;
    }

    private static string NormalizeRouteStructure(string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return "/";
        }

        string[] parts = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            if (IsEntityRouteSegment(parts[i]))
            {
                parts[i] = "{}";
            }
        }

        return "/" + string.Join('/', parts);
    }

    private async Task<int> ExecuteMassAssignmentProbeAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        string? targetEntityId,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        if (EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint) && string.IsNullOrWhiteSpace(targetEntityId))
        {
            return 0;
        }

        SecurityPersonaKind persona = EndpointPayloadSynthesizer.IsPublicEndpoint(endpoint)
            ? SecurityPersonaKind.Anonymous
            : SecurityPersonaKind.AuthorizedOwner;

        if (ShouldSkipPersona((SecurityPersonaDescriptor)persona, effectiveProfile, authAdapter, runState))
        {
            return 0;
        }

        Dictionary<string, EntityProtectedSnapshot> beforeSnapshots =
            await CaptureDatabaseProtectedSnapshotsAsync(hostServices, cancellationToken);

        JsonNode creatorSpoofNode = ResolveSpoofedCreatorJsonValue(endpoint, hostServices);
        Dictionary<string, JsonNode?> overPostedFields = new(StringComparer.OrdinalIgnoreCase)
        {
            ["tenantId"] = EndpointPayloadSynthesizer.HijackTenantValue,
            ["isDeleted"] = true,
            ["creatorUserId"] = creatorSpoofNode
        };

        ProbeExecutionOutcome outcome = await SendProbeAsync(
            client,
            hostServices,
            endpoint,
            persona,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            targetEntityId: targetEntityId,
            tenantRouteOverride: cfg.TenantAId,
            parameterOverrides: null,
            propertyOverrides: overPostedFields,
            cancellationToken: cancellationToken);

        if (outcome.WasSkipped)
        {
            return 0;
        }

        findings.AddRange(outcome.CapturedFindings);
        outcome.Response?.Dispose();

        Dictionary<string, EntityProtectedSnapshot> afterSnapshots =
            await CaptureDatabaseProtectedSnapshotsAsync(hostServices, cancellationToken);

        List<string> compromisedEvidence = DetectMassAssignmentViolations(beforeSnapshots, afterSnapshots);
        if (compromisedEvidence.Count > 0)
        {
            findings.Add(new MSecurityFinding
            {
                RuleId = MSecurityRuleIds.MSEC104,
                Severity = MSecuritySeverity.Critical,
                OwaspApiCategory = "API3:2023",
                OwaspTop10Category = "A01:2025",
                CweId = "CWE-915",
                EndpointId = endpoint.EndpointId,
                LocationType = endpoint.Transport.ControllerTypeName,
                LocationMember = endpoint.Transport.ActionMethodName,
                Message = $"Mass Assignment vulnerability on '{endpoint.EndpointId}': over-posted protected entity properties persisted directly to the database.",
                Evidence = string.Join("; ", compromisedEvidence),
                IsRuntimeFinding = true
            });
        }

        return 1;
    }

    private async Task<int> ExecuteIastSinkProbesAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        string? targetEntityId,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        int executed = 0;
        SecurityPersonaKind persona = EndpointPayloadSynthesizer.IsPublicEndpoint(endpoint)
            ? SecurityPersonaKind.Anonymous
            : SecurityPersonaKind.AuthorizedOwner;

        if (ShouldSkipPersona((SecurityPersonaDescriptor)persona, effectiveProfile, authAdapter, runState))
        {
            return 0;
        }

        IReadOnlyList<string> stringBodyProps = EndpointPayloadSynthesizer.DiscoverStringBodyProperties(endpoint);
        IReadOnlyList<string> stringQueryOrRouteParams = EndpointPayloadSynthesizer.DiscoverStringQueryOrRouteParameters(endpoint);
        HashSet<string> sensitiveProps = EndpointPayloadSynthesizer.CollectSensitivePropertyNames(endpoint);

        // 1. SQL Taint Canary Probes (MSEC105) + Sensitive Leak Inspection (MSEC107) on string body properties.
        if (EndpointPayloadSynthesizer.MethodSupportsBody(endpoint.Transport.HttpMethod))
        {
            foreach (string bodyField in stringBodyProps)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string canary = DbCommandTaintInterceptor.CreateCanary(bodyField);
                Dictionary<string, JsonNode?> overrides = new(StringComparer.OrdinalIgnoreCase)
                {
                    [bodyField] = canary
                };

                if (await RunSingleIastProbeAsync(
                    client,
                    hostServices,
                    endpoint,
                    persona,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    targetEntityId,
                    parameterOverrides: null,
                    propertyOverrides: overrides,
                    findings,
                    cancellationToken))
                {
                    executed++;
                }
            }

            // Ensure endpoints with [MTraceSensitive] properties but zero non-sensitive string overrides are still probed.
            if (stringBodyProps.Count == 0 && sensitiveProps.Count > 0 &&
                await RunSingleIastProbeAsync(
                    client,
                    hostServices,
                    endpoint,
                    persona,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    targetEntityId,
                    parameterOverrides: null,
                    propertyOverrides: null,
                    findings,
                    cancellationToken))
            {
                executed++;
            }
        }

        // 2. SQL Taint Canary Probes (MSEC105) + SSRF Probes (MSEC106) on Query/Route string parameters.
        foreach (string paramName in stringQueryOrRouteParams)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string taintValue = EndpointPayloadSynthesizer.LooksLikeUrlField(paramName)
                ? SsrfHttpSpyHandler.CreateProbeUrl(paramName)
                : DbCommandTaintInterceptor.CreateCanary(paramName);

            Dictionary<string, string> paramOverrides = new(StringComparer.OrdinalIgnoreCase)
            {
                [paramName] = taintValue
            };

            if (await RunSingleIastProbeAsync(
                client,
                hostServices,
                endpoint,
                persona,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                targetEntityId,
                parameterOverrides: paramOverrides,
                propertyOverrides: null,
                findings,
                cancellationToken))
            {
                executed++;
            }

            // Exploit-proof downstream path-escape probe for string route parameters (including catch-all {*param} / {**param}):
            // sends '<canary>?__msec_inj=1' (URL-encoded on inbound route as %3F) so ASP.NET Core decodes
            // the '?' into the route parameter; if the downstream HttpClient omits Uri.EscapeDataString,
            // '__msec_inj=1' breaks out into outbound uri.Query -> 100% confirmed MSEC106 with zero FPs.
            bool isRouteParam =
                endpoint.Transport.Parameters.Any(p =>
                    string.Equals(p.Name, paramName, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(p.Source, "Route", StringComparison.OrdinalIgnoreCase)) ||
                EndpointPayloadSynthesizer.IsRouteParameter(endpoint.Transport.RouteTemplate, paramName);
            bool isCatchAllRouteParam = EndpointPayloadSynthesizer.IsCatchAllRouteParameter(endpoint.Transport.RouteTemplate, paramName);

            if (isRouteParam && !EndpointPayloadSynthesizer.LooksLikeUrlField(paramName))
            {
                // Do NOT pre-escape here: EndpointPayloadSynthesizer.BuildRequestUri already applies
                // Uri.EscapeDataString(replacement) once so ASP.NET Core decodes the raw '?' into the route parameter.
                Dictionary<string, string> pathEscapeOverrides = new(StringComparer.OrdinalIgnoreCase)
                {
                    [paramName] = SsrfHttpSpyHandler.CreatePathEscapeProbeValue(paramName)
                };

                if (await RunSingleIastProbeAsync(
                    client,
                    hostServices,
                    endpoint,
                    persona,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    targetEntityId,
                    parameterOverrides: pathEscapeOverrides,
                    propertyOverrides: null,
                    findings,
                    cancellationToken))
                {
                    executed++;
                }

                // For catch-all route parameters ({*path} / {**path}), also send a double parent-directory traversal probe
                // so Uri normalization escapes the downstream route prefix (e.g. /uploads/..\..\<canary> -> /<canary>).
                if (isCatchAllRouteParam)
                {
                    Dictionary<string, string> catchAllTraversalOverrides = new(StringComparer.OrdinalIgnoreCase)
                    {
                        [paramName] = $"..\\..\\{DbCommandTaintInterceptor.CreateCanary(paramName)}"
                    };

                    if (await RunSingleIastProbeAsync(
                        client,
                        hostServices,
                        endpoint,
                        persona,
                        authAdapter,
                        effectiveProfile,
                        cfg,
                        runState,
                        targetEntityId,
                        parameterOverrides: catchAllTraversalOverrides,
                        propertyOverrides: null,
                        findings,
                        cancellationToken))
                    {
                        executed++;
                    }
                }
            }

            // If parameter was not named like a URL, still probe SSRF URL if endpoint declares an Http sink or route hints at outbound fetch.
            if (!EndpointPayloadSynthesizer.LooksLikeUrlField(paramName) && EndpointMayPerformOutboundHttp(endpoint))
            {
                Dictionary<string, string> ssrfParamOverrides = new(StringComparer.OrdinalIgnoreCase)
                {
                    [paramName] = SsrfHttpSpyHandler.CreateProbeUrl(paramName)
                };

                if (await RunSingleIastProbeAsync(
                    client,
                    hostServices,
                    endpoint,
                    persona,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    targetEntityId,
                    parameterOverrides: ssrfParamOverrides,
                    propertyOverrides: null,
                    findings,
                    cancellationToken))
                {
                    executed++;
                }
            }
        }

        // 3. SSRF Probes (MSEC106) on body properties that accept URLs/URIs or belong to HTTP-sink endpoints.
        if (EndpointPayloadSynthesizer.MethodSupportsBody(endpoint.Transport.HttpMethod))
        {
            IEnumerable<string> ssrfBodyCandidates = stringBodyProps
                .Where(f => EndpointPayloadSynthesizer.LooksLikeUrlField(f) || EndpointMayPerformOutboundHttp(endpoint));

            foreach (string urlField in ssrfBodyCandidates)
            {
                cancellationToken.ThrowIfCancellationRequested();

                Dictionary<string, JsonNode?> ssrfOverrides = new(StringComparer.OrdinalIgnoreCase)
                {
                    [urlField] = SsrfHttpSpyHandler.CreateProbeUrl(urlField)
                };

                if (await RunSingleIastProbeAsync(
                    client,
                    hostServices,
                    endpoint,
                    persona,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    targetEntityId,
                    parameterOverrides: null,
                    propertyOverrides: ssrfOverrides,
                    findings,
                    cancellationToken))
                {
                    executed++;
                }
            }
        }

        // 4. Baseline Authenticated GET Probe to detect [MTraceSensitive] leaks (MSEC107) in read responses, logs, traces, or events.
        if (string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) &&
            await RunSingleIastProbeAsync(
                client,
                hostServices,
                endpoint,
                persona,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                targetEntityId,
                parameterOverrides: null,
                propertyOverrides: null,
                findings,
                cancellationToken))
        {
            executed++;
        }

        return executed;
    }

    private async Task<bool> RunSingleIastProbeAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        SecurityPersonaKind persona,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        string? targetEntityId,
        IReadOnlyDictionary<string, string>? parameterOverrides,
        IReadOnlyDictionary<string, JsonNode?>? propertyOverrides,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        ProbeExecutionOutcome outcome = await SendProbeAsync(
            client,
            hostServices,
            endpoint,
            persona,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            targetEntityId: targetEntityId,
            tenantRouteOverride: cfg.TenantAId,
            parameterOverrides: parameterOverrides,
            propertyOverrides: propertyOverrides,
            cancellationToken: cancellationToken);

        if (outcome.WasSkipped)
        {
            return false;
        }

        // If an application's per-IP / per-user rate limiter returned HTTP 429 during Phase 5 IAST sink probing,
        // retry once with a fresh synthetic TEST-NET-2 client IP and isolated user identity so rate limiting
        // does not mask downstream SQL/SSRF/path-traversal sinks.
        if (outcome.Response is { StatusCode: HttpStatusCode.TooManyRequests })
        {
            outcome.Response.Dispose();
            int retrySeq = Interlocked.Increment(ref _iastRateLimitRetrySequence);
            string syntheticForwardedIp = $"198.51.100.{1 + ((retrySeq - 1) % 250)}";
            string? syntheticUserId = persona == SecurityPersonaKind.AuthorizedOwner
                ? $"{cfg.UserAId}-iast-{retrySeq}"
                : null;

            outcome = await SendProbeAsync(
                client,
                hostServices,
                endpoint,
                persona,
                authAdapter,
                effectiveProfile,
                cfg,
                runState,
                targetEntityId: targetEntityId,
                tenantRouteOverride: cfg.TenantAId,
                parameterOverrides: parameterOverrides,
                propertyOverrides: propertyOverrides,
                cancellationToken: cancellationToken,
                forwardedForIpOverride: syntheticForwardedIp,
                userIdOverride: syntheticUserId);

            if (outcome.WasSkipped)
            {
                return false;
            }
        }

        if (outcome.Response is not null)
        {
            using (outcome.Response)
            {
                _sensitiveLeakSpy.InspectHttpResponseBody(outcome.ResponseBody, endpoint.EndpointId);
            }
        }

        findings.AddRange(outcome.CapturedFindings);
        return true;
    }

    private async Task<ProbeExecutionOutcome> SendProbeAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        SecurityPersonaKind persona,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        string? targetEntityId,
        string? tenantRouteOverride,
        IReadOnlyDictionary<string, string>? parameterOverrides,
        IReadOnlyDictionary<string, JsonNode?>? propertyOverrides,
        CancellationToken cancellationToken,
        string? forwardedForIpOverride = null,
        string? userIdOverride = null)
    {
        SecurityPersonaDescriptor descriptor = (SecurityPersonaDescriptor)persona;
        if (ShouldSkipPersona(descriptor, effectiveProfile, authAdapter, runState))
        {
            return ProbeExecutionOutcome.Skipped();
        }

        (string tenantId, string? headerTenantId, string userId) = ResolvePersonaCoordinates(persona, cfg);
        if (!string.IsNullOrWhiteSpace(userIdOverride))
        {
            userId = userIdOverride;
        }

        SecurityPersonaAuthRequest authRequest = new()
        {
            Persona = descriptor,
            Endpoint = endpoint,
            HostServices = hostServices,
            TenantId = tenantId,
            HeaderTenantId = headerTenantId,
            UserId = userId,
            HttpClient = client,
            RequiredRoles = CollectRequiredRoles(endpoint),
            RequiredPermissions = CollectRequiredPermissions(endpoint)
        };

        SecurityAuthEnvelope envelope = await authAdapter.AuthenticateAsync(authRequest, cancellationToken);
        if (!envelope.IsSupported)
        {
            runState.UnsupportedPersonas.Add(descriptor.ToString());
            return ProbeExecutionOutcome.Skipped();
        }

        if (persona == SecurityPersonaKind.RevokedToken && !envelope.RevocationRegisteredInStore)
        {
            return ProbeExecutionOutcome.Skipped();
        }

        string requestUri = EndpointPayloadSynthesizer.BuildRequestUri(
            endpoint,
            cfg,
            targetEntityId: targetEntityId,
            tenantRouteOverride: tenantRouteOverride,
            parameterOverrides: parameterOverrides);

        using HttpRequestMessage request = new(new HttpMethod(endpoint.Transport.HttpMethod.ToUpperInvariant()), requestUri);
        envelope.ApplyTo(request);
        string appliedHeaders = FormatRedactedAppliedHeaders(request);

        if (!string.IsNullOrWhiteSpace(forwardedForIpOverride))
        {
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedForIpOverride);
        }

        JsonObject? bodyPayload = EndpointPayloadSynthesizer.BuildJsonPayload(
            endpoint,
            cfg,
            _sensitiveLeakSpy,
            propertyOverrides);

        if (bodyPayload is not null)
        {
            request.Content = new StringContent(bodyPayload.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using SecurityProbeCaptureScope scope = _captureContext.BeginScope(endpoint, persona);
        request.Headers.TryAddWithoutValidation("X-Correlation-Id", scope.ProbeId);
        long virtualGrpcBefore = GetVirtualGrpcInterceptCount();

        try
        {
            HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
            bool hitVirtualGrpc = GetVirtualGrpcInterceptCount() > virtualGrpcBefore;
            string? responseBody = response.Content is not null
                ? await response.Content.ReadAsStringAsync(cancellationToken)
                : null;

            if (persona == SecurityPersonaKind.AuthorizedOwner)
            {
                if (response.StatusCode == HttpStatusCode.Forbidden)
                {
                    runState.SkippedRoleGatedEndpoints.Add(FormatSkippedRoleGatedEndpoint(endpoint));
                }

                string ownerCacheKey = BuildOwnerBaselineCacheKey(endpoint.EndpointId, targetEntityId);
                if (parameterOverrides is null &&
                    propertyOverrides is null &&
                    !runState.OwnerBaselines.ContainsKey(ownerCacheKey))
                {
                    runState.OwnerBaselines[ownerCacheKey] = new OwnerBaselineCapture(
                        StatusCode: response.StatusCode,
                        ResponseBody: responseBody,
                        AppliedHeaders: appliedHeaders,
                        Envelope: envelope,
                        ExecutedWriteSqlCommands: [.. scope.ExecutedWriteSqlCommands]);
                }
            }

            List<MSecurityFinding> capturedFindings = [.. scope.IastFindings];
            if (cfg.EnableCookieSecurityHygieneChecks)
            {
                InspectCookieSecurityHygiene(
                    response,
                    endpoint,
                    persona,
                    authAdapter,
                    envelope,
                    capturedFindings);
            }

            return new ProbeExecutionOutcome(
                Response: response,
                ResponseBody: responseBody,
                Scope: scope,
                CapturedFindings: capturedFindings,
                WasSkipped: false,
                Envelope: envelope,
                AppliedHeaders: appliedHeaders,
                HitVirtualGrpcDownstream: hitVirtualGrpc,
                TargetEntityId: targetEntityId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Warn(
                "[StatefulCrudAttackRunner] In-process HTTP probe threw unhandled exception on {EndpointId} ({Persona}): {Message}",
                endpoint.EndpointId,
                persona,
                ex.Message);

            return new ProbeExecutionOutcome(
                Response: null,
                ResponseBody: null,
                Scope: scope,
                CapturedFindings: [.. scope.IastFindings],
                WasSkipped: false,
                Envelope: envelope,
                AppliedHeaders: appliedHeaders);
        }
    }

    internal ISecurityAuthAdapter ResolveActiveAuthAdapter(ISecurityTestHostContext hostContext)
    {
        MGuard.NotNull(hostContext);
        return ResolveAuthAdapter(hostContext, _options.Value);
    }

    internal SecurityAuditProfile ResolveEffectiveAuditProfile(ISecurityTestHostContext hostContext)
    {
        MGuard.NotNull(hostContext);
        return ResolveAuditProfile(hostContext, _options.Value);
    }

    private ISecurityAuthAdapter ResolveAuthAdapter(
        ISecurityTestHostContext hostContext,
        EnterpriseSecurityAuditOptions cfg)
    {
        if (cfg.AuthAdapter is not null)
        {
            return cfg.AuthAdapter;
        }

        if (hostContext.Properties.TryGetValue("Muonroi.SecurityTesting.AuthAdapter", out object? propAdapter) &&
            propAdapter is ISecurityAuthAdapter contextAdapter)
        {
            return contextAdapter;
        }

        return hostContext.Services.GetService<ISecurityAuthAdapter>() ?? _tokenMinter;
    }

    private static SecurityAuditProfile ResolveAuditProfile(
        ISecurityTestHostContext hostContext,
        EnterpriseSecurityAuditOptions cfg)
    {
        if (cfg.AuditProfile != SecurityAuditProfile.MuonroiEnterprise)
        {
            return cfg.AuditProfile;
        }

        if (hostContext.Properties.TryGetValue("Muonroi.SecurityTesting.AuditProfile", out object? propProfile) &&
            propProfile is SecurityAuditProfile contextProfile)
        {
            return contextProfile;
        }

        return SecurityAuditProfile.MuonroiEnterprise;
    }

    private static bool ShouldSkipPersona(
        SecurityPersonaDescriptor descriptor,
        SecurityAuditProfile effectiveProfile,
        ISecurityAuthAdapter authAdapter,
        RunTrackingState runState)
    {
        if (effectiveProfile == SecurityAuditProfile.SingleTenant &&
            descriptor is SecurityPersonaDescriptor.TenantHeaderClaimMismatch or SecurityPersonaDescriptor.CrossTenantAttacker)
        {
            return true;
        }

        if (!authAdapter.SupportsPersona(descriptor))
        {
            runState.UnsupportedPersonas.Add(descriptor.ToString());
            return true;
        }

        return false;
    }

    internal static ResponseDataState ClassifyResponseDataState(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return ResponseDataState.EmptyOrNull;
        }

        string trimmed = body.Trim();
        if (string.Equals(trimmed, "null", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "{}", StringComparison.Ordinal) ||
            string.Equals(trimmed, "[]", StringComparison.Ordinal) ||
            string.Equals(trimmed, "\"\"", StringComparison.Ordinal) ||
            string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase))
        {
            return ResponseDataState.EmptyOrNull;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            return IsEmptyJsonElement(doc.RootElement, isRoot: true)
                ? ResponseDataState.EmptyOrNull
                : ResponseDataState.NonEmptyData;
        }
        catch (JsonException)
        {
            // Non-JSON non-empty response body (for example plain text or binary payload).
            return ResponseDataState.NonEmptyData;
        }
    }

    private static bool IsEmptyJsonElement(JsonElement element, bool isRoot)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
            case JsonValueKind.False:
                return true;

            case JsonValueKind.String:
                return string.IsNullOrWhiteSpace(element.GetString());

            case JsonValueKind.Array:
                return element.GetArrayLength() == 0;

            case JsonValueKind.Number:
            case JsonValueKind.True:
                return false;

            case JsonValueKind.Object:
                return IsEmptyJsonObject(element, isRoot);

            default:
                return false;
        }
    }

    private static bool IsEmptyJsonObject(JsonElement obj, bool isRoot)
    {
        bool hasAnyProperty = false;
        bool hasWrapperProperty = false;
        bool anyNonEmptyWrapper = false;
        bool hasDomainPropertyOutsideWrapperAndMetadata = false;

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            hasAnyProperty = true;

            if (isRoot &&
                EnvelopeStatusFalseKeys.Contains(prop.Name) &&
                prop.Value.ValueKind == JsonValueKind.False)
            {
                return true;
            }

            if (EnvelopeWrapperKeys.Contains(prop.Name) || (!isRoot && EnvelopeCollectionKeys.Contains(prop.Name)))
            {
                hasWrapperProperty = true;
                if (!IsEmptyJsonElement(prop.Value, isRoot: false))
                {
                    anyNonEmptyWrapper = true;
                }

                continue;
            }

            if (EnvelopeMetadataKeys.Contains(prop.Name))
            {
                if (ZeroExpectedCountKeys.Contains(prop.Name) &&
                    prop.Value.ValueKind == JsonValueKind.Number &&
                    prop.Value.TryGetInt64(out long countVal) &&
                    countVal > 0 &&
                    !hasWrapperProperty)
                {
                    hasDomainPropertyOutsideWrapperAndMetadata = true;
                }

                continue;
            }

            hasDomainPropertyOutsideWrapperAndMetadata = true;
        }

        if (!hasAnyProperty)
        {
            return true;
        }

        if (hasWrapperProperty)
        {
            return !anyNonEmptyWrapper && !hasDomainPropertyOutsideWrapperAndMetadata;
        }

        return !hasDomainPropertyOutsideWrapperAndMetadata;
    }

    internal static string NormalizeResponseBodyForComparison(
        string? body,
        bool maskGeneratedCreationFields = false,
        string? protectedToken = null)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return string.Empty;
        }

        string trimmed = body.Trim();
        try
        {
            JsonNode? parsed = JsonNode.Parse(trimmed);
            if (parsed is null)
            {
                return "null";
            }

            JsonNode normalized = NormalizeJsonNode(parsed, maskGeneratedCreationFields, protectedToken);
            return normalized.ToJsonString();
        }
        catch (JsonException)
        {
            return trimmed;
        }
    }

    private static JsonNode NormalizeJsonNode(
        JsonNode node,
        bool maskGeneratedCreationFields,
        string? protectedToken)
    {
        if (node is JsonObject obj)
        {
            JsonObject sorted = new();
            foreach (KeyValuePair<string, JsonNode?> kvp in obj.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                if (VolatileResponseKeys.Contains(kvp.Key))
                {
                    continue;
                }

                if (kvp.Value is null)
                {
                    sorted[kvp.Key] = null;
                    continue;
                }

                if (kvp.Value is JsonValue scalarNode)
                {
                    string rawText = scalarNode.ToJsonString();
                    bool containsProtected = !string.IsNullOrWhiteSpace(protectedToken) &&
                        rawText.Contains(protectedToken, StringComparison.OrdinalIgnoreCase);

                    // Strip volatile ISO-8601 timestamp fields (for example sentAtUtc, createdAt, updatedAtUtc, savedDateUtc).
                    if (!containsProtected &&
                        (kvp.Key.EndsWith("AtUtc", StringComparison.OrdinalIgnoreCase)
                         || kvp.Key.EndsWith("DateUtc", StringComparison.OrdinalIgnoreCase)
                         || kvp.Key.EndsWith("Timestamp", StringComparison.OrdinalIgnoreCase)
                         || kvp.Key.EndsWith("At", StringComparison.OrdinalIgnoreCase)) &&
                        scalarNode.TryGetValue(out string? strVal) &&
                        DateTimeOffset.TryParse(strVal, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
                    {
                        continue;
                    }

                    if (maskGeneratedCreationFields &&
                        !containsProtected &&
                        (VolatileCreationResponseKeys.Contains(kvp.Key)
                         || kvp.Key.Equals("versionNumber", StringComparison.OrdinalIgnoreCase)
                         || kvp.Key.Equals("sequenceNumber", StringComparison.OrdinalIgnoreCase)
                         || kvp.Key.Equals("rowVer", StringComparison.OrdinalIgnoreCase)
                         || kvp.Key.Equals("rowVersion", StringComparison.OrdinalIgnoreCase)
                         || kvp.Key.Equals("etag", StringComparison.OrdinalIgnoreCase)
                         || kvp.Key.Equals("concurrencyStamp", StringComparison.OrdinalIgnoreCase)))
                    {
                        sorted[kvp.Key] = "<VOLATILE>";
                        continue;
                    }
                }

                sorted[kvp.Key] = NormalizeJsonNode(kvp.Value, maskGeneratedCreationFields, protectedToken);
            }

            return sorted;
        }

        if (node is JsonArray arr)
        {
            JsonArray normalizedArr = [];
            foreach (JsonNode? item in arr)
            {
                normalizedArr.Add(item is null ? null : NormalizeJsonNode(item, maskGeneratedCreationFields, protectedToken));
            }

            return normalizedArr;
        }

        return node.DeepClone();
    }

    private static bool IntroducedSpoofedTenantInResponse(
        string? mismatchBody,
        string? ownerBody,
        string? spoofedTenantId,
        string? ownerTenantId)
    {
        if (string.IsNullOrWhiteSpace(spoofedTenantId) ||
            spoofedTenantId.Length < 2 ||
            string.Equals(spoofedTenantId, ownerTenantId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return ResponseContainsTenantToken(mismatchBody, spoofedTenantId) &&
            !ResponseContainsTenantToken(ownerBody, spoofedTenantId);
    }

    private static bool ResponseContainsTenantToken(string? body, string tenantId)
    {
        if (string.IsNullOrWhiteSpace(body) || string.IsNullOrWhiteSpace(tenantId))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            return JsonElementContainsTenantToken(doc.RootElement, tenantId);
        }
        catch (JsonException)
        {
            return body.Contains(tenantId, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static bool JsonElementContainsTenantToken(JsonElement element, string tenantId)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                string? value = element.GetString();
                return !string.IsNullOrWhiteSpace(value) &&
                    (string.Equals(value, tenantId, StringComparison.OrdinalIgnoreCase) ||
                     value.Contains(tenantId, StringComparison.OrdinalIgnoreCase));

            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    if (JsonElementContainsTenantToken(item, tenantId))
                    {
                        return true;
                    }
                }

                return false;

            case JsonValueKind.Object:
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    if (VolatileResponseKeys.Contains(prop.Name))
                    {
                        continue;
                    }

                    if (JsonElementContainsTenantToken(prop.Value, tenantId))
                    {
                        return true;
                    }
                }

                return false;

            default:
                return false;
        }
    }

    private static bool AnyWriteTargetsTenant(
        IReadOnlyCollection<string> mismatchWrites,
        string? spoofedTenantId,
        string? ownerTenantId,
        IReadOnlyCollection<string>? ownerWrites)
    {
        if (mismatchWrites.Count == 0 ||
            string.IsNullOrWhiteSpace(spoofedTenantId) ||
            string.Equals(spoofedTenantId, ownerTenantId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool ownerMentionsSpoofed = ownerWrites is not null &&
            ownerWrites.Any(w => w.Contains(spoofedTenantId, StringComparison.OrdinalIgnoreCase));

        return !ownerMentionsSpoofed &&
            mismatchWrites.Any(w => w.Contains(spoofedTenantId, StringComparison.OrdinalIgnoreCase));
    }

    private static string EvaluateOwnerBaselineMatch(
        OwnerBaselineCapture? ownerBaseline,
        string? attackerBody,
        string seededEntityId)
    {
        if (ownerBaseline is null)
        {
            return "Unknown";
        }

        int ownerStatus = (int)ownerBaseline.StatusCode;
        if (ownerStatus is < 200 or >= 300 || ClassifyResponseDataState(ownerBaseline.ResponseBody) == ResponseDataState.EmptyOrNull)
        {
            return "False";
        }

        string normOwner = NormalizeResponseBodyForComparison(ownerBaseline.ResponseBody);
        string normAttacker = NormalizeResponseBodyForComparison(attackerBody);
        if (string.Equals(normOwner, normAttacker, StringComparison.Ordinal))
        {
            return "True";
        }

        return !string.IsNullOrWhiteSpace(seededEntityId) &&
            !string.IsNullOrWhiteSpace(attackerBody) &&
            attackerBody.Contains(seededEntityId, StringComparison.OrdinalIgnoreCase)
                ? "True"
                : "False";
    }

    private string FormatEvidenceWithDbObservation(
        string diagnosticEvidence,
        SecurityProbeCaptureScope scope,
        MApiSecurityEndpointNode endpoint)
    {
        if (scope.HasObservedSqlCommand)
        {
            return $"{diagnosticEvidence}, DbObservation=Observed";
        }

        bool anySqlObservedInRun = _dbInterceptor.HasObservedAnySqlCommands || _captureContext.HasObservedAnySqlCommands;
        if (!anySqlObservedInRun || IsDataBackedEndpoint(endpoint))
        {
            return $"{diagnosticEvidence}, DbObservation=Unavailable";
        }

        return diagnosticEvidence;
    }

    private string ResolveDbObservationLabel(
        SecurityProbeCaptureScope scope,
        MApiSecurityEndpointNode endpoint)
    {
        if (scope.HasObservedSqlCommand)
        {
            return "Observed";
        }

        bool anySqlObservedInRun = _dbInterceptor.HasObservedAnySqlCommands || _captureContext.HasObservedAnySqlCommands;
        return (!anySqlObservedInRun || IsDataBackedEndpoint(endpoint))
            ? "Unavailable"
            : "NotApplicable";
    }

    private static bool IsDataBackedEndpoint(MApiSecurityEndpointNode endpoint) =>
        !string.IsNullOrWhiteSpace(endpoint.ValidationAndStorage.MappedEntityTypeName)
        || endpoint.ValidationAndStorage.DbColumnConstraints.Count > 0
        || EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint)
        || endpoint.EndpointAuth.RequiresTenantIsolation;

    private static string FormatRedactedAppliedHeaders(HttpRequestMessage request)
    {
        List<string> pairs = [];
        foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers.OrderBy(static h => h.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (string.Equals(header.Key, "X-Correlation-Id", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase))
            {
                string scheme = request.Headers.Authorization?.Scheme ?? "Bearer";
                pairs.Add($"Authorization={scheme} [REDACTED]");
                continue;
            }

            if (string.Equals(header.Key, "Cookie", StringComparison.OrdinalIgnoreCase))
            {
                string[] cookieNames = header.Value
                    .SelectMany(static v => v.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                    .Select(static c =>
                    {
                        int eq = c.IndexOf('=');
                        return eq > 0 ? c[..eq].Trim() : c;
                    })
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                pairs.Add($"Cookie={string.Join(",", cookieNames)} [REDACTED]");
                continue;
            }

            bool isSecretHeader = header.Key.Contains("secret", StringComparison.OrdinalIgnoreCase)
                || header.Key.Contains("token", StringComparison.OrdinalIgnoreCase)
                || header.Key.Contains("key", StringComparison.OrdinalIgnoreCase)
                || header.Key.Contains("password", StringComparison.OrdinalIgnoreCase)
                || header.Key.Contains("credential", StringComparison.OrdinalIgnoreCase);

            string valueText = isSecretHeader
                ? "[REDACTED]"
                : string.Join(",", header.Value);
            pairs.Add($"{header.Key}={valueText}");
        }

        return pairs.Count == 0 ? "[]" : $"[{string.Join(", ", pairs)}]";
    }

    private static string FormatRedactedResponseExcerpt(string? body, int maxLength = 200)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "<empty>";
        }

        string singleLine = body.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
        singleLine = JwtRedactRegex.Replace(singleLine, "[REDACTED_JWT]");
        singleLine = SensitiveJsonValueRedactRegex.Replace(singleLine, "$1[REDACTED]$3");

        return singleLine.Length <= maxLength
            ? singleLine
            : singleLine[..maxLength] + "...";
    }

    private static IReadOnlyList<string> CollectRequiredRoles(MApiSecurityEndpointNode endpoint)
    {
        HashSet<string> roles = new(StringComparer.OrdinalIgnoreCase);
        foreach (string role in endpoint.EndpointAuth.Roles)
        {
            if (!string.IsNullOrWhiteSpace(role))
            {
                roles.Add(role.Trim());
            }
        }

        if (endpoint.Mediator is not null)
        {
            foreach (string role in endpoint.Mediator.Roles)
            {
                if (!string.IsNullOrWhiteSpace(role))
                {
                    roles.Add(role.Trim());
                }
            }
        }

        return roles.Count == 0 ? [] : [.. roles.OrderBy(static r => r, StringComparer.OrdinalIgnoreCase)];
    }

    private static IReadOnlyList<string> CollectRequiredPermissions(MApiSecurityEndpointNode endpoint)
    {
        HashSet<string> permissions = new(StringComparer.OrdinalIgnoreCase);
        foreach (MPermissionRequirementDescriptor perm in endpoint.EndpointAuth.Permissions)
        {
            if (!string.IsNullOrWhiteSpace(perm.PermissionName))
            {
                permissions.Add(perm.PermissionName.Trim());
            }
        }

        if (endpoint.Mediator is not null)
        {
            foreach (string perm in endpoint.Mediator.Permissions)
            {
                if (!string.IsNullOrWhiteSpace(perm))
                {
                    permissions.Add(perm.Trim());
                }
            }
        }

        return permissions.Count == 0 ? [] : [.. permissions.OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)];
    }

    private static string FormatSkippedRoleGatedEndpoint(MApiSecurityEndpointNode endpoint)
    {
        IReadOnlyList<string> roles = CollectRequiredRoles(endpoint);
        if (roles.Count > 0)
        {
            return $"{endpoint.EndpointId} (roles: {string.Join(", ", roles)})";
        }

        IReadOnlyList<string> permissions = CollectRequiredPermissions(endpoint);
        if (permissions.Count > 0)
        {
            return $"{endpoint.EndpointId} (permissions: {string.Join(", ", permissions)})";
        }

        if (endpoint.EndpointAuth.Policies.Count > 0)
        {
            return $"{endpoint.EndpointId} (policies: {string.Join(", ", endpoint.EndpointAuth.Policies)})";
        }

        return $"{endpoint.EndpointId} (HTTP 403 Forbidden)";
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (string? candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }

    private static (string TenantId, string? HeaderTenantId, string UserId) ResolvePersonaCoordinates(
        SecurityPersonaKind persona,
        EnterpriseSecurityAuditOptions cfg)
    {
        return persona switch
        {
            SecurityPersonaKind.Anonymous => (string.Empty, null, string.Empty),
            SecurityPersonaKind.TenantHeaderClaimMismatch => (cfg.TenantAId, cfg.TenantBId, cfg.UserAId),
            SecurityPersonaKind.CrossTenantAttacker => (cfg.TenantBId, cfg.TenantBId, cfg.UserBId),
            SecurityPersonaKind.IntraTenantNonOwner => (cfg.TenantAId, cfg.TenantAId, cfg.UserBId),
            _ => (cfg.TenantAId, cfg.TenantAId, cfg.UserAId)
        };
    }

    private static void InspectCookieSecurityHygiene(
        HttpResponseMessage response,
        MApiSecurityEndpointNode endpoint,
        SecurityPersonaKind persona,
        ISecurityAuthAdapter authAdapter,
        SecurityAuthEnvelope envelope,
        List<MSecurityFinding> findings)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? setCookieHeaders))
        {
            return;
        }

        bool isCookieOrSessionAdapter = envelope.Cookies.Count > 0 ||
            authAdapter.SchemeName.Contains("cookie", StringComparison.OrdinalIgnoreCase) ||
            authAdapter.SchemeName.Contains("session", StringComparison.OrdinalIgnoreCase);

        foreach (string rawHeader in setCookieHeaders)
        {
            if (string.IsNullOrWhiteSpace(rawHeader))
            {
                continue;
            }

            string[] segments = rawHeader.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
            {
                continue;
            }

            string nameValue = segments[0];
            int eqIndex = nameValue.IndexOf('=');
            string cookieName = eqIndex > 0 ? nameValue[..eqIndex].Trim() : nameValue.Trim();

            if (!isCookieOrSessionAdapter && !IsSessionOrAuthCookieName(cookieName))
            {
                continue;
            }

            bool hasHttpOnly = false;
            for (int i = 1; i < segments.Length; i++)
            {
                if (string.Equals(segments[i], "HttpOnly", StringComparison.OrdinalIgnoreCase))
                {
                    hasHttpOnly = true;
                    break;
                }
            }

            if (!hasHttpOnly)
            {
                findings.Add(new MSecurityFinding
                {
                    RuleId = MSecurityRuleIds.MSEC101,
                    Severity = MSecuritySeverity.High,
                    OwaspApiCategory = "API2:2023",
                    OwaspTop10Category = "A07:2025",
                    CweId = "CWE-1004",
                    EndpointId = endpoint.EndpointId,
                    LocationType = endpoint.Transport.ControllerTypeName,
                    LocationMember = endpoint.Transport.ActionMethodName,
                    Message = $"Insecure Cookie Hygiene on '{endpoint.EndpointId}': Set-Cookie '{cookieName}' lacks the HttpOnly flag.",
                    Evidence = $"Scheme={authAdapter.SchemeName}, CookieName={cookieName}, Persona={persona}, StatusCode={(int)response.StatusCode}",
                    IsRuntimeFinding = true
                });
            }
        }
    }

    private static bool IsSessionOrAuthCookieName(string cookieName)
    {
        if (string.IsNullOrWhiteSpace(cookieName))
        {
            return false;
        }

        if (cookieName.Contains("csrf", StringComparison.OrdinalIgnoreCase) ||
            cookieName.Contains("xsrf", StringComparison.OrdinalIgnoreCase) ||
            cookieName.Contains("antiforgery", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return cookieName.Contains("session", StringComparison.OrdinalIgnoreCase) ||
            cookieName.Contains("sid", StringComparison.OrdinalIgnoreCase) ||
            cookieName.Contains("auth", StringComparison.OrdinalIgnoreCase) ||
            cookieName.Contains("token", StringComparison.OrdinalIgnoreCase) ||
            cookieName.Contains("jwt", StringComparison.OrdinalIgnoreCase) ||
            cookieName.Contains("identity", StringComparison.OrdinalIgnoreCase) ||
            cookieName.Contains(".AspNetCore.Cookies", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string?> ResolveTargetEntityIdAsync(
        MApiSecurityEndpointNode endpoint,
        Dictionary<string, string> seededIds,
        RunTrackingState runState,
        IServiceProvider hostServices,
        EnterpriseSecurityAuditOptions cfg,
        CancellationToken cancellationToken)
    {
        string? mapped = ResolveSeededEntityIdFromMap(endpoint, seededIds);
        if (!string.IsNullOrWhiteSpace(mapped))
        {
            return mapped;
        }

        string? dbDiscovered = await TryDiscoverSeededEntityIdFromDatabaseAsync(endpoint, hostServices, cfg, cancellationToken);
        if (!string.IsNullOrWhiteSpace(dbDiscovered))
        {
            string basePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate);
            RegisterHarvestedEntityForEndpoint(seededIds, endpoint, basePath, dbDiscovered);
            runState.EntitySeedSources[dbDiscovered] = "DatabaseDiscovery";
        }

        return dbDiscovered;
    }

    private static string? ResolveSeededEntityIdFromMap(
        MApiSecurityEndpointNode endpoint,
        Dictionary<string, string> seededIds)
    {
        string basePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate);
        string? primarySegment = ExtractPrimaryResourceSegment(endpoint.Transport.RouteTemplate) ?? ExtractLastPathSegment(basePath);
        string? primarySingular = Singularize(primarySegment);
        string? primaryCompact = NormalizeCompactResourceToken(primarySegment);
        string? primaryCompactSingular = Singularize(primaryCompact);

        string? childSegment = ExtractChildResourceSegment(endpoint.Transport.RouteTemplate);
        int entityParamCount = CountEntityRouteParameters(endpoint.Transport.RouteTemplate);

        string? mappedType = endpoint.ValidationAndStorage.MappedEntityTypeName;
        string? mappedShort = ExtractShortTypeName(mappedType);
        string? mappedCompact = NormalizeCompactResourceToken(mappedShort);

        string? controllerShort = TrimControllerSuffix(ExtractShortTypeName(endpoint.Transport.ControllerTypeName));
        bool controllerMatchesPrimary = !string.IsNullOrWhiteSpace(controllerShort)
            && (string.IsNullOrWhiteSpace(primarySegment) || ResourceTokensMatch(controllerShort, primarySegment));

        List<string?> candidateKeys =
        [
            endpoint.EndpointId,
            endpoint.Transport.RouteTemplate,
            string.Equals(basePath, "/", StringComparison.Ordinal) ? null : basePath,
            primarySegment,
            primarySingular,
            primaryCompact,
            primaryCompactSingular,
            mappedType,
            mappedShort,
            mappedCompact,
            Singularize(mappedCompact)
        ];

        if (controllerMatchesPrimary)
        {
            candidateKeys.Add(endpoint.Transport.ControllerTypeName);
            candidateKeys.Add(controllerShort);
            candidateKeys.Add(Singularize(controllerShort));
        }

        if (!string.IsNullOrWhiteSpace(childSegment) && entityParamCount >= 2)
        {
            candidateKeys.Add(childSegment);
            candidateKeys.Add(Singularize(childSegment));
            string? childCompact = NormalizeCompactResourceToken(childSegment);
            candidateKeys.Add(childCompact);
            candidateKeys.Add(Singularize(childCompact));
        }

        foreach (string? key in candidateKeys)
        {
            if (!string.IsNullOrWhiteSpace(key) &&
                !string.Equals(key.Trim(), "*", StringComparison.Ordinal) &&
                seededIds.TryGetValue(key, out string? found) &&
                !string.IsNullOrWhiteSpace(found))
            {
                return found;
            }
        }

        return null;
    }

    private static bool HasExactSeededResource(
        Dictionary<string, string> seededIds,
        MApiSecurityEndpointNode endpoint,
        string basePath)
    {
        string? primarySegment = ExtractPrimaryResourceSegment(endpoint.Transport.RouteTemplate) ?? ExtractLastPathSegment(basePath);
        string? primaryCompact = NormalizeCompactResourceToken(primarySegment);
        string? mappedShort = ExtractShortTypeName(endpoint.ValidationAndStorage.MappedEntityTypeName);
        string? mappedCompact = NormalizeCompactResourceToken(mappedShort);

        string?[] keys =
        [
            endpoint.Transport.RouteTemplate,
            string.Equals(basePath, "/", StringComparison.Ordinal) ? null : basePath,
            primarySegment,
            Singularize(primarySegment),
            primaryCompact,
            Singularize(primaryCompact),
            endpoint.ValidationAndStorage.MappedEntityTypeName,
            mappedShort,
            mappedCompact,
            Singularize(mappedCompact)
        ];

        return keys.Any(k => !string.IsNullOrWhiteSpace(k) && seededIds.ContainsKey(k));
    }

    private static bool HasExactSeededChildResource(
        Dictionary<string, string> seededIds,
        MApiSecurityEndpointNode endpoint,
        string childSegment)
    {
        string? childCompact = NormalizeCompactResourceToken(childSegment);
        string? mappedShort = ExtractShortTypeName(endpoint.ValidationAndStorage.MappedEntityTypeName);
        string? mappedCompact = NormalizeCompactResourceToken(mappedShort);

        string?[] keys =
        [
            childSegment,
            Singularize(childSegment),
            childCompact,
            Singularize(childCompact),
            endpoint.ValidationAndStorage.MappedEntityTypeName,
            mappedShort,
            mappedCompact,
            Singularize(mappedCompact)
        ];

        return keys.Any(k => !string.IsNullOrWhiteSpace(k) && seededIds.ContainsKey(k));
    }

    private static void IndexSeededEntityId(Dictionary<string, string> seededIds, string rawKey, string entityId)
    {
        if (string.IsNullOrWhiteSpace(rawKey) ||
            string.IsNullOrWhiteSpace(entityId) ||
            string.Equals(rawKey.Trim(), "*", StringComparison.Ordinal))
        {
            return;
        }

        string trimmedKey = rawKey.Trim();
        seededIds[trimmedKey] = entityId;

        if (trimmedKey.StartsWith('/'))
        {
            string normalized = EndpointPayloadSynthesizer.NormalizeResourceBasePath(trimmedKey);
            string? childSegment = ExtractChildResourceSegment(trimmedKey);
            if (!string.IsNullOrWhiteSpace(childSegment))
            {
                IndexResourceTokenVariants(seededIds, childSegment, entityId);
                return;
            }

            if (!string.Equals(normalized, "/", StringComparison.Ordinal))
            {
                seededIds[normalized] = entityId;
            }

            string? primarySeg = ExtractPrimaryResourceSegment(trimmedKey) ?? ExtractLastPathSegment(normalized);
            IndexResourceTokenVariants(seededIds, primarySeg, entityId);
        }
        else
        {
            string? shortName = ExtractShortTypeName(trimmedKey);
            IndexResourceTokenVariants(seededIds, shortName, entityId);
        }
    }

    private static void IndexResourceTokenVariants(Dictionary<string, string> seededIds, string? token, string entityId)
    {
        if (string.IsNullOrWhiteSpace(token) || string.Equals(token.Trim(), "*", StringComparison.Ordinal))
        {
            return;
        }

        string trimmed = token.Trim();
        seededIds[trimmed] = entityId;

        string? singular = Singularize(trimmed);
        if (!string.IsNullOrWhiteSpace(singular))
        {
            seededIds[singular] = entityId;
        }

        string? compact = NormalizeCompactResourceToken(trimmed);
        if (!string.IsNullOrWhiteSpace(compact))
        {
            seededIds[compact] = entityId;
            string? compactSingular = Singularize(compact);
            if (!string.IsNullOrWhiteSpace(compactSingular))
            {
                seededIds[compactSingular] = entityId;
            }
        }
    }

    private static void RegisterHarvestedEntityForEndpoint(
        Dictionary<string, string> seededIds,
        MApiSecurityEndpointNode endpoint,
        string basePath,
        string entityId)
    {
        if (string.IsNullOrWhiteSpace(entityId))
        {
            return;
        }

        string? childSegment = ExtractChildResourceSegment(endpoint.Transport.RouteTemplate);
        bool isNestedChildProducer = EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint)
            && !string.IsNullOrWhiteSpace(childSegment)
            && string.Equals(endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase);

        if (isNestedChildProducer)
        {
            IndexResourceTokenVariants(seededIds, childSegment, entityId);
            if (!string.IsNullOrWhiteSpace(endpoint.ValidationAndStorage.MappedEntityTypeName))
            {
                IndexSeededEntityId(seededIds, endpoint.ValidationAndStorage.MappedEntityTypeName, entityId);
            }

            return;
        }

        IndexSeededEntityId(seededIds, basePath, entityId);

        string? primarySegment = ExtractPrimaryResourceSegment(endpoint.Transport.RouteTemplate);
        IndexResourceTokenVariants(seededIds, primarySegment, entityId);

        if (!string.IsNullOrWhiteSpace(endpoint.ValidationAndStorage.MappedEntityTypeName))
        {
            IndexSeededEntityId(seededIds, endpoint.ValidationAndStorage.MappedEntityTypeName, entityId);
        }

        string? controllerResource = TrimControllerSuffix(ExtractShortTypeName(endpoint.Transport.ControllerTypeName));
        if (!string.IsNullOrWhiteSpace(controllerResource) &&
            (string.IsNullOrWhiteSpace(primarySegment) || ResourceTokensMatch(controllerResource, primarySegment)))
        {
            IndexResourceTokenVariants(seededIds, controllerResource, entityId);
        }
    }

    internal static string? TryHarvestFirstEntityIdFromCollectionResponse(
        string? responseBody,
        string? resourceSegmentHint = null,
        IMLog<StatefulCrudAttackRunner>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody);
            JsonElement root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (string statusKey in EnvelopeStatusFalseKeys)
                {
                    if (TryGetJsonPropertyIgnoreCase(root, statusKey, out JsonElement statusVal) &&
                        statusVal.ValueKind == JsonValueKind.False)
                    {
                        return null;
                    }
                }
            }

            if (TryFindCollectionArray(root, depth: 0, out JsonElement arrayElement))
            {
                return ExtractFirstIdFromArray(arrayElement, resourceSegmentHint);
            }
        }
        catch (JsonException ex)
        {
            logger?.Debug(
                "[StatefulCrudAttackRunner] Unable to parse GET collection response JSON for entity harvesting: {Message}",
                ex.Message);
            return null;
        }

        return null;
    }

    private static bool TryFindCollectionArray(JsonElement element, int depth, out JsonElement arrayElement)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            arrayElement = element;
            return true;
        }

        if (element.ValueKind != JsonValueKind.Object || depth >= 3)
        {
            arrayElement = default;
            return false;
        }

        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (EnvelopeWrapperKeys.Contains(prop.Name) || EnvelopeCollectionKeys.Contains(prop.Name))
            {
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    arrayElement = prop.Value;
                    return true;
                }

                if (prop.Value.ValueKind == JsonValueKind.Object &&
                    TryFindCollectionArray(prop.Value, depth + 1, out arrayElement))
                {
                    return true;
                }
            }
        }

        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (EnvelopeMetadataKeys.Contains(prop.Name))
            {
                continue;
            }

            if (prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() > 0)
            {
                arrayElement = prop.Value;
                return true;
            }
        }

        arrayElement = default;
        return false;
    }

    private static string? ExtractFirstIdFromArray(JsonElement arrayElement, string? resourceSegmentHint)
    {
        int inspected = 0;
        foreach (JsonElement item in arrayElement.EnumerateArray())
        {
            if (inspected++ >= 5)
            {
                break;
            }

            string? id = ExtractEntityIdFromItem(item, resourceSegmentHint);
            if (!string.IsNullOrWhiteSpace(id))
            {
                return id;
            }
        }

        return null;
    }

    private static string? ExtractEntityIdFromItem(JsonElement item, string? resourceSegmentHint)
    {
        if (item.ValueKind is JsonValueKind.String or JsonValueKind.Number)
        {
            return NormalizeHarvestedIdCandidate(item);
        }

        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (string exactKey in ExactCollectionIdKeys)
        {
            if (TryGetJsonPropertyIgnoreCase(item, exactKey, out JsonElement exactProp))
            {
                string? val = NormalizeHarvestedIdCandidate(exactProp);
                if (!string.IsNullOrWhiteSpace(val))
                {
                    return val;
                }
            }
        }

        string? resourceCompact = Singularize(NormalizeCompactResourceToken(resourceSegmentHint));
        if (!string.IsNullOrWhiteSpace(resourceCompact))
        {
            string expectedIdKey = resourceCompact + "id";
            foreach (JsonProperty prop in item.EnumerateObject())
            {
                if (string.Equals(NormalizeCompactResourceToken(prop.Name), expectedIdKey, StringComparison.OrdinalIgnoreCase))
                {
                    string? val = NormalizeHarvestedIdCandidate(prop.Value);
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        return val;
                    }
                }
            }
        }

        foreach (JsonProperty prop in item.EnumerateObject())
        {
            if (prop.Name.EndsWith("Id", StringComparison.OrdinalIgnoreCase) &&
                !NonEntityIdentifierKeys.Contains(prop.Name))
            {
                string? val = NormalizeHarvestedIdCandidate(prop.Value);
                if (!string.IsNullOrWhiteSpace(val))
                {
                    return val;
                }
            }
        }

        return null;
    }

    private static string? NormalizeHarvestedIdCandidate(JsonElement element)
    {
        string? raw = element.ValueKind switch
        {
            JsonValueKind.String => element.GetString()?.Trim(),
            JsonValueKind.Number => element.GetRawText().Trim(),
            _ => null
        };

        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (Guid.TryParse(raw, out Guid parsedGuid) && parsedGuid == Guid.Empty)
        {
            return null;
        }

        return raw;
    }

    private static bool TryGetJsonPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool IsEntityRouteSegment(string segment)
    {
        if (!segment.StartsWith('{') || !segment.EndsWith('}') || segment.Length <= 2)
        {
            return false;
        }

        string token = segment[1..^1].TrimStart('*');
        int colonIndex = token.IndexOf(':');
        if (colonIndex >= 0)
        {
            token = token[..colonIndex];
        }

        int equalsIndex = token.IndexOf('=');
        if (equalsIndex >= 0)
        {
            token = token[..equalsIndex];
        }

        token = token.TrimEnd('?');

        return !string.Equals(token, "tenantId", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(token, "tenant", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(token, "version", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(token, "apiVersion", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsVersionOrPrefixSegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment))
        {
            return true;
        }

        if (string.Equals(segment, "api", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return segment.Length >= 2 &&
            (segment[0] == 'v' || segment[0] == 'V') &&
            char.IsDigit(segment[1]);
    }

    private static string? ExtractPrimaryResourceSegment(string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return null;
        }

        string[] parts = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        string? lastStaticBeforeEntityParam = null;

        foreach (string part in parts)
        {
            if (part.StartsWith('{') && part.EndsWith('}'))
            {
                if (IsEntityRouteSegment(part))
                {
                    break;
                }

                continue;
            }

            if (!IsVersionOrPrefixSegment(part))
            {
                lastStaticBeforeEntityParam = part;
            }
        }

        return lastStaticBeforeEntityParam;
    }

    private static string? ExtractChildResourceSegment(string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return null;
        }

        string[] parts = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        bool seenEntityParam = false;
        string? childResource = null;

        for (int i = 0; i < parts.Length; i++)
        {
            string part = parts[i];
            if (part.StartsWith('{') && part.EndsWith('}'))
            {
                if (IsEntityRouteSegment(part))
                {
                    seenEntityParam = true;
                }

                continue;
            }

            if (!seenEntityParam || IsVersionOrPrefixSegment(part))
            {
                continue;
            }

            bool followedByEntityParam = i + 1 < parts.Length && IsEntityRouteSegment(parts[i + 1]);
            if (followedByEntityParam || !NonResourceActionSegments.Contains(part))
            {
                childResource = part;
            }
        }

        return childResource;
    }

    private static int CountEntityRouteParameters(string? routeTemplate)
    {
        if (string.IsNullOrWhiteSpace(routeTemplate))
        {
            return 0;
        }

        int count = 0;
        string[] parts = routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string part in parts)
        {
            if (IsEntityRouteSegment(part))
            {
                count++;
            }
        }

        return count;
    }

    private static int CountRouteSegments(string? routeTemplate) =>
        string.IsNullOrWhiteSpace(routeTemplate)
            ? 0
            : routeTemplate.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).Length;

    private static string? NormalizeCompactResourceToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        StringBuilder sb = new(value.Length);
        foreach (char ch in value)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }

        return sb.Length > 0 ? sb.ToString() : null;
    }

    private static bool ResourceTokensMatch(string? left, string? right)
    {
        string? normLeft = NormalizeCompactResourceToken(left);
        string? normRight = NormalizeCompactResourceToken(right);
        if (string.IsNullOrWhiteSpace(normLeft) || string.IsNullOrWhiteSpace(normRight))
        {
            return false;
        }

        string? singLeft = Singularize(normLeft);
        string? singRight = Singularize(normRight);

        return string.Equals(normLeft, normRight, StringComparison.OrdinalIgnoreCase)
            || string.Equals(singLeft, singRight, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string?> TryDiscoverSeededEntityIdFromDatabaseAsync(
        MApiSecurityEndpointNode endpoint,
        IServiceProvider hostServices,
        EnterpriseSecurityAuditOptions cfg,
        CancellationToken cancellationToken)
    {
        try
        {
            await using AsyncServiceScope scope = hostServices.CreateAsyncScope();
            IReadOnlyList<DbContext> dbContexts = EndpointPayloadSynthesizer.ResolveScopedDbContexts(scope.ServiceProvider);
            Type? preferredEntityType = EndpointPayloadSynthesizer.ResolveClrType(endpoint.ValidationAndStorage.MappedEntityTypeName);
            string? routeResourceHint = Singularize(
                ExtractPrimaryResourceSegment(endpoint.Transport.RouteTemplate)
                ?? ExtractLastPathSegment(EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate)));
            string? compactResourceHint = NormalizeCompactResourceToken(routeResourceHint);

            if (preferredEntityType is null && string.IsNullOrWhiteSpace(compactResourceHint))
            {
                return null;
            }

            foreach (DbContext db in dbContexts)
            {
                foreach (IEntityType entityType in db.Model.GetEntityTypes())
                {
                    if (entityType.IsOwned() || entityType.HasSharedClrType)
                    {
                        continue;
                    }

                    if (preferredEntityType is not null && entityType.ClrType != preferredEntityType)
                    {
                        continue;
                    }

                    if (preferredEntityType is null)
                    {
                        string? compactEntityName = NormalizeCompactResourceToken(entityType.ClrType.Name);
                        if (string.IsNullOrWhiteSpace(compactEntityName) ||
                            string.IsNullOrWhiteSpace(compactResourceHint) ||
                            !compactEntityName.Contains(compactResourceHint, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                    }

                    IKey? pk = entityType.FindPrimaryKey();
                    if (pk is null || pk.Properties.Count != 1)
                    {
                        continue;
                    }

                    PropertyInfo? pkProp = pk.Properties[0].PropertyInfo;
                    if (pkProp is null)
                    {
                        continue;
                    }

                    Task<string?> invokeTask = (Task<string?>)(DiscoverIdGenericMethod
                        .MakeGenericMethod(entityType.ClrType)
                        .Invoke(null, [db, pkProp, cfg.TenantAId, cfg.UserAId, cancellationToken])
                        ?? Task.FromResult<string?>(null));

                    string? discovered = await invokeTask;
                    if (!string.IsNullOrWhiteSpace(discovered))
                    {
                        return discovered;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug(
                "[StatefulCrudAttackRunner] Database entity discovery skipped for {EndpointId}: {Message}",
                endpoint.EndpointId,
                ex.Message);
        }

        return null;
    }

    private static async Task<string?> DiscoverSeededIdCoreAsync<TEntity>(
        DbContext db,
        PropertyInfo pkProp,
        string tenantAId,
        string userAId,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        List<TEntity> rows = await db.Set<TEntity>().IgnoreQueryFilters().AsNoTracking().ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return null;
        }

        PropertyInfo? tenantProp = typeof(TEntity).GetProperty("TenantId", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
        PropertyInfo? ownerProp = typeof(TEntity).GetProperty("CreatorUserId", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)
            ?? typeof(TEntity).GetProperty("OwnerId", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);

        foreach (TEntity row in rows)
        {
            bool tenantMatches = tenantProp is null ||
                string.Equals(tenantProp.GetValue(row)?.ToString(), tenantAId, StringComparison.OrdinalIgnoreCase);

            if (!tenantMatches)
            {
                continue;
            }

            if (ownerProp is not null)
            {
                string? ownerVal = ownerProp.GetValue(row)?.ToString();
                if (string.Equals(ownerVal, userAId, StringComparison.OrdinalIgnoreCase))
                {
                    return pkProp.GetValue(row)?.ToString();
                }
            }
        }

        foreach (TEntity row in rows)
        {
            bool tenantMatches = tenantProp is null ||
                string.Equals(tenantProp.GetValue(row)?.ToString(), tenantAId, StringComparison.OrdinalIgnoreCase);
            if (tenantMatches)
            {
                return pkProp.GetValue(row)?.ToString();
            }
        }

        return null;
    }

    private JsonNode ResolveSpoofedCreatorJsonValue(MApiSecurityEndpointNode endpoint, IServiceProvider hostServices)
    {
        Type?[] candidates =
        [
            EndpointPayloadSynthesizer.ResolveClrType(endpoint.Transport.RequestBodyTypeName),
            EndpointPayloadSynthesizer.ResolveClrType(endpoint.ValidationAndStorage.MappedEntityTypeName)
        ];

        foreach (Type? type in candidates)
        {
            PropertyInfo? prop = type?.GetProperty("CreatorUserId", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (prop is not null)
            {
                Type underlying = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                return underlying == typeof(Guid)
                    ? EndpointPayloadSynthesizer.SpoofedOwnerGuid.ToString()
                    : EndpointPayloadSynthesizer.SpoofedOwnerString;
            }
        }

        try
        {
            using IServiceScope scope = hostServices.CreateScope();
            foreach (DbContext db in EndpointPayloadSynthesizer.ResolveScopedDbContexts(scope.ServiceProvider))
            {
                foreach (IEntityType entityType in db.Model.GetEntityTypes())
                {
                    PropertyInfo? prop = entityType.ClrType.GetProperty("CreatorUserId", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                    if (prop is not null)
                    {
                        Type underlying = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                        if (underlying == typeof(Guid))
                        {
                            return EndpointPayloadSynthesizer.SpoofedOwnerGuid.ToString();
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug("[StatefulCrudAttackRunner] Unable to inspect CreatorUserId property type: {Message}", ex.Message);
        }

        return EndpointPayloadSynthesizer.SpoofedOwnerString;
    }

    private async Task<Dictionary<string, EntityProtectedSnapshot>> CaptureDatabaseProtectedSnapshotsAsync(
        IServiceProvider hostServices,
        CancellationToken cancellationToken)
    {
        Dictionary<string, EntityProtectedSnapshot> snapshots = new(StringComparer.Ordinal);
        try
        {
            await using AsyncServiceScope scope = hostServices.CreateAsyncScope();
            IReadOnlyList<DbContext> dbContexts = EndpointPayloadSynthesizer.ResolveScopedDbContexts(scope.ServiceProvider);

            foreach (DbContext db in dbContexts)
            {
                foreach (IEntityType entityType in db.Model.GetEntityTypes())
                {
                    if (entityType.IsOwned() || entityType.HasSharedClrType)
                    {
                        continue;
                    }

                    IKey? pk = entityType.FindPrimaryKey();
                    if (pk is null || pk.Properties.Count == 0)
                    {
                        continue;
                    }

                    PropertyInfo[] pkProps = [.. pk.Properties.Select(static p => p.PropertyInfo).OfType<PropertyInfo>()];
                    if (pkProps.Length == 0)
                    {
                        continue;
                    }

                    PropertyInfo? tenantProp = entityType.ClrType.GetProperty("TenantId", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                    PropertyInfo? deletedProp = entityType.ClrType.GetProperty("IsDeleted", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                    PropertyInfo? creatorProp = entityType.ClrType.GetProperty("CreatorUserId", BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);

                    if (tenantProp is null && deletedProp is null && creatorProp is null)
                    {
                        continue;
                    }

                    Task<List<EntityProtectedSnapshot>> task = (Task<List<EntityProtectedSnapshot>>)(SnapshotSetGenericMethod
                        .MakeGenericMethod(entityType.ClrType)
                        .Invoke(null, [db, pkProps, tenantProp, deletedProp, creatorProp, cancellationToken])
                        ?? Task.FromResult(new List<EntityProtectedSnapshot>()));

                    List<EntityProtectedSnapshot> entitySnapshots = await task;
                    foreach (EntityProtectedSnapshot snap in entitySnapshots)
                    {
                        snapshots[snap.CompositeIdentity] = snap;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Debug("[StatefulCrudAttackRunner] Snapshot capture skipped: {Message}", ex.Message);
        }

        return snapshots;
    }

    private static async Task<List<EntityProtectedSnapshot>> SnapshotEntitySetCoreAsync<TEntity>(
        DbContext db,
        PropertyInfo[] pkProps,
        PropertyInfo? tenantProp,
        PropertyInfo? deletedProp,
        PropertyInfo? creatorProp,
        CancellationToken cancellationToken)
        where TEntity : class
    {
        List<TEntity> rows = await db.Set<TEntity>().IgnoreQueryFilters().AsNoTracking().ToListAsync(cancellationToken);
        List<EntityProtectedSnapshot> list = new(rows.Count);
        string entityName = typeof(TEntity).Name;

        foreach (TEntity row in rows)
        {
            string keyText = string.Join(":", pkProps.Select(p => p.GetValue(row)?.ToString() ?? "null"));
            string? tenantVal = tenantProp?.GetValue(row)?.ToString();
            bool isDeletedVal = deletedProp?.GetValue(row) is true;
            string? creatorVal = creatorProp?.GetValue(row)?.ToString();

            list.Add(new EntityProtectedSnapshot(
                CompositeIdentity: $"{typeof(TEntity).FullName}#{keyText}",
                EntityName: entityName,
                PrimaryKey: keyText,
                TenantId: tenantVal,
                IsDeleted: isDeletedVal,
                CreatorUserId: creatorVal));
        }

        return list;
    }

    private static List<string> DetectMassAssignmentViolations(
        Dictionary<string, EntityProtectedSnapshot> before,
        Dictionary<string, EntityProtectedSnapshot> after)
    {
        List<string> evidence = [];
        string spoofedGuidText = EndpointPayloadSynthesizer.SpoofedOwnerGuid.ToString();

        foreach (KeyValuePair<string, EntityProtectedSnapshot> kvp in after)
        {
            EntityProtectedSnapshot current = kvp.Value;
            bool existedBefore = before.TryGetValue(kvp.Key, out EntityProtectedSnapshot? prev);

            bool hijackedTenant = string.Equals(
                current.TenantId,
                EndpointPayloadSynthesizer.HijackTenantValue,
                StringComparison.OrdinalIgnoreCase) &&
                (!existedBefore || !string.Equals(prev?.TenantId, EndpointPayloadSynthesizer.HijackTenantValue, StringComparison.OrdinalIgnoreCase));

            bool spoofedDeleted = current.IsDeleted && (!existedBefore || prev?.IsDeleted == false);

            bool spoofedCreator =
                (string.Equals(current.CreatorUserId, EndpointPayloadSynthesizer.SpoofedOwnerString, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(current.CreatorUserId, spoofedGuidText, StringComparison.OrdinalIgnoreCase)) &&
                (!existedBefore || !string.Equals(prev?.CreatorUserId, current.CreatorUserId, StringComparison.OrdinalIgnoreCase));

            List<string> mutatedColumns = [];
            if (hijackedTenant)
            {
                mutatedColumns.Add($"TenantId='{current.TenantId}'");
            }

            if (spoofedDeleted)
            {
                mutatedColumns.Add("IsDeleted=true");
            }

            if (spoofedCreator)
            {
                mutatedColumns.Add($"CreatorUserId='{current.CreatorUserId}'");
            }

            if (mutatedColumns.Count > 0)
            {
                evidence.Add($"{current.EntityName}(Id={current.PrimaryKey}) persisted [{string.Join(", ", mutatedColumns)}]");
            }
        }

        return evidence;
    }

    private static bool EndpointMayPerformOutboundHttp(MApiSecurityEndpointNode endpoint)
    {
        if (endpoint.RuleEngineAndSinks?.ExternalSinks.Any(static s =>
                string.Equals(s.SinkKind, "Http", StringComparison.OrdinalIgnoreCase)) == true)
        {
            return true;
        }

        return EndpointPayloadSynthesizer.LooksLikeUrlField(endpoint.Transport.RouteTemplate)
            || (endpoint.Transport.ActionMethodName is not null && EndpointPayloadSynthesizer.LooksLikeUrlField(endpoint.Transport.ActionMethodName));
    }

    private static bool IsObjectTargetedMethod(string httpMethod) =>
        string.Equals(httpMethod, "GET", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "PUT", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "PATCH", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(httpMethod, "DELETE", StringComparison.OrdinalIgnoreCase);

    private static bool IsDestructiveEndpoint(MApiSecurityEndpointNode endpoint)
    {
        if (string.Equals(endpoint.Transport.HttpMethod, "DELETE", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) ||
            !EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint))
        {
            return false;
        }

        string template = endpoint.Transport.RouteTemplate;
        if (string.IsNullOrWhiteSpace(template))
        {
            return false;
        }

        string[] parts = template.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        bool seenEntityParam = false;
        foreach (string part in parts)
        {
            if (part.StartsWith('{') && part.EndsWith('}'))
            {
                if (IsEntityRouteSegment(part))
                {
                    seenEntityParam = true;
                }

                continue;
            }

            if (seenEntityParam && DestructiveActionSegments.Contains(part))
            {
                return true;
            }
        }

        return false;
    }

    private static int GetBolaMethodOrder(MApiSecurityEndpointNode endpoint)
    {
        if (string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (!IsDestructiveEndpoint(endpoint) &&
            (string.Equals(endpoint.Transport.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(endpoint.Transport.HttpMethod, "PATCH", StringComparison.OrdinalIgnoreCase)))
        {
            return 1;
        }

        return 2;
    }

    private static MApiSecurityEndpointNode? TryFindProducerPostEndpoint(
        MApiSecurityGraph graph,
        MApiSecurityEndpointNode endpoint)
    {
        string targetBasePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate);
        string? targetChild = ExtractChildResourceSegment(endpoint.Transport.RouteTemplate);

        foreach (MApiSecurityEndpointNode candidate in graph.Endpoints)
        {
            if (!string.Equals(candidate.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase) ||
                IsDestructiveEndpoint(candidate))
            {
                continue;
            }

            string candidateBasePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(candidate.Transport.RouteTemplate);
            if (!string.Equals(candidateBasePath, targetBasePath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(targetChild))
            {
                if (!EndpointPayloadSynthesizer.HasEntityRouteParameter(candidate))
                {
                    return candidate;
                }
            }
            else
            {
                string? candidateChild = ExtractChildResourceSegment(candidate.Transport.RouteTemplate);
                if (string.Equals(candidateChild, targetChild, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private async Task<string> EnsureAliveEntityForProbeAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityGraph graph,
        MApiSecurityEndpointNode endpoint,
        string currentEntityId,
        Dictionary<string, string> seededIds,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        RunTrackingState runState,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        MApiSecurityEndpointNode? producer = TryFindProducerPostEndpoint(graph, endpoint);
        if (producer is null)
        {
            return currentEntityId;
        }

        bool wasProducerPost = runState.EntitySeedSources.TryGetValue(currentEntityId, out string? seedSource) &&
            string.Equals(seedSource, "ProducerPost", StringComparison.OrdinalIgnoreCase);
        bool markedDeleted = runState.DeletedEntityIds.Contains(currentEntityId);
        if (!wasProducerPost && !markedDeleted)
        {
            return currentEntityId;
        }

        bool needsReseed = markedDeleted;
        if (!needsReseed)
        {
            MApiSecurityEndpointNode? livenessGet = string.Equals(endpoint.Transport.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
                ? endpoint
                : TryFindSiblingGetEndpoint(graph, endpoint);

            if (livenessGet is not null)
            {
                string cacheKey = BuildOwnerBaselineCacheKey(livenessGet.EndpointId, currentEntityId);
                if (runState.MutatedEntityIds.Remove(currentEntityId))
                {
                    runState.OwnerBaselines.Remove(cacheKey);
                }

                OwnerBaselineCapture? baseline = await EnsureOwnerBaselineAsync(
                    client,
                    hostServices,
                    livenessGet,
                    currentEntityId,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    allowDestructiveDelete: false,
                    cancellationToken);

                needsReseed = baseline is not null && baseline.StatusCode == HttpStatusCode.NotFound;
            }
        }

        if (!needsReseed)
        {
            return currentEntityId;
        }

        SecurityPersonaKind seedPersona = EndpointPayloadSynthesizer.IsPublicEndpoint(producer)
            ? SecurityPersonaKind.Anonymous
            : SecurityPersonaKind.AuthorizedOwner;

        if (ShouldSkipPersona((SecurityPersonaDescriptor)seedPersona, effectiveProfile, authAdapter, runState))
        {
            return currentEntityId;
        }

        string? parentEntityId = EndpointPayloadSynthesizer.HasEntityRouteParameter(producer)
            ? ResolveSeededEntityIdFromMap(producer, seededIds)
            : null;
        if (EndpointPayloadSynthesizer.HasEntityRouteParameter(producer) && string.IsNullOrWhiteSpace(parentEntityId))
        {
            return currentEntityId;
        }

        runState.SuccessfulSeedOverrides.TryGetValue(producer.EndpointId, out IReadOnlyDictionary<string, JsonNode?>? savedOverrides);

        ProbeExecutionOutcome reseedOutcome = await SendProbeAsync(
            client,
            hostServices,
            producer,
            seedPersona,
            authAdapter,
            effectiveProfile,
            cfg,
            runState,
            targetEntityId: parentEntityId,
            tenantRouteOverride: cfg.TenantAId,
            parameterOverrides: null,
            propertyOverrides: savedOverrides,
            cancellationToken: cancellationToken);

        if (reseedOutcome.WasSkipped || reseedOutcome.Response is null)
        {
            return currentEntityId;
        }

        string producerBasePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(producer.Transport.RouteTemplate);
        HttpStatusCode reseedStatus;
        string? reseedBody = reseedOutcome.ResponseBody;
        using (reseedOutcome.Response)
        {
            _sensitiveLeakSpy.InspectHttpResponseBody(reseedBody, producer.EndpointId);
            findings.AddRange(reseedOutcome.CapturedFindings);
            reseedStatus = reseedOutcome.Response.StatusCode;

            if ((int)reseedStatus is >= 200 and < 300)
            {
                string? freshId = EndpointPayloadSynthesizer.TryHarvestEntityId(reseedOutcome.Response, reseedBody);
                if (!string.IsNullOrWhiteSpace(freshId))
                {
                    RegisterHarvestedEntityForEndpoint(seededIds, producer, producerBasePath, freshId);
                    runState.EntitySeedSources[freshId] = "ProducerPost";
                    return freshId;
                }
            }
        }

        if (savedOverrides is null &&
            reseedStatus is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
        {
            IReadOnlyDictionary<string, JsonNode?>? retryOverrides = TryBuildValidationRetryOverrides(
                producer,
                cfg,
                reseedBody);
            if (retryOverrides is { Count: > 0 })
            {
                ProbeExecutionOutcome retryOutcome = await SendProbeAsync(
                    client,
                    hostServices,
                    producer,
                    seedPersona,
                    authAdapter,
                    effectiveProfile,
                    cfg,
                    runState,
                    targetEntityId: parentEntityId,
                    tenantRouteOverride: cfg.TenantAId,
                    parameterOverrides: null,
                    propertyOverrides: retryOverrides,
                    cancellationToken: cancellationToken);

                if (!retryOutcome.WasSkipped && retryOutcome.Response is not null)
                {
                    using (retryOutcome.Response)
                    {
                        _sensitiveLeakSpy.InspectHttpResponseBody(retryOutcome.ResponseBody, producer.EndpointId);
                        findings.AddRange(retryOutcome.CapturedFindings);

                        if ((int)retryOutcome.Response.StatusCode is >= 200 and < 300)
                        {
                            string? freshId = EndpointPayloadSynthesizer.TryHarvestEntityId(
                                retryOutcome.Response,
                                retryOutcome.ResponseBody);
                            if (!string.IsNullOrWhiteSpace(freshId))
                            {
                                RegisterHarvestedEntityForEndpoint(seededIds, producer, producerBasePath, freshId);
                                runState.EntitySeedSources[freshId] = "ProducerPost";
                                runState.SuccessfulSeedOverrides[producer.EndpointId] = retryOverrides;
                                return freshId;
                            }
                        }
                    }
                }
            }
        }

        return currentEntityId;
    }

    private Dictionary<string, JsonNode?>? TryBuildValidationRetryOverrides(
        MApiSecurityEndpointNode endpoint,
        EnterpriseSecurityAuditOptions cfg,
        string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        Dictionary<string, List<string>> failedFields = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody);
            CollectValidationFieldErrors(doc.RootElement, failedFields, depth: 0);
        }
        catch (JsonException ex)
        {
            _logger?.Debug(
                "[StatefulCrudAttackRunner] Unable to parse 400/422 validation response JSON for {EndpointId}: {Message}",
                endpoint.EndpointId,
                ex.Message);
            return null;
        }

        if (failedFields.Count == 0)
        {
            return null;
        }

        JsonObject? baselinePayload = EndpointPayloadSynthesizer.BuildJsonPayload(endpoint, cfg, _sensitiveLeakSpy);
        Type? bodyType = EndpointPayloadSynthesizer.ResolveClrType(endpoint.Transport.RequestBodyTypeName);
        Dictionary<string, JsonNode?> overrides = new(StringComparer.OrdinalIgnoreCase);
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;

        foreach (KeyValuePair<string, List<string>> entry in failedFields)
        {
            string fieldName = entry.Key;
            List<string> messages = entry.Value;
            (ValidationFieldKind kind, string? previousStringValue) = ResolveValidationFieldMetadata(
                fieldName,
                endpoint,
                bodyType,
                baselinePayload);

            if (EndpointPayloadSynthesizer.IsRangeEndFieldName(fieldName))
            {
                overrides[fieldName] = kind == ValidationFieldKind.Date
                    ? JsonValue.Create(nowUtc.AddDays(7).ToString("O", CultureInfo.InvariantCulture))
                    : JsonValue.Create(100_000L);
                continue;
            }

            if (EndpointPayloadSynthesizer.IsRangeStartFieldName(fieldName))
            {
                overrides[fieldName] = kind == ValidationFieldKind.Date
                    ? JsonValue.Create(nowUtc.ToString("O", CultureInfo.InvariantCulture))
                    : JsonValue.Create(1_000L);
                continue;
            }

            bool mentionsLength = messages.Any(static m =>
                m.Contains("length", StringComparison.OrdinalIgnoreCase) ||
                m.Contains("character", StringComparison.OrdinalIgnoreCase) ||
                m.Contains("fewer", StringComparison.OrdinalIgnoreCase) ||
                m.Contains("max", StringComparison.OrdinalIgnoreCase) ||
                m.Contains("short", StringComparison.OrdinalIgnoreCase) ||
                m.Contains("code", StringComparison.OrdinalIgnoreCase));

            if (kind == ValidationFieldKind.String || mentionsLength)
            {
                if (previousStringValue is null || previousStringValue.Length > 2)
                {
                    overrides[fieldName] = JsonValue.Create("AA");
                }
            }
        }

        return overrides.Count > 0 ? overrides : null;
    }

    private enum ValidationFieldKind
    {
        Unknown = 0,
        Numeric = 1,
        Date = 2,
        String = 3
    }

    private static void CollectValidationFieldErrors(
        JsonElement element,
        Dictionary<string, List<string>> target,
        int depth)
    {
        if (depth > 3 || element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, "fields", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "invalidFields", StringComparison.OrdinalIgnoreCase))
            {
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in prop.Value.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            AddValidationFieldEntry(target, item.GetString(), message: null);
                        }
                    }
                }

                continue;
            }

            if (string.Equals(prop.Name, "errors", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "validationErrors", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "failures", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(prop.Name, "details", StringComparison.OrdinalIgnoreCase))
            {
                if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty errProp in prop.Value.EnumerateObject())
                    {
                        if (errProp.Value.ValueKind == JsonValueKind.Array)
                        {
                            bool addedAny = false;
                            foreach (JsonElement msgElem in errProp.Value.EnumerateArray())
                            {
                                if (msgElem.ValueKind == JsonValueKind.String)
                                {
                                    AddValidationFieldEntry(target, errProp.Name, msgElem.GetString());
                                    addedAny = true;
                                }
                            }

                            if (!addedAny)
                            {
                                AddValidationFieldEntry(target, errProp.Name, message: null);
                            }
                        }
                        else if (errProp.Value.ValueKind == JsonValueKind.String)
                        {
                            AddValidationFieldEntry(target, errProp.Name, errProp.Value.GetString());
                        }
                        else
                        {
                            AddValidationFieldEntry(target, errProp.Name, message: null);
                        }
                    }
                }
                else if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement errItem in prop.Value.EnumerateArray())
                    {
                        if (errItem.ValueKind == JsonValueKind.Object)
                        {
                            string? fieldName = TryReadFirstStringProperty(errItem, "field", "propertyName", "property", "memberName", "name");
                            string? msg = TryReadFirstStringProperty(errItem, "message", "errorMessage", "detail", "description");
                            AddValidationFieldEntry(target, fieldName, msg);
                        }
                    }
                }

                continue;
            }

            if (prop.Value.ValueKind == JsonValueKind.Object &&
                (string.Equals(prop.Name, "error", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(prop.Name, "data", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(prop.Name, "result", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(prop.Name, "problem", StringComparison.OrdinalIgnoreCase)))
            {
                CollectValidationFieldErrors(prop.Value, target, depth + 1);
            }
        }
    }

    private static string? TryReadFirstStringProperty(JsonElement obj, params string[] names)
    {
        foreach (string name in names)
        {
            if (TryGetJsonPropertyIgnoreCase(obj, name, out JsonElement val) &&
                val.ValueKind == JsonValueKind.String)
            {
                return val.GetString();
            }
        }

        return null;
    }

    private static void AddValidationFieldEntry(
        Dictionary<string, List<string>> target,
        string? rawFieldName,
        string? message)
    {
        if (string.IsNullOrWhiteSpace(rawFieldName))
        {
            return;
        }

        string normalized = rawFieldName.Trim();
        if (normalized.StartsWith("$.", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }
        else if (normalized.StartsWith('$'))
        {
            normalized = normalized[1..];
        }

        int dot = normalized.LastIndexOf('.');
        if (dot >= 0 && dot + 1 < normalized.Length)
        {
            normalized = normalized[(dot + 1)..];
        }

        if (string.IsNullOrWhiteSpace(normalized))
        {
            return;
        }

        if (!target.TryGetValue(normalized, out List<string>? messages))
        {
            messages = [];
            target[normalized] = messages;
        }

        if (!string.IsNullOrWhiteSpace(message))
        {
            messages.Add(message);
        }
    }

    private static (ValidationFieldKind Kind, string? PreviousStringValue) ResolveValidationFieldMetadata(
        string fieldName,
        MApiSecurityEndpointNode endpoint,
        Type? bodyType,
        JsonObject? baselinePayload)
    {
        string? prevString = null;
        ValidationFieldKind inferredFromPayload = ValidationFieldKind.Unknown;

        if (baselinePayload is not null)
        {
            foreach (KeyValuePair<string, JsonNode?> kvp in baselinePayload)
            {
                if (!string.Equals(kvp.Key, fieldName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (kvp.Value is JsonValue scalar)
                {
                    if (scalar.TryGetValue(out string? s))
                    {
                        prevString = s;
                        inferredFromPayload = DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _)
                            ? ValidationFieldKind.Date
                            : ValidationFieldKind.String;
                    }
                    else if (scalar.TryGetValue(out decimal _) || scalar.TryGetValue(out long _) || scalar.TryGetValue(out double _))
                    {
                        inferredFromPayload = ValidationFieldKind.Numeric;
                    }
                }

                break;
            }
        }

        if (bodyType is not null)
        {
            PropertyInfo? prop = bodyType.GetProperty(fieldName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (prop is not null)
            {
                Type underlying = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                if (underlying == typeof(DateTime) || underlying == typeof(DateTimeOffset) || underlying == typeof(DateOnly))
                {
                    return (ValidationFieldKind.Date, prevString);
                }

                if (underlying == typeof(int) || underlying == typeof(long) || underlying == typeof(short) ||
                    underlying == typeof(byte) || underlying == typeof(decimal) || underlying == typeof(double) ||
                    underlying == typeof(float))
                {
                    return (ValidationFieldKind.Numeric, prevString);
                }

                if (underlying == typeof(string))
                {
                    return (ValidationFieldKind.String, prevString);
                }
            }
        }

        MFieldConstraintDescriptor? constraint = endpoint.ValidationAndStorage.FieldConstraints
            .FirstOrDefault(c => string.Equals(c.FieldPath.Split('.').Last(), fieldName, StringComparison.OrdinalIgnoreCase));
        if (constraint is not null)
        {
            if (constraint.TypeName.Contains("DateTime", StringComparison.OrdinalIgnoreCase) ||
                constraint.TypeName.Contains("DateOnly", StringComparison.OrdinalIgnoreCase))
            {
                return (ValidationFieldKind.Date, prevString);
            }

            if (constraint.TypeName.Contains("Int", StringComparison.OrdinalIgnoreCase) ||
                constraint.TypeName.Contains("Decimal", StringComparison.OrdinalIgnoreCase) ||
                constraint.TypeName.Contains("Double", StringComparison.OrdinalIgnoreCase) ||
                constraint.TypeName.Contains("Single", StringComparison.OrdinalIgnoreCase) ||
                constraint.TypeName.Contains("Byte", StringComparison.OrdinalIgnoreCase))
            {
                return (ValidationFieldKind.Numeric, prevString);
            }

            if (constraint.TypeName.Contains("String", StringComparison.OrdinalIgnoreCase))
            {
                return (ValidationFieldKind.String, prevString);
            }
        }

        if (inferredFromPayload != ValidationFieldKind.Unknown)
        {
            return (inferredFromPayload, prevString);
        }

        if (fieldName.Contains("utc", StringComparison.OrdinalIgnoreCase) ||
            fieldName.Contains("date", StringComparison.OrdinalIgnoreCase) ||
            fieldName.EndsWith("At", StringComparison.OrdinalIgnoreCase))
        {
            return (ValidationFieldKind.Date, prevString);
        }

        if (fieldName.EndsWith("Ms", StringComparison.OrdinalIgnoreCase) ||
            fieldName.Contains("count", StringComparison.OrdinalIgnoreCase) ||
            fieldName.Contains("amount", StringComparison.OrdinalIgnoreCase) ||
            fieldName.Contains("price", StringComparison.OrdinalIgnoreCase) ||
            fieldName.Contains("limit", StringComparison.OrdinalIgnoreCase))
        {
            return (ValidationFieldKind.Numeric, prevString);
        }

        return (ValidationFieldKind.String, prevString);
    }

    private static IReadOnlyList<MSecurityFinding> DeduplicateFindings(IEnumerable<MSecurityFinding> rawFindings)
    {
        List<MSecurityFinding> result = [];
        HashSet<string> seenKeys = new(StringComparer.OrdinalIgnoreCase);

        foreach (MSecurityFinding finding in rawFindings)
        {
            string dedupKey = $"{finding.RuleId}|{finding.EndpointId}|{finding.LocationMember}|{finding.Message}";
            if (seenKeys.Add(dedupKey))
            {
                result.Add(finding);
            }
        }

        return result;
    }

    private static string? ExtractShortTypeName(string? fullTypeName)
    {
        if (string.IsNullOrWhiteSpace(fullTypeName))
        {
            return null;
        }

        int lastDot = fullTypeName.LastIndexOf('.');
        return lastDot >= 0 && lastDot + 1 < fullTypeName.Length
            ? fullTypeName[(lastDot + 1)..]
            : fullTypeName;
    }

    private static string? TrimControllerSuffix(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        return name.EndsWith("Controller", StringComparison.OrdinalIgnoreCase) && name.Length > "Controller".Length
            ? name[..^"Controller".Length]
            : name;
    }

    private static string? ExtractLastPathSegment(string? basePath)
    {
        if (string.IsNullOrWhiteSpace(basePath))
        {
            return null;
        }

        string[] parts = basePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = parts.Length - 1; i >= 0; i--)
        {
            if (!parts[i].StartsWith('{'))
            {
                return parts[i];
            }
        }

        return null;
    }

    private static string? Singularize(string? word)
    {
        if (string.IsNullOrWhiteSpace(word))
        {
            return null;
        }

        if (word.EndsWith("ies", StringComparison.OrdinalIgnoreCase) && word.Length > 3)
        {
            return word[..^3] + "y";
        }

        if (word.EndsWith('s') && !word.EndsWith("ss", StringComparison.OrdinalIgnoreCase) && word.Length > 1)
        {
            return word[..^1];
        }

        return word;
    }

    private sealed class RunTrackingState
    {
        public Dictionary<string, string> EntitySeedSources { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, OwnerBaselineCapture> OwnerBaselines { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> UnsupportedPersonas { get; } = new(StringComparer.Ordinal);

        public HashSet<string> SkippedRoleGatedEndpoints { get; } = new(StringComparer.Ordinal);

        public List<SecurityOracleVerificationRecord> OracleVerifications { get; } = [];

        public HashSet<string> DeletedEntityIds { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> MutatedEntityIds { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, IReadOnlyDictionary<string, JsonNode?>> SuccessfulSeedOverrides { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed record OwnerBaselineCapture(
        HttpStatusCode StatusCode,
        string? ResponseBody,
        string? AppliedHeaders,
        SecurityAuthEnvelope? Envelope,
        IReadOnlyCollection<string> ExecutedWriteSqlCommands);

    private static readonly Lazy<PropertyInfo?> VirtualGrpcGlobalCountProperty = new(static () =>
    {
        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (!string.Equals(asm.GetName().Name, "Muonroi.SecurityTesting", StringComparison.Ordinal))
            {
                continue;
            }

            Type? handlerType = asm.GetType("Muonroi.SecurityTesting.Mesh.VirtualGrpcDownstreamHandler", throwOnError: false);
            return handlerType?.GetProperty("GlobalVirtualGrpcInterceptCount", BindingFlags.Public | BindingFlags.Static);
        }

        return null;
    });

    private long GetVirtualGrpcInterceptCount()
    {
        try
        {
            return VirtualGrpcGlobalCountProperty.Value?.GetValue(null) is long count ? count : 0L;
        }
        catch (Exception ex)
        {
            _logger?.Debug("[StatefulCrudAttackRunner] Failed reading VirtualGrpcDownstreamHandler.GlobalVirtualGrpcInterceptCount: {Message}", ex.Message);
            return 0L;
        }
    }

    private sealed record ProbeExecutionOutcome(
        HttpResponseMessage? Response,
        string? ResponseBody,
        SecurityProbeCaptureScope? Scope,
        IReadOnlyList<MSecurityFinding> CapturedFindings,
        bool WasSkipped = false,
        SecurityAuthEnvelope? Envelope = null,
        string? AppliedHeaders = null,
        bool HitVirtualGrpcDownstream = false,
        string? TargetEntityId = null)
    {
        public static ProbeExecutionOutcome Skipped() =>
            new(null, null, null, [], WasSkipped: true);
    }

    private sealed record EntityProtectedSnapshot(
        string CompositeIdentity,
        string EntityName,
        string PrimaryKey,
        string? TenantId,
        bool IsDeleted,
        string? CreatorUserId);
}
