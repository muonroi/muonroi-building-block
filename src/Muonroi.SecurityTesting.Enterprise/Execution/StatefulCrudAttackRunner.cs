using Muonroi.SecurityTesting.Enterprise.Auth;
using Muonroi.SecurityTesting.Enterprise.Iast;
using Muonroi.SecurityTesting.Enterprise.Options;

namespace Muonroi.SecurityTesting.Enterprise.Execution;

/// <summary>
/// Execution metrics and deduplicated findings returned by <see cref="StatefulCrudAttackRunner"/>.
/// </summary>
/// <param name="Findings">All deduplicated Enterprise runtime and IAST findings (<c>MSEC101</c>–<c>MSEC107</c>).</param>
/// <param name="PersonaProbesExecuted">Total number of persona-based authentication, BFLA, BOLA, and Mass Assignment probes executed.</param>
/// <param name="IastProbesExecuted">Total number of IAST SQL taint, SSRF, and sensitive-leak probes executed.</param>
/// <param name="SeededEntityIds">Optional map of seeded entity identifiers collected during baseline seeding.</param>
public sealed record StatefulCrudAttackRunSummary(
    IReadOnlyList<MSecurityFinding> Findings,
    int PersonaProbesExecuted,
    int IastProbesExecuted,
    IReadOnlyDictionary<string, string>? SeededEntityIds = null);

/// <summary>
/// Orchestrates stateful <see cref="ISecurityDataSeeder"/> and producer <c>POST</c> seeding followed by the complete
/// Enterprise attack matrix (<c>MSEC101</c> Broken Auth, <c>MSEC102</c> BFLA, <c>MSEC103</c> Cross-Tenant &amp; Intra-Tenant BOLA,
/// <c>MSEC104</c> Mass Assignment, <c>MSEC105</c> SQL Taint, <c>MSEC106</c> SSRF, and <c>MSEC107</c> Sensitive Data Leak).
/// </summary>
public sealed class StatefulCrudAttackRunner
{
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
        _dbInterceptor.Reset();
        _ssrfSpyStore.Reset();
        _sensitiveLeakSpy.Reset();
        _messageRouterSpy.Reset();
        _backgroundJobSpy.Reset();

        _ = _sensitiveLeakSpy.TrackSensitiveCanary("SensitiveProperty", cfg.SensitiveCanaryValue);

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
            findings,
            () => iastProbes++,
            cancellationToken);

        // Phase 2: MSEC101 (Broken Authentication) & MSEC102 (Broken Function Level Authorization).
        foreach (MApiSecurityEndpointNode endpoint in graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (EndpointPayloadSynthesizer.IsPublicEndpoint(endpoint))
            {
                continue;
            }

            string? targetId = await ResolveTargetEntityIdAsync(endpoint, seededIds, hostContext.Services, cfg, cancellationToken);
            personaProbes += await ExecuteBrokenAuthProbesAsync(
                client,
                hostContext.Services,
                endpoint,
                targetId,
                authAdapter,
                effectiveProfile,
                cfg,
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
                    findings,
                    cancellationToken);
            }
        }

        // Phase 3: MSEC103 (Cross-Tenant BOLA + [MOwnerScoped] Intra-Tenant BOLA).
        // Order GET -> PUT -> PATCH -> DELETE so destructive DELETE probes execute after non-destructive BOLA checks.
        IOrderedEnumerable<MApiSecurityEndpointNode> bolaEndpoints = graph.Endpoints
            .Where(static ep => !EndpointPayloadSynthesizer.IsPublicEndpoint(ep) && IsObjectTargetedMethod(ep.Transport.HttpMethod))
            .OrderBy(static ep => GetBolaMethodOrder(ep.Transport.HttpMethod));

        foreach (MApiSecurityEndpointNode endpoint in bolaEndpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint) && !endpoint.EndpointAuth.IsOwnerScoped)
            {
                continue;
            }

            string? seededEntityId = await ResolveTargetEntityIdAsync(endpoint, seededIds, hostContext.Services, cfg, cancellationToken);
            if (string.IsNullOrWhiteSpace(seededEntityId))
            {
                continue;
            }

            personaProbes += await ExecuteBolaProbesAsync(
                client,
                hostContext.Services,
                endpoint,
                seededEntityId,
                authAdapter,
                effectiveProfile,
                cfg,
                findings,
                cancellationToken);
        }

        // Phase 4: MSEC104 (Mass Assignment / Over-Posting on POST/PUT/PATCH).
        foreach (MApiSecurityEndpointNode endpoint in graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!EndpointPayloadSynthesizer.MethodSupportsBody(endpoint.Transport.HttpMethod))
            {
                continue;
            }

            string? targetId = await ResolveTargetEntityIdAsync(endpoint, seededIds, hostContext.Services, cfg, cancellationToken);
            personaProbes += await ExecuteMassAssignmentProbeAsync(
                client,
                hostContext.Services,
                endpoint,
                targetId,
                authAdapter,
                effectiveProfile,
                cfg,
                findings,
                cancellationToken);
        }

        // Phase 5: MSEC105 (SQL Taint), MSEC106 (SSRF), and MSEC107 (Sensitive Data Leak) IAST Probes.
        foreach (MApiSecurityEndpointNode endpoint in graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? targetId = await ResolveTargetEntityIdAsync(endpoint, seededIds, hostContext.Services, cfg, cancellationToken);
            iastProbes += await ExecuteIastSinkProbesAsync(
                client,
                hostContext.Services,
                endpoint,
                targetId,
                authAdapter,
                effectiveProfile,
                cfg,
                findings,
                cancellationToken);
        }

        // Merge any asynchronous/out-of-band IAST findings captured globally by interceptors and spies.
        findings.AddRange(_dbInterceptor.Findings);
        findings.AddRange(_ssrfSpyStore.Findings);
        findings.AddRange(_sensitiveLeakSpy.Findings);

        IReadOnlyList<MSecurityFinding> deduplicated = DeduplicateFindings(findings);
        return new StatefulCrudAttackRunSummary(deduplicated, personaProbes, iastProbes, seededIds);
    }

    private async Task<Dictionary<string, string>> SeedBaselineEntitiesAsync(
        ISecurityTestHostContext hostContext,
        HttpClient client,
        MApiSecurityGraph graph,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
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

                foreach (KeyValuePair<string, string> kvp in customSeeded)
                {
                    if (!string.IsNullOrWhiteSpace(kvp.Key) && !string.IsNullOrWhiteSpace(kvp.Value))
                    {
                        IndexSeededEntityId(seededIds, kvp.Key, kvp.Value);
                    }
                }
            }
        }

        foreach (MApiSecurityEndpointNode endpoint in graph.Endpoints)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.Equals(endpoint.Transport.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string basePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate);
            if (HasExactSeededResource(seededIds, endpoint, basePath))
            {
                continue;
            }

            if (EndpointPayloadSynthesizer.HasEntityRouteParameter(endpoint) &&
                ResolveSeededEntityIdFromMap(endpoint, seededIds) is null)
            {
                continue;
            }

            SecurityPersonaKind seedPersona = EndpointPayloadSynthesizer.IsPublicEndpoint(endpoint)
                ? SecurityPersonaKind.Anonymous
                : SecurityPersonaKind.AuthorizedOwner;

            if (ShouldSkipPersona((SecurityPersonaDescriptor)seedPersona, effectiveProfile, authAdapter))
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
                targetEntityId: ResolveSeededEntityIdFromMap(endpoint, seededIds),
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
                    _sensitiveLeakSpy.InspectHttpResponseBody(outcome.ResponseBody, endpoint.EndpointId);
                    findings.AddRange(outcome.CapturedFindings);

                    int code = (int)outcome.Response.StatusCode;
                    if (code is >= 200 and < 300)
                    {
                        string? harvestedId = EndpointPayloadSynthesizer.TryHarvestEntityId(outcome.Response, outcome.ResponseBody);
                        if (!string.IsNullOrWhiteSpace(harvestedId))
                        {
                            RegisterHarvestedEntityForEndpoint(seededIds, endpoint, basePath, harvestedId);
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
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        int executed = 0;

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
            if (ShouldSkipPersona((SecurityPersonaDescriptor)persona, effectiveProfile, authAdapter))
            {
                continue;
            }

            ProbeExecutionOutcome outcome = await SendProbeAsync(
                client,
                hostServices,
                endpoint,
                persona,
                authAdapter,
                effectiveProfile,
                cfg,
                targetEntityId: targetEntityId,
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
                if (verdict.Accepted2xx || verdict.HasSideEffectLeak)
                {
                    string reason = verdict.Accepted2xx
                        ? $"accepted persona '{persona}' with HTTP {(int)verdict.StatusCode} ({verdict.StatusCode})"
                        : $"returned HTTP {(int)verdict.StatusCode} for persona '{persona}' but leaked server-side mutations/events";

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
                        Evidence = verdict.DiagnosticEvidence,
                        IsRuntimeFinding = true
                    });
                }
            }
        }

        return executed;
    }

    private async Task<int> ExecuteBflaProbeAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        string? targetEntityId,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        if (ShouldSkipPersona(SecurityPersonaDescriptor.InsufficientPermissionOrRole, effectiveProfile, authAdapter))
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
                    Evidence = verdict.DiagnosticEvidence,
                    IsRuntimeFinding = true
                });
            }
        }

        return 1;
    }

    private async Task<int> ExecuteBolaProbesAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        string seededEntityId,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        int executed = 0;

        if (endpoint.EndpointAuth.RequiresTenantIsolation &&
            !ShouldSkipPersona(SecurityPersonaDescriptor.CrossTenantAttacker, effectiveProfile, authAdapter))
        {
            ProbeExecutionOutcome crossTenantOutcome = await SendProbeAsync(
                client,
                hostServices,
                endpoint,
                SecurityPersonaKind.CrossTenantAttacker,
                authAdapter,
                effectiveProfile,
                cfg,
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
                        bool bolaHit = EndpointPayloadSynthesizer.IsMeaningfulBolaResponse(
                            endpoint.Transport.HttpMethod,
                            crossTenantOutcome.Response.StatusCode,
                            crossTenantOutcome.ResponseBody) || crossTenantOutcome.Scope.HasSideEffects;

                        if (bolaHit)
                        {
                            LayerOracleVerdict verdict = _layerOracle.Evaluate(crossTenantOutcome.Response, crossTenantOutcome.Scope);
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
                                Message = $"Cross-Tenant BOLA on '{endpoint.EndpointId}': '{cfg.TenantBId}/{cfg.UserBId}' accessed or mutated entity '{seededEntityId}' owned by '{cfg.TenantAId}/{cfg.UserAId}'.",
                                Evidence = $"{verdict.DiagnosticEvidence}, TargetEntityId={seededEntityId}",
                                IsRuntimeFinding = true
                            });
                        }
                    }
                }
            }
        }

        // Intra-tenant BOLA is strictly gated on [MOwnerScoped] (IsOwnerScoped == true) to guarantee zero false positives on tenant-shared resources.
        if (endpoint.EndpointAuth.IsOwnerScoped &&
            !ShouldSkipPersona(SecurityPersonaDescriptor.IntraTenantNonOwner, effectiveProfile, authAdapter))
        {
            ProbeExecutionOutcome intraTenantOutcome = await SendProbeAsync(
                client,
                hostServices,
                endpoint,
                SecurityPersonaKind.IntraTenantNonOwner,
                authAdapter,
                effectiveProfile,
                cfg,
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
                        bool bolaHit = EndpointPayloadSynthesizer.IsMeaningfulBolaResponse(
                            endpoint.Transport.HttpMethod,
                            intraTenantOutcome.Response.StatusCode,
                            intraTenantOutcome.ResponseBody) || intraTenantOutcome.Scope.HasSideEffects;

                        if (bolaHit)
                        {
                            LayerOracleVerdict verdict = _layerOracle.Evaluate(intraTenantOutcome.Response, intraTenantOutcome.Scope);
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
                                Message = $"Intra-Tenant Owner BOLA on [MOwnerScoped] endpoint '{endpoint.EndpointId}': user '{cfg.UserBId}' in tenant '{cfg.TenantAId}' accessed or mutated entity '{seededEntityId}' owned by '{cfg.UserAId}'.",
                                Evidence = $"{verdict.DiagnosticEvidence}, TargetEntityId={seededEntityId}, OwnerProperty={endpoint.EndpointAuth.OwnerPropertyName ?? "CreatorUserId"}",
                                IsRuntimeFinding = true
                            });
                        }
                    }
                }
            }
        }

        return executed;
    }

    private async Task<int> ExecuteMassAssignmentProbeAsync(
        HttpClient client,
        IServiceProvider hostServices,
        MApiSecurityEndpointNode endpoint,
        string? targetEntityId,
        ISecurityAuthAdapter authAdapter,
        SecurityAuditProfile effectiveProfile,
        EnterpriseSecurityAuditOptions cfg,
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

        if (ShouldSkipPersona((SecurityPersonaDescriptor)persona, effectiveProfile, authAdapter))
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
        List<MSecurityFinding> findings,
        CancellationToken cancellationToken)
    {
        int executed = 0;
        SecurityPersonaKind persona = EndpointPayloadSynthesizer.IsPublicEndpoint(endpoint)
            ? SecurityPersonaKind.Anonymous
            : SecurityPersonaKind.AuthorizedOwner;

        if (ShouldSkipPersona((SecurityPersonaDescriptor)persona, effectiveProfile, authAdapter))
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
        string? targetEntityId,
        string? tenantRouteOverride,
        IReadOnlyDictionary<string, string>? parameterOverrides,
        IReadOnlyDictionary<string, JsonNode?>? propertyOverrides,
        CancellationToken cancellationToken,
        string? forwardedForIpOverride = null,
        string? userIdOverride = null)
    {
        SecurityPersonaDescriptor descriptor = (SecurityPersonaDescriptor)persona;
        if (ShouldSkipPersona(descriptor, effectiveProfile, authAdapter))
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
            HttpClient = client
        };

        SecurityAuthEnvelope envelope = await authAdapter.AuthenticateAsync(authRequest, cancellationToken);
        if (!envelope.IsSupported)
        {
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

        try
        {
            HttpResponseMessage response = await client.SendAsync(request, cancellationToken);
            string? responseBody = response.Content is not null
                ? await response.Content.ReadAsStringAsync(cancellationToken)
                : null;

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
                WasSkipped: false);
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
                WasSkipped: false);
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
        ISecurityAuthAdapter authAdapter)
    {
        if (effectiveProfile == SecurityAuditProfile.SingleTenant &&
            descriptor is SecurityPersonaDescriptor.TenantHeaderClaimMismatch or SecurityPersonaDescriptor.CrossTenantAttacker)
        {
            return true;
        }

        return !authAdapter.SupportsPersona(descriptor);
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
        }

        return dbDiscovered;
    }

    private static string? ResolveSeededEntityIdFromMap(
        MApiSecurityEndpointNode endpoint,
        Dictionary<string, string> seededIds)
    {
        string basePath = EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate);

        string?[] candidateKeys =
        [
            endpoint.EndpointId,
            endpoint.Transport.RouteTemplate,
            basePath,
            endpoint.ValidationAndStorage.MappedEntityTypeName,
            ExtractShortTypeName(endpoint.ValidationAndStorage.MappedEntityTypeName),
            endpoint.Transport.ControllerTypeName,
            TrimControllerSuffix(ExtractShortTypeName(endpoint.Transport.ControllerTypeName)),
            Singularize(TrimControllerSuffix(ExtractShortTypeName(endpoint.Transport.ControllerTypeName))),
            ExtractLastPathSegment(basePath),
            Singularize(ExtractLastPathSegment(basePath))
        ];

        foreach (string? key in candidateKeys)
        {
            if (!string.IsNullOrWhiteSpace(key) && seededIds.TryGetValue(key, out string? found))
            {
                return found;
            }
        }

        return seededIds.TryGetValue("*", out string? wildcard) ? wildcard : null;
    }

    private static bool HasExactSeededResource(
        Dictionary<string, string> seededIds,
        MApiSecurityEndpointNode endpoint,
        string basePath)
    {
        string?[] keys =
        [
            endpoint.Transport.RouteTemplate,
            basePath,
            endpoint.ValidationAndStorage.MappedEntityTypeName,
            ExtractShortTypeName(endpoint.ValidationAndStorage.MappedEntityTypeName),
            Singularize(ExtractLastPathSegment(basePath))
        ];

        return keys.Any(k => !string.IsNullOrWhiteSpace(k) && seededIds.ContainsKey(k));
    }

    private static void IndexSeededEntityId(Dictionary<string, string> seededIds, string rawKey, string entityId)
    {
        seededIds[rawKey] = entityId;
        if (rawKey.StartsWith('/'))
        {
            string normalized = EndpointPayloadSynthesizer.NormalizeResourceBasePath(rawKey);
            seededIds[normalized] = entityId;
            string? seg = ExtractLastPathSegment(normalized);
            if (!string.IsNullOrWhiteSpace(seg))
            {
                seededIds[seg] = entityId;
                string? singular = Singularize(seg);
                if (!string.IsNullOrWhiteSpace(singular))
                {
                    seededIds[singular] = entityId;
                }
            }
        }
        else
        {
            string? shortName = ExtractShortTypeName(rawKey);
            if (!string.IsNullOrWhiteSpace(shortName))
            {
                seededIds[shortName] = entityId;
                string? singular = Singularize(shortName);
                if (!string.IsNullOrWhiteSpace(singular))
                {
                    seededIds[singular] = entityId;
                }
            }
        }

        _ = seededIds.TryAdd("*", entityId);
    }

    private static void RegisterHarvestedEntityForEndpoint(
        Dictionary<string, string> seededIds,
        MApiSecurityEndpointNode endpoint,
        string basePath,
        string entityId)
    {
        IndexSeededEntityId(seededIds, basePath, entityId);
        if (!string.IsNullOrWhiteSpace(endpoint.ValidationAndStorage.MappedEntityTypeName))
        {
            IndexSeededEntityId(seededIds, endpoint.ValidationAndStorage.MappedEntityTypeName, entityId);
        }

        string? controllerResource = TrimControllerSuffix(ExtractShortTypeName(endpoint.Transport.ControllerTypeName));
        if (!string.IsNullOrWhiteSpace(controllerResource))
        {
            IndexSeededEntityId(seededIds, controllerResource, entityId);
        }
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
            string? routeResourceHint = Singularize(ExtractLastPathSegment(
                EndpointPayloadSynthesizer.NormalizeResourceBasePath(endpoint.Transport.RouteTemplate)));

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

                    if (preferredEntityType is null &&
                        !string.IsNullOrWhiteSpace(routeResourceHint) &&
                        !entityType.ClrType.Name.Contains(routeResourceHint, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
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

    private static int GetBolaMethodOrder(string httpMethod)
    {
        if (string.Equals(httpMethod, "GET", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (string.Equals(httpMethod, "PUT", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(httpMethod, "PATCH", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        return 2;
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

    private sealed record ProbeExecutionOutcome(
        HttpResponseMessage? Response,
        string? ResponseBody,
        SecurityProbeCaptureScope? Scope,
        IReadOnlyList<MSecurityFinding> CapturedFindings,
        bool WasSkipped = false)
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
